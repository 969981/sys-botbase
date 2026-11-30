#include <string.h>
#include <stdio.h>
#include <stdlib.h>
#include <sys/types.h>
#include <sys/socket.h>
#include <sys/errno.h>
#include <arpa/inet.h>
#include <unistd.h>
#include <math.h>
#include <ctype.h>
#include <switch.h>
#include "commands.h"
#include "args.h"
#include "legacy_frame.h"
#include "legacy_socket.h"
#include "performance_profile.h"
#include "performance_metrics.h"
#include <inttypes.h>
#include "util.h"
#include "freeze.h"
#include <poll.h>
#include <time.h>
#include "ntp.h"

#define TITLE_ID 0x430000000000000B
#define HEAP_SIZE 0x00480000
#define THREAD_SIZE 0x1A000
#define VERSION_S "2.5"

typedef enum {
    Active = 0,
    Exit = 1,
    Idle = 2,
    Pause = 3
} FreezeThreadState;

Thread freezeThread, touchThread, keyboardThread, clickThread;

// prototype thread functions to give the illusion of cleanliness
void sub_freeze(void* arg);
void sub_touch(void* arg);
void sub_key(void* arg);
void sub_click(void* arg);
void usbMainLoop();
void wifiMainLoop();
bool isUSB();
bool handle_connection();
void handle_disconnect();
bool isConnectedToInternet(USBResponse* response);
void sendResult(uint16_t success, USBResponse* response);

// locks for thread
Mutex freezeMutex, touchMutex, keyMutex, clickMutex, outputMutex;

// events for releasing or idling threads
FreezeThreadState freeze_thr_state = Active;
u8 clickThreadState = 0; // 1 = break thread
// key and touch events currently being processed
KeyData currentKeyEvent = { 0 };
TouchData currentTouchEvent = { 0 };
char* currentClick = NULL;
// Only the command thread accesses commandReplyFd. The queued reply fd is
// protected by clickMutex and transferred to the worker with the sequence.
static int commandReplyFd = -1;
static int currentClickReplyFd = -1;
bool usb = false;

// for cancelling the touch/click thread
u8 touchToken = 0;
u8 clickToken = 0;

// fd counters and max size
int fd_count = 0;
int fd_size = 5;

// we aren't an applet
u32 __nx_applet_type = AppletType_None;
TimeServiceType __nx_time_service_type = TimeServiceType_System;

// we override libnx internals to do a minimal init
void __libnx_initheap(void)
{
    static u8 inner_heap[HEAP_SIZE];
    extern void* fake_heap_start;
    extern void* fake_heap_end;

    // Configure the newlib heap.
    fake_heap_start = inner_heap;
    fake_heap_end = inner_heap + sizeof(inner_heap);
}

void __appInit(void)
{
    Result rc;
    svcSleepThread(20000000000L);

    rc = smInitialize();
    if (R_FAILED(rc))
        fatalThrow(rc);

    if (hosversionGet() == 0) {
        rc = setsysInitialize();
        if (R_SUCCEEDED(rc)) {
            SetSysFirmwareVersion fw;
            rc = setsysGetFirmwareVersion(&fw);
            if (R_SUCCEEDED(rc))
                hosversionSet(MAKEHOSVERSION(fw.major, fw.minor, fw.micro));
            setsysExit();
        }
    }

    rc = timeInitialize();
    if (R_FAILED(rc))
    {
        timeExit();
        __nx_time_service_type = TimeServiceType_User;
        rc = timeInitialize();
        if (R_FAILED(rc))
            fatalThrow(rc);
    }

    rc = pmdmntInitialize();
    if (R_FAILED(rc))
        fatalThrow(rc);

    rc = ldrDmntInitialize();
    if (R_FAILED(rc))
        fatalThrow(rc);

    rc = pminfoInitialize();
    if (R_FAILED(rc))
        fatalThrow(rc);

    rc = fsInitialize();
    if (R_FAILED(rc))
        fatalThrow(rc);

    rc = fsdevMountSdmc();
    if (R_FAILED(rc))
        fatalThrow(rc);

    bool success = handle_connection();
    if (!success)
        fatalThrow(rc);

    rc = capsscInitialize();
    if (R_FAILED(rc))
        fatalThrow(rc);

    rc = viInitialize(ViServiceType_Default);
    if (R_FAILED(rc))
        fatalThrow(rc);
}

void __appExit(void)
{
    smExit();
    timeExit();
    pmdmntExit();
    ldrDmntExit();
    pminfoExit();
    handle_disconnect();
    capsscExit();
    viExit();
}

u64 mainLoopSleepTime = 50;
static bool firmwareTcpNoDelay = false;
bool perf_enabled = false;
bool perf_command_active = false;
PerfCounter perf_counters[PERF_STAGE_COUNT] = {0};
u64 freezeRate = 3;
bool debugResultCodes = false;
bool echoCommands = false;

void makeTouch(HidTouchState* state, u64 sequentialCount, u64 holdTime, bool hold)
{
    mutexLock(&touchMutex);
    free(currentTouchEvent.states);
    memset(&currentTouchEvent, 0, sizeof(currentTouchEvent));
    currentTouchEvent.states = state;
    currentTouchEvent.sequentialCount = sequentialCount;
    currentTouchEvent.holdTime = holdTime;
    currentTouchEvent.hold = hold;
    currentTouchEvent.state = 1;
    mutexUnlock(&touchMutex);
}

void makeKeys(HiddbgKeyboardAutoPilotState* states, u64 sequentialCount)
{
    mutexLock(&keyMutex);
    free(currentKeyEvent.states);
    memset(&currentKeyEvent, 0, sizeof(currentKeyEvent));
    currentKeyEvent.states = states;
    currentKeyEvent.sequentialCount = sequentialCount;
    currentKeyEvent.state = 1;
    mutexUnlock(&keyMutex);
}

void makeClickSeq(char* seq)
{
    int replyFd = -1;
    if (!usb) {
        replyFd = legacy_reply_capture(commandReplyFd);
        if (replyFd < 0) {
            free(seq);
            printf("\n");
            return;
        }
    }
    mutexLock(&clickMutex);
    free(currentClick);
    if (currentClickReplyFd >= 0) close(currentClickReplyFd);
    currentClick = seq;
    currentClickReplyFd = replyFd;
    mutexUnlock(&clickMutex);
}

// Explicit read-only query; ordinary legacy responses are unchanged.
static void sendPerformanceStats(const char* stage)
{
    char line[192];
    int index=perf_stage_find(stage);
    if(index<0) snprintf(line,sizeof(line),"P1 invalid");
    else {
        const PerfCounter* v=&perf_counters[index];
        snprintf(line,sizeof(line),"P1 %s %u %" PRIu64 " %" PRIu64 " %" PRIu64 " %" PRIu64 " %" PRIu64 " %" PRIu64,
            stage,(unsigned)perf_enabled,(uint64_t)armGetSystemTickFreq(),v->count,v->ticks,v->max_ticks,v->bytes,v->errors);
    }
    if(usb) {
        USBResponse response={.size=strlen(line)+1,.data=line};
        sendUsbResponse(response);
    } else printf("%s\n",line);
}

int argmain(int argc, char** argv)
{
    if (argc == 0)
        return 0;

    if (!strcmp(argv[0],"getPerfStats")) {
        // Exclude diagnostic dispatch and nested transmit from command samples.
        perf_command_active=false;
        sendPerformanceStats(argc==2?argv[1]:"");
        return 0;
    }

    USBResponse response;
    //peek <address in hex or dec> <amount of bytes in hex or dec>
    if (!strcmp(argv[0], "peek"))
    {
        if (argc != 3)
            return 0;

        MetaData meta = getMetaData();
        if (meta.main_nso_base == 0)
        {
            printf("\n");
            return 0;
        }

        u64 offset = parseStringToInt(argv[1]);
        u64 size = parseStringToInt(argv[2]);
        if (offset > UINT64_MAX - meta.heap_base) sendReadFailure();
        else peekInfinite(meta.heap_base + offset, size);
    }

    if (!strcmp(argv[0], "peekMulti"))
    {
        if (argc < 3 || argc % 2 == 0)
            return 0;

        MetaData meta = getMetaData();
        if (meta.main_nso_base == 0)
        {
            printf("\n");
            return 0;
        }

        u64 itemCount = (argc - 1) / 2;
        u64 offsets[itemCount];
        u64 sizes[itemCount];

        for (int i = 0; i < itemCount; ++i)
        {
            u64 relative = parseStringToInt(argv[(i * 2) + 1]);
            if (relative > UINT64_MAX - meta.heap_base) { sendReadFailure(); return 0; }
            offsets[i] = meta.heap_base + relative;
            sizes[i] = parseStringToInt(argv[(i * 2) + 2]);
        }
        peekMulti(offsets, sizes, itemCount);
    }

    if (!strcmp(argv[0], "peekAbsolute"))
    {
        if (argc != 3)
            return 0;

        u64 offset = parseStringToInt(argv[1]);
        u64 size = parseStringToInt(argv[2]);
        peekInfinite(offset, size);
    }

    if (!strcmp(argv[0], "peekAbsoluteMulti"))
    {
        if (argc < 3 || argc % 2 == 0)
            return 0;

        u64 itemCount = (argc - 1) / 2;
        u64 offsets[itemCount];
        u64 sizes[itemCount];

        for (int i = 0; i < itemCount; ++i)
        {
            offsets[i] = parseStringToInt(argv[(i * 2) + 1]);
            sizes[i] = parseStringToInt(argv[(i * 2) + 2]);
        }
        peekMulti(offsets, sizes, itemCount);
    }

    if (!strcmp(argv[0], "peekMain"))
    {
        if (argc != 3)
            return 0;

        MetaData meta = getMetaData();
        if (meta.main_nso_base == 0)
        {
            printf("\n");
            return 0;
        }

        u64 offset = parseStringToInt(argv[1]);
        u64 size = parseStringToInt(argv[2]);
        if (offset > UINT64_MAX - meta.main_nso_base) sendReadFailure();
        else peekInfinite(meta.main_nso_base + offset, size);
    }

    if (!strcmp(argv[0], "peekMainMulti"))
    {
        if (argc < 3 || argc % 2 == 0)
            return 0;

        MetaData meta = getMetaData();
        if (meta.main_nso_base == 0)
        {
            printf("\n");
            return 0;
        }

        u64 itemCount = (argc - 1) / 2;
        u64 offsets[itemCount];
        u64 sizes[itemCount];

        for (int i = 0; i < itemCount; ++i)
        {
            u64 relative = parseStringToInt(argv[(i * 2) + 1]);
            if (relative > UINT64_MAX - meta.main_nso_base) { sendReadFailure(); return 0; }
            offsets[i] = meta.main_nso_base + relative;
            sizes[i] = parseStringToInt(argv[(i * 2) + 2]);
        }
        peekMulti(offsets, sizes, itemCount);
    }

    //poke <address in hex or dec> <data in hex or dec>
    if (!strcmp(argv[0], "poke"))
    {
        if (argc != 3)
            return 0;

        MetaData meta = getMetaData();
        if (meta.main_nso_base == 0)
        {
            printf("\n");
            return 0;
        }

        u64 offset = parseStringToInt(argv[1]);
        u64 size = 0;
        u8* data = parseStringToByteBuffer(argv[2], &size);
        poke(meta.heap_base + offset, size, data);
        free(data);
    }

    if (!strcmp(argv[0], "pokeAbsolute"))
    {
        if (argc != 3)
            return 0;

        u64 offset = parseStringToInt(argv[1]);
        u64 size = 0;
        u8* data = parseStringToByteBuffer(argv[2], &size);
        poke(offset, size, data);
        free(data);
    }

    if (!strcmp(argv[0], "pokeMain"))
    {
        if (argc != 3)
            return 0;

        MetaData meta = getMetaData();
        if (meta.main_nso_base == 0)
        {
            printf("\n");
            return 0;
        }

        u64 offset = parseStringToInt(argv[1]);
        u64 size = 0;
        u8* data = parseStringToByteBuffer(argv[2], &size);
        poke(meta.main_nso_base + offset, size, data);
        free(data);
    }

    //click <buttontype>
    if (!strcmp(argv[0], "click"))
    {
        if (argc != 2)
            return 0;
        HidNpadButton key = parseStringToButton(argv[1]);
        click(key);
    }

    //clickSeq <sequence> eg clickSeq A,W1000,B,W200,DUP,W500,DD,W350,%5000,1500,W2650,%0,0 (some params don't parse correctly, such as DDOWN so use the alt)
    //syntax: <button>=click, 'W<number>'=wait/sleep thread, '+<button>'=press button, '-<button>'=release button, '%<x axis>,<y axis>'=move L stick <x axis, y axis>, '&<x axis>,<y axis>'=move R stick <x axis, y axis> 
    if (!strcmp(argv[0], "clickSeq"))
    {
        if (argc != 2)
            return 0;

        u64 sizeArg = strlen(argv[1]) + 1;
        char* seqNew = malloc(sizeArg);
        if (seqNew == NULL) {
            printf("\n");
            return 0;
        }
        strcpy(seqNew, argv[1]);
        makeClickSeq(seqNew);
    }

    if (!strcmp(argv[0], "clickCancel"))
        clickToken = 1;

    //hold <buttontype>
    if (!strcmp(argv[0], "press"))
    {
        if (argc != 2)
            return 0;
        HidNpadButton key = parseStringToButton(argv[1]);
        press(key);
    }

    //release <buttontype>
    if (!strcmp(argv[0], "release"))
    {
        if (argc != 2)
            return 0;
        HidNpadButton key = parseStringToButton(argv[1]);
        release(key);
    }

    //setStick <left or right stick> <x value> <y value>
    if (!strcmp(argv[0], "setStick"))
    {
        if (argc != 4)
            return 0;

        int side = 0;
        if (!strcmp(argv[1], "LEFT")) {
            side = JOYSTICK_LEFT;
        }
        else if (!strcmp(argv[1], "RIGHT")) {
            side = JOYSTICK_RIGHT;
        }
        else {
            return 0;
        }

        int dxVal = strtol(argv[2], NULL, 0);
        if (dxVal > JOYSTICK_MAX) dxVal = JOYSTICK_MAX; //0x7FFF
        if (dxVal < JOYSTICK_MIN) dxVal = JOYSTICK_MIN; //-0x8000
        int dyVal = strtol(argv[3], NULL, 0);
        if (dyVal > JOYSTICK_MAX) dyVal = JOYSTICK_MAX;
        if (dyVal < JOYSTICK_MIN) dyVal = JOYSTICK_MIN;

        setStickState(side, dxVal, dyVal);
    }

    //detachController
    if (!strcmp(argv[0], "detachController"))
    {
        detachController();
    }
    if (!strcmp(argv[0], "game"))
    {
        if (argc != 2)
            return 0;
        NsApplicationControlData* buf = (NsApplicationControlData*)malloc(sizeof(NsApplicationControlData));
        u64 outsize = getoutsize(buf);
        NacpLanguageEntry* langentry = NULL;
        if (outsize != 0) {
            if (!strcmp(argv[1], "icon")) {
                u8* icon = malloc(outsize);

                u64 i;
                for (i = 0; i < outsize - sizeof(buf->nacp); i++)
                {
                    u8 ic = buf->icon[i];
                    if (usb)
                        icon[i] = ic;
                    else printf("%02X", ic);
                }
                if (usb)
                {
                    response.size = outsize;
                    response.data = &icon[0];
                    sendUsbResponse(response);
                }
                else printf("\n");
                free(icon);
            }
            if (!strcmp(argv[1], "version"))
            {
                char version[0x11];
                memset(version, 0, sizeof(version));
                strncpy(version, buf->nacp.display_version, sizeof(version));

                if (usb)
                {
                    response.size = sizeof(version);
                    response.data = &version;
                    sendUsbResponse(response);
                }
                else printf("%s\n", version);
            }
            if (!strcmp(argv[1], "rating"))
            {
                int rating = buf->nacp.rating_age[0];
                if (usb)
                {
                    response.size = sizeof(rating);
                    response.data = &rating;
                    sendUsbResponse(response);
                }
                else printf("%d\n", rating);
            }
            if (!strcmp(argv[1], "author"))
            {
                char author[0x101];
                nacpGetLanguageEntry(&buf->nacp, &langentry);
                memset(author, 0, sizeof(author));
                strncpy(author, langentry->author, sizeof(author));

                if (usb)
                {
                    response.size = sizeof(author);
                    response.data = &author;
                    sendUsbResponse(response);
                }
                else printf("%s\n", author);
            }
            if (!strcmp(argv[1], "name"))
            {
                char name[0x201];
                nacpGetLanguageEntry(&buf->nacp, &langentry);
                memset(name, 0, sizeof(name));
                strncpy(name, langentry->name, sizeof(name));

                if (usb)
                {
                    response.size = sizeof(name);
                    response.data = &name;
                    sendUsbResponse(response);
                }
                else printf("%s\n", name);
            }
        }
        free(buf);
    }
    //configure <mainLoopSleepTime or buttonClickSleepTime> <time in ms>
    if (!strcmp(argv[0], "configure")) {
        if (argc != 3)
            return 0;

        if (!strcmp(argv[1], "mainLoopSleepTime")) {
            u64 time = parseStringToInt(argv[2]);
            mainLoopSleepTime = time;
        }

        if (!strcmp(argv[1], "buttonClickSleepTime")) {
            u64 time = parseStringToInt(argv[2]);
            buttonClickSleepTime = time;
        }

        if (!strcmp(argv[1], "echoCommands")) {
            u64 shouldActivate = parseStringToInt(argv[2]);
            echoCommands = shouldActivate != 0;
        }

        if (!strcmp(argv[1], "printDebugResultCodes")) {
            u64 shouldActivate = parseStringToInt(argv[2]);
            debugResultCodes = shouldActivate != 0;
        }

        if (!strcmp(argv[1], "keySleepTime")) {
            u64 keyTime = parseStringToInt(argv[2]);
            keyPressSleepTime = keyTime;
        }

        if (!strcmp(argv[1], "fingerDiameter")) {
            u32 fDiameter = (u32)parseStringToInt(argv[2]);
            fingerDiameter = fDiameter;
        }

        if (!strcmp(argv[1], "pollRate")) {
            u64 fPollRate = parseStringToInt(argv[2]);
            pollRate = fPollRate;
        }

        if (!strcmp(argv[1], "freezeRate")) {
            u64 fFreezeRate = parseStringToInt(argv[2]);
            freezeRate = fFreezeRate;
        }

        if (!strcmp(argv[1], "controllerType")) {
            detachController();
            u8 fControllerType = (u8)parseStringToInt(argv[2]);
            controllerInitializedType = fControllerType;
        }
    }

    if (!strcmp(argv[0], "getTitleID")) {
        MetaData meta = getMetaData();
        if (meta.main_nso_base == 0)
        {
            if (!usb)
                printf("\n");
            return 0;
        }

		if (usb)
		{
			response.size = sizeof(meta.titleID);
			response.data = &meta.titleID;
			sendUsbResponse(response);
		}
        else printf("%016lX\n", meta.titleID);
    }

    if (!strcmp(argv[0], "getTitleVersion")) {
        MetaData meta = getMetaData();
        if (meta.main_nso_base == 0)
        {
            if (!usb)
                printf("\n");
            return 0;
        }

		if (usb)
		{
			response.size = sizeof(meta.titleVersion);
			response.data = &meta.titleVersion;
			sendUsbResponse(response);
		}
        else printf("%016lX\n", meta.titleVersion);
    }

    if (!strcmp(argv[0], "getSystemLanguage")) {
        //thanks zaksa
        setInitialize();
        u64 languageCode = 0;
        SetLanguage language = SetLanguage_ENUS;
        setGetSystemLanguage(&languageCode);
        setMakeLanguage(languageCode, &language);
        if (usb)
        {
            response.size = sizeof(language);
            response.data = &language;
            sendUsbResponse(response);
        }
        else printf("%d\n", language);
    }

    if (!strcmp(argv[0], "getMainNsoBase")) {
        MetaData meta = getMetaData();
        if (meta.main_nso_base == 0)
        {
            if (!usb)
                printf("\n");
            return 0;
        }

		if (usb)
		{
			response.size = sizeof(meta.main_nso_base);
			response.data = &meta.main_nso_base;
			sendUsbResponse(response);
		}
        else printf("%016lX\n", meta.main_nso_base);
    }

    if (!strcmp(argv[0], "getBuildID")) {
        MetaData meta = getMetaData();
        if (meta.main_nso_base == 0)
        {
            if (!usb)
                printf("\n");
            return 0;
        }

		if (usb)
		{
			response.size = sizeof(u8);
			response.data = &meta.buildID;
			sendUsbResponse(response);
		}
        else printf("%02x%02x%02x%02x%02x%02x%02x%02x\n", meta.buildID[0], meta.buildID[1], meta.buildID[2], meta.buildID[3], meta.buildID[4], meta.buildID[5], meta.buildID[6], meta.buildID[7]);

    }

    if (!strcmp(argv[0], "getHeapBase")) {
        MetaData meta = getMetaData();
        if (meta.main_nso_base == 0)
        {
            if (!usb)
                printf("\n");
            return 0;
        }

		if (usb)
		{
			response.size = sizeof(meta.heap_base);
			response.data = &meta.heap_base;
			sendUsbResponse(response);
		}
        else printf("%016lX\n", meta.heap_base);
    }

    if (!strcmp(argv[0], "isProgramRunning")) {
        if (argc != 2)
            return 0;
        u64 programId = parseStringToInt(argv[1]);
        bool isRunning = getIsProgramOpen(programId);
        if (usb)
        {
            response.size = sizeof(isRunning);
            response.data = &isRunning;
            sendUsbResponse(response);
        }
        else printf("%d\n", isRunning);
    }

    if (!strcmp(argv[0], "pixelPeek")) {
        //errors with 0x668CE, unless debugunit flag is patched
        u64 bSize = 0x7D000;
        char* buf = malloc(bSize);
        u64 outSize = 0;

        Result rc = capsscCaptureForDebug(buf, bSize, &outSize);

        if (R_FAILED(rc) && debugResultCodes)
            printf("capssc, 1204: %d\n", rc);

        if (usb)
        {
            response.data = &buf[0];
            response.size = outSize;
            sendUsbResponse(response);
        }
        else
        {
            u64 i;
            for (i = 0; i < outSize; i++)
            {
                printf("%02X", buf[i]);
            }
            printf("\n");
        }

        free(buf);
    }

    if (!strcmp(argv[0], "getVersion")) {
        if (usb)
        {
            response.data = VERSION_S;
            response.size = sizeof(VERSION_S);
            sendUsbResponse(response);
        }
        else printf("%s\n", VERSION_S);
    }

    // follow pointers and print absolute offset (little endian, flip it yourself if required)
    // pointer <first (main) jump> <additional jumps> !!do not add the last jump in pointerexpr here, add it yourself!!
    if (!strcmp(argv[0], "pointer"))
    {
        if (argc < 2)
            return 0;
		s64 jumps[argc - 1];
		for (int i = 1; i < argc; i++)
			jumps[i - 1] = parseStringToSignedLong(argv[i]);

		u64 solved = followMainPointer(jumps, argc - 1);
        if (usb)
        {
            response.data = &solved;
            response.size = sizeof(solved);
            sendUsbResponse(response);
        }
        else printf("%016lX\n", solved);
    }

    // pointerAll <first (main) jump> <additional jumps> <final jump in pointerexpr> 
    // possibly redundant between the one above, one needs to go eventually. (little endian, flip it yourself if required)
    if (!strcmp(argv[0], "pointerAll"))
    {
        if (argc < 3)
            return 0;
        s64 finalJump = parseStringToSignedLong(argv[argc - 1]);
        u64 count = argc - 2;
		s64 jumps[count];
		for (int i = 1; i < argc - 1; i++)
			jumps[i - 1] = parseStringToSignedLong(argv[i]);
		u64 solved = followMainPointer(jumps, count);
        if (solved != 0)
            solved += finalJump;

        if (usb)
        {
            response.data = &solved;
            response.size = sizeof(solved);
            sendUsbResponse(response);
        }
        else printf("%016lX\n", solved);
	}

	// pointerRelative <first (main) jump> <additional jumps> <final jump in pointerexpr> 
	// returns offset relative to heap
	if (!strcmp(argv[0], "pointerRelative"))
	{
		if(argc < 3)
            return 0;
        s64 finalJump = parseStringToSignedLong(argv[argc - 1]);
        u64 count = argc - 2;
        s64 jumps[count];
        for (int i = 1; i < argc - 1; i++)
            jumps[i - 1] = parseStringToSignedLong(argv[i]);
        u64 solved = followMainPointer(jumps, count);
        if (solved != 0)
        {
            solved += finalJump;
            MetaData meta = getMetaData();
            if (meta.main_nso_base == 0)
            {
                if (!usb)
                    printf("\n");
                return 0;
            }
            solved -= meta.heap_base;
        }

        if (usb)
        {
            response.data = &solved;
            response.size = sizeof(solved);
            sendUsbResponse(response);
        }
        else printf("%016lX\n", solved);
    }

    // pointerPeek <amount of bytes in hex or dec> <first (main) jump> <additional jumps> <final jump in pointerexpr>
    // warning: no validation
    if (!strcmp(argv[0], "pointerPeek"))
    {
        if (argc < 4)
            return 0;

        s64 finalJump = parseStringToSignedLong(argv[argc - 1]);
        u64 size = parseStringToInt(argv[1]);
        u64 count = argc - 3;
        s64 jumps[count];
        for (int i = 2; i < argc - 1; i++)
            jumps[i - 2] = parseStringToSignedLong(argv[i]);
        u64 solved = followMainPointer(jumps, count);
        if (!solved) { sendReadFailure(); return 0; }
        u64 magnitude = finalJump < 0 ? (u64)(-(finalJump + 1)) + 1 : (u64)finalJump;
        if (finalJump < 0 ? magnitude > solved : magnitude > UINT64_MAX - solved) { sendReadFailure(); return 0; }
        peek(finalJump < 0 ? solved - magnitude : solved + magnitude, size);
    }

    // Existing legacy syntax: size and signed jumps, separated by '*'.
    if (!strcmp(argv[0], "pointerPeekMulti"))
    {
        u64 offsets[40], sizes[40], itemCount = 0;
        int first = 1;
        while (first < argc) {
            int end = first;
            while (end < argc && strcmp(argv[end], "*") != 0) end++;
            if (end - first < 3 || itemCount >= 40 || (end == argc - 1 && !strcmp(argv[end], "*"))) {
                sendReadFailure();
                return 0;
            }
            char* stop;
            errno = 0;
            u64 size = strtoull(argv[first], &stop,
                !strncmp(argv[first], "0x", 2) || !strncmp(argv[first], "0X", 2) ? 16 : 10);
            if (errno || stop == argv[first] || *stop || argv[first][0] == '-' || size == 0) {
                sendReadFailure();
                return 0;
            }
            size_t count = (size_t)(end - first - 2);
            s64* jumps = malloc(count * sizeof(*jumps));
            if (!jumps) {
                sendReadFailure();
                return 0;
            }
            bool valid = true;
            s64 finalJump = 0;
            for (int i = first + 1; i < end; i++) {
                const char* num = argv[i];
                const char* digits = (*num == '+' || *num == '-') ? num + 1 : num;
                errno = 0;
                s64 jump = strtoll(num, &stop,
                    !strncmp(digits, "0x", 2) || !strncmp(digits, "0X", 2) ? 16 : 10);
                if (errno || stop == num || *stop) { valid = false; break; }
                if (i == end - 1) finalJump = jump;
                else jumps[i - first - 1] = jump;
            }
            u64 solved = valid ? followMainPointer(jumps, count) : 0;
            free(jumps);
            u64 magnitude = finalJump < 0 ? (u64)(-(finalJump + 1)) + 1 : (u64)finalJump;
            if (!solved || (finalJump < 0 ? magnitude > solved : magnitude > UINT64_MAX - solved)) {
                sendReadFailure();
                return 0;
            }
            offsets[itemCount] = finalJump < 0 ? solved - magnitude : solved + magnitude;
            sizes[itemCount++] = size;
            first = end + 1;
        }
        if (!itemCount) sendReadFailure();
        else peekMulti(offsets, sizes, itemCount);
    }

    // pointerPoke <data to be sent> <first (main) jump> <additional jumps> <final jump in pointerexpr>
    // warning: no validation
    if (!strcmp(argv[0], "pointerPoke"))
    {
        if (argc < 4)
            return 0;

        s64 finalJump = parseStringToSignedLong(argv[argc - 1]);
        u64 count = argc - 3;
        s64 jumps[count];
        for (int i = 2; i < argc - 1; i++)
            jumps[i - 2] = parseStringToSignedLong(argv[i]);
        u64 solved = followMainPointer(jumps, count);
        solved += finalJump;

        u64 size;
        u8* data = parseStringToByteBuffer(argv[1], &size);
        poke(solved, size, data);
        free(data);
    }

    // add to freeze map
    if (!strcmp(argv[0], "freeze"))
    {
        if (argc != 3)
            return 0;

        MetaData meta = getMetaData();
        if (meta.main_nso_base == 0)
        {
            if (!usb)
                printf("\n");
            return 0;
        }

        u64 offset = parseStringToInt(argv[1]);
        u64 size = 0;
        u8* data = parseStringToByteBuffer(argv[2], &size);
        addToFreezeMap(offset, data, size, meta.titleID);
    }

    // remove from freeze map
    if (!strcmp(argv[0], "unFreeze"))
    {
        if (argc != 2)
            return 0;

        u64 offset = parseStringToInt(argv[1]);
        removeFromFreezeMap(offset);
    }

    // get count of offsets being frozen
    if (!strcmp(argv[0], "freezeCount"))
    {
        getFreezeCount(true);
    }

    // clear all freezes
    if (!strcmp(argv[0], "freezeClear"))
    {
        clearFreezes();
        freeze_thr_state = Idle;
    }

    if (!strcmp(argv[0], "freezePause"))
        freeze_thr_state = Pause;

    if (!strcmp(argv[0], "freezeUnpause"))
        freeze_thr_state = Active;

    //touch followed by arrayof: <x in the range 0-1280> <y in the range 0-720>. Array is sequential taps, not different fingers. Functions in its own thread, but will not allow the call again while running. tapcount * pollRate * 2
    if (!strcmp(argv[0], "touch"))
    {
        if (argc < 3 || argc % 2 == 0)
            return 0;

        u32 count = (argc - 1) / 2;
        HidTouchState* state = calloc(count, sizeof(HidTouchState));
        u32 i, j = 0;
        for (i = 0; i < count; ++i)
        {
            state[i].diameter_x = state[i].diameter_y = fingerDiameter;
            state[i].x = (u32)parseStringToInt(argv[++j]);
            state[i].y = (u32)parseStringToInt(argv[++j]);
        }

        makeTouch(state, count, pollRate * 1e+6L, false);
    }

    //touchHold <x in the range 0-1280> <y in the range 0-720> <time in milliseconds (must be at least 15ms)>. Functions in its own thread, but will not allow the call again while running. pollRate + holdtime
    if (!strcmp(argv[0], "touchHold")) {
        if (argc != 4)
            return 0;

        HidTouchState* state = calloc(1, sizeof(HidTouchState));
        state->diameter_x = state->diameter_y = fingerDiameter;
        state->x = (u32)parseStringToInt(argv[1]);
        state->y = (u32)parseStringToInt(argv[2]);
        u64 time = parseStringToInt(argv[3]);
        makeTouch(state, 1, time * 1e+6L, false);
    }

    //touchDraw followed by arrayof: <x in the range 0-1280> <y in the range 0-720>. Array is vectors of where finger moves to, then removes the finger. Functions in its own thread, but will not allow the call again while running. (vectorcount * pollRate * 2) + pollRate
    if (!strcmp(argv[0], "touchDraw"))
    {
        if (argc < 3 || argc % 2 == 0)
            return 0;

        u32 count = (argc - 1) / 2;
        HidTouchState* state = calloc(count, sizeof(HidTouchState));
        u32 i, j = 0;
        for (i = 0; i < count; ++i)
        {
            state[i].diameter_x = state[i].diameter_y = fingerDiameter;
            state[i].x = (u32)parseStringToInt(argv[++j]);
            state[i].y = (u32)parseStringToInt(argv[++j]);
        }

        makeTouch(state, count, pollRate * 1e+6L * 2, true);
    }

    if (!strcmp(argv[0], "touchCancel"))
        touchToken = 1;

    //key followed by arrayof: <HidKeyboardKey> to be pressed in sequential order
    //thank you Red (hp3721) for this functionality
    if (!strcmp(argv[0], "key"))
    {
        if (argc < 2)
            return 0;

        u64 count = argc - 1;
        HiddbgKeyboardAutoPilotState* keystates = calloc(count, sizeof(HiddbgKeyboardAutoPilotState));
        u64 i;
        for (i = 0; i < count; i++)
        {
            u8 key = (u8)parseStringToInt(argv[i + 1]);
            if (key < 4 || key > 231)
                continue;
            keystates[i].keys[key / 64] = 1UL << key;
            keystates[i].modifiers = 1024UL; //numlock
        }

        makeKeys(keystates, count);
    }

    //keyMod followed by arrayof: <HidKeyboardKey> <HidKeyboardModifier>(without the bitfield shift) to be pressed in sequential order
    if (!strcmp(argv[0], "keyMod"))
    {
        if (argc < 3 || argc % 2 == 0)
            return 0;

        u32 count = (argc - 1) / 2;
        HiddbgKeyboardAutoPilotState* keystates = calloc(count, sizeof(HiddbgKeyboardAutoPilotState));
        u64 i, j = 0;
        for (i = 0; i < count; i++)
        {
            u8 key = (u8)parseStringToInt(argv[++j]);
            if (key < 4 || key > 231)
                continue;
            keystates[i].keys[key / 64] = 1UL << key;
            keystates[i].modifiers = BIT((u8)parseStringToInt(argv[++j]));
        }

        makeKeys(keystates, count);
    }

    //keyMulti followed by arrayof: <HidKeyboardKey> to be pressed at the same time.
    if (!strcmp(argv[0], "keyMulti"))
    {
        if (argc < 2)
            return 0;

        u64 count = argc - 1;
        HiddbgKeyboardAutoPilotState* keystate = calloc(1, sizeof(HiddbgKeyboardAutoPilotState));
        u64 i;
        for (i = 0; i < count; i++)
        {
            u8 key = (u8)parseStringToInt(argv[i + 1]);
            if (key < 4 || key > 231)
                continue;
            keystate[0].keys[key / 64] |= 1UL << key;
        }

        makeKeys(keystate, 1);
    }

    //turns off the screen (display)
    if (!strcmp(argv[0], "screenOff"))
    {
        ViDisplay temp_display;
        Result rc = viOpenDisplay("Internal", &temp_display);
        if (R_FAILED(rc))
            rc = viOpenDefaultDisplay(&temp_display);
        if (R_SUCCEEDED(rc))
        {
            rc = viSetDisplayPowerState(&temp_display, ViPowerState_NotScanning); // not scanning keeps the screen on but does not push new pixels to the display. Battery save is non-negligible and should be used where possible
            svcSleepThread(1e+6l);
            viCloseDisplay(&temp_display);

            rc = lblInitialize();
            if (R_FAILED(rc))
                fatalThrow(rc);
            lblSwitchBacklightOff(1ul);
            lblExit();
        }
    }

    //turns on the screen (display)
    if (!strcmp(argv[0], "screenOn"))
    {
        ViDisplay temp_display;
        Result rc = viOpenDisplay("Internal", &temp_display);
        if (R_FAILED(rc))
            rc = viOpenDefaultDisplay(&temp_display);
        if (R_SUCCEEDED(rc))
        {
            rc = viSetDisplayPowerState(&temp_display, ViPowerState_On);
            svcSleepThread(1e+6l);
            viCloseDisplay(&temp_display);

            rc = lblInitialize();
            if (R_FAILED(rc))
                fatalThrow(rc);
            lblSwitchBacklightOn(1ul);
            lblExit();
        }
    }

    if (!strcmp(argv[0], "charge"))
    {
        u32 charge;
        Result rc = psmInitialize();
        if (R_FAILED(rc))
            fatalThrow(rc);
        psmGetBatteryChargePercentage(&charge);

        if (usb)
        {
            response.size = sizeof(u32);
            response.data = &charge;
            sendUsbResponse(response);
        }
        else printf("%d\n", charge);
        psmExit();
    }

    if (!strcmp(argv[0], "fdCount"))
    {
        if (usb)
        {
            response.size = sizeof(int);
            response.data = &fd_count;
            sendUsbResponse(response);
        }
        else printf("%d\n", fd_count);
    }

    if (!strcmp(argv[0], "getSwitchTime"))
    {
        time_t posix = 0;
        Result res = timeGetCurrentTime(TimeType_UserSystemClock, (u64*)&posix);
        if (R_FAILED(res))
        {
            sendResult(0, &response);
            return 0;
        }

        struct tm* time = localtime(&posix);
        if (time->tm_year >= 160)
        {
            time->tm_year = 100;
            time->tm_mon = 0;
            time->tm_mday = 1;

            res = timeSetCurrentTime(TimeType_NetworkSystemClock, mktime(time));
            if (R_FAILED(res))
            {
                sendResult(0, &response);
                return 0;
            }

            posix = mktime(time);
        }

        if (usb)
        {
            response.size = sizeof(long);
            response.data = &posix;
            sendUsbResponse(response);
        }
        else
        {
            printf("%ld\n", posix);
        }
    }

    if (!strcmp(argv[0], "setSwitchTime"))
    {
        if (argc != 2)
            return 0;

        time_t input = (time_t)strtoull(argv[1], NULL, 10);
        struct tm* toSet = localtime(&input);
        if (toSet->tm_year >= 160)
        {
            int fail = 0;
            if (usb)
            {
                response.size = sizeof(fail);
                response.data = &fail;
                sendUsbResponse(response);
            }
            else
            {
                printf("%d\n", fail);
            }

            return 0;
        }

        Result res = timeSetCurrentTime(TimeType_NetworkSystemClock, input);
        if (R_FAILED(res))
        {
            sendResult(0, &response);
            return 0;
        }

        sendResult(1, &response);
    }

    if (!strcmp(argv[0], "resetSwitchTime"))
    {
        bool sync;
        Result res = setsysInitialize();
        if (R_FAILED(res))
        {
            sendResult(0, &response);
            return 0;
        }

        res = setsysIsUserSystemClockAutomaticCorrectionEnabled(&sync);
        if (R_FAILED(res) || !sync)
        {
            setsysExit();
            sendResult(0, &response);
            return 0;
        }

        setsysExit();
        if (!isConnectedToInternet(&response))
            return 0;

        time_t ntp = ntpGetTime();
        res = timeSetCurrentTime(TimeType_NetworkSystemClock, ntp);
        if (R_FAILED(res))
            sendResult(0, &response);

        sendResult(1, &response);
    }

    return 0;
}

typedef struct ClientInput {
    int fd;
    size_t used;
    char line[MAX_LINE_LENGTH];
    struct ClientInput* next;
} ClientInput;

static bool add_to_pfds(struct pollfd** pfds, int newfd, int* count, int* capacity)
{
    if (*count == *capacity) {
        if (*capacity > 1024) return false;
        int next = *capacity * 2;
        struct pollfd* grown = realloc(*pfds, sizeof(**pfds) * (size_t)next);
        if (!grown) return false;
        *pfds = grown;
        *capacity = next;
    }
    (*pfds)[*count] = (struct pollfd){ .fd = newfd, .events = POLLIN };
    (*count)++;
    return true;
}

static void del_from_pfds(struct pollfd* pfds, int i, int* count)
{
    pfds[i] = pfds[--(*count)];
}

static ClientInput* findClient(ClientInput* head, int fd)
{
    for (; head; head = head->next) if (head->fd == fd) return head;
    return NULL;
}

static void dropClient(ClientInput** head, int fd)
{
    while (*head) {
        if ((*head)->fd == fd) {
            ClientInput* old = *head;
            *head = old->next;
            free(old);
            break;
        }
        head = &(*head)->next;
    }
    legacy_socket_drop(fd);
}

int main()
{
    Result rc;
    initFreezes();

    // freeze thread
    mutexInit(&freezeMutex);
    rc = threadCreate(&freezeThread, sub_freeze, (void*)&freeze_thr_state, NULL, THREAD_SIZE, 0x2C, -2);
    if (R_SUCCEEDED(rc))
        rc = threadStart(&freezeThread);

    // touch thread
    mutexInit(&touchMutex);
    rc = threadCreate(&touchThread, sub_touch, (void*)&currentTouchEvent, NULL, THREAD_SIZE, 0x2C, -2);
    if (R_SUCCEEDED(rc))
        rc = threadStart(&touchThread);

    // key thread
    mutexInit(&keyMutex);
    rc = threadCreate(&keyboardThread, sub_key, (void*)&currentKeyEvent, NULL, THREAD_SIZE, 0x2C, -2);
    if (R_SUCCEEDED(rc))
        rc = threadStart(&keyboardThread);

    // click sequence thread
    mutexInit(&clickMutex);
    mutexInit(&outputMutex);
    rc = threadCreate(&clickThread, sub_click, (void*)currentClick, NULL, THREAD_SIZE, 0x2C, -2);
    if (R_SUCCEEDED(rc))
        rc = threadStart(&clickThread);

    if (usb)
        usbMainLoop();
    else wifiMainLoop();

    if (R_SUCCEEDED(rc))
    {
        freeze_thr_state = Exit;
        threadWaitForExit(&freezeThread);
        threadClose(&freezeThread);
        currentTouchEvent.state = 3;
        threadWaitForExit(&touchThread);
        threadClose(&touchThread);
        currentKeyEvent.state = 3;
        threadWaitForExit(&keyboardThread);
        threadClose(&keyboardThread);
        clickThreadState = 1;
        threadWaitForExit(&clickThread);
        threadClose(&clickThread);
    }

    clearFreezes();
    freeFreezes();
    return 0;
}

void wifiMainLoop()
{
    struct pollfd* pfds = calloc((size_t)fd_size, sizeof(*pfds));
    if (!pfds) return;
    ClientInput* clients = NULL;
    int listenfd = setupServerSocket();
    pfds[0] = (struct pollfd){ .fd = listenfd, .events = POLLIN };
    fd_count = 1;
    flashLed();

    while (true) {
        int ready = poll(pfds, fd_count, -1);
        if (ready < 0) {
            if (errno == EINTR) continue;
            // Avoid a permanent tight spin on unrecoverable poll errors.
            break;
        }
        if (ready == 0) continue;
        uint64_t lockStart=perf_start(perf_enabled);
        mutexLock(&freezeMutex);
        perf_end(perf_enabled,PERF_LOCK,lockStart,0,false);
        for (int i = 0; i < fd_count; ) {
            short events = pfds[i].revents;
            int fd = pfds[i].fd;
            if (fd == listenfd) {
                if (events & POLLIN) {
                    struct sockaddr_in client;
                    socklen_t length = sizeof client;
                    int newfd = accept(listenfd, (struct sockaddr*)&client, &length);
                    if (newfd >= 0) {
                        (void)performance_apply_tcp(newfd, firmwareTcpNoDelay);
                        ClientInput* input = calloc(1, sizeof(*input));
                        if (!input || !add_to_pfds(&pfds, newfd, &fd_count, &fd_size)) {
                            free(input);
                            close(newfd);
                        } else {
                            input->fd = newfd;
                            input->next = clients;
                            clients = input;
                        }
                    }
                }
                if (events & (POLLERR | POLLHUP | POLLNVAL)) {
                    close(listenfd);
                    listenfd = setupServerSocket();
                    pfds[0] = (struct pollfd){ .fd = listenfd, .events = POLLIN };
                }
                i++;
                continue;
            }
            bool closed = false;
            if (events & POLLIN) {
                ClientInput* input = findClient(clients, fd);
                char chunk[4096];
                uint64_t rxStart=perf_start(perf_enabled);
                int len = recv(fd, chunk, sizeof chunk, 0);
                perf_end(perf_enabled,PERF_RX,rxStart,len>0?(uint64_t)len:0,len<0);
                if (len <= 0 || !input) closed = true;
                else for (int j = 0; j < len; j++) {
                    LegacyLineResult frame = legacy_line_feed(input->line, sizeof(input->line), &input->used, chunk[j]);
                    if (frame == LEGACY_LINE) {
                        mutexLock(&outputMutex);
                        if (legacy_output_bind(stdout, STDOUT_FILENO, fd) < 0) {
                            mutexUnlock(&outputMutex);
                            closed = true;
                            break;
                        }
                        commandReplyFd = fd;
                        perf_command_active=perf_enabled;
                        uint64_t commandStart=perf_start(perf_command_active);
                        parseArgs(input->line, &argmain);
                        perf_end(perf_command_active,PERF_COMMAND,commandStart,0,false);
                        perf_command_active=false;
                        commandReplyFd = -1;
                        if (echoCommands) printf("%s\n", input->line);
                        input->used = 0;
                        uint64_t flushStart=perf_start(perf_enabled);
                        bool outputFailed = fflush(stdout) != 0 || ferror(stdout);
                        perf_end(perf_enabled,PERF_FLUSH,flushStart,0,outputFailed);
                        if (outputFailed) clearerr(stdout);
                        mutexUnlock(&outputMutex);
                        if (outputFailed) {
                            closed = true;
                            break;
                        }
                    } else if (frame == LEGACY_INVALID) {
                        // Invalid frame: disconnect rather than parse a truncated command.
                        closed = true;
                        break;
                    }
                }
            }
            if (closed || (events & (POLLERR | POLLNVAL)) || ((events & POLLHUP) && !(events & POLLIN))) {
                dropClient(&clients, fd);
                del_from_pfds(pfds, i, &fd_count);
            } else i++;
        }
        if (getFreezeCount(false) == 0) freeze_thr_state = Idle;
        mutexUnlock(&freezeMutex);
        if (mainLoopSleepTime != 0) {
            uint64_t sleepStart=perf_start(perf_enabled);
            svcSleepThread(mainLoopSleepTime * 1e+6L);
            perf_end(perf_enabled,PERF_SLEEP,sleepStart,0,false);
        }
    }
    while (clients) dropClient(&clients, clients->fd);
    close(listenfd);
    free(pfds);
}

void usbMainLoop()
{
    flashLed();
    while (true) {
        u32 declared = 0;
        size_t len = usbCommsRead(&declared, sizeof declared);
        if (!legacy_usb_header_valid(declared, len, MAX_USB_COMMAND_LENGTH)) {
            // No safe resynchronization marker exists in the legacy stream.
            // Reset the transport rather than interpreting leftover payload as a header.
            if (len != 0) {
                usbCommsExit();
                if (R_FAILED(usbCommsInitialize())) return;
            }
            // Keep a small idle/error backoff even in Fast mode.
            svcSleepThread((mainLoopSleepTime ? mainLoopSleepTime : 1) * 1e+6L);
            continue;
        }

        char* line = malloc((size_t)declared + 1);
        if (!line) {
            usbCommsExit();
            if (R_FAILED(usbCommsInitialize())) return;
            continue;
        }
        memset(line, 0, (size_t)declared + 1);
        // Header read can block while idle; only payload read is timed here.
        uint64_t rxStart=perf_start(perf_enabled);
        len = usbCommsRead(line, declared);
        perf_end(perf_enabled,PERF_RX,rxStart,len,!legacy_usb_payload_valid(declared,len));
        // Legacy SysBot.Base sends declared = command bytes + 2 but may omit CRLF.
        // Also accept senders that transmit the full declared frame.
        if (!legacy_usb_payload_valid(declared, len)) {
            free(line);
            usbCommsExit();
            if (R_FAILED(usbCommsInitialize())) return;
            continue;
        }
        line[declared - 2] = '\r';
        line[declared - 1] = '\n';
        line[declared] = 0;

        uint64_t lockStart=perf_start(perf_enabled);
        mutexLock(&freezeMutex);
        perf_end(perf_enabled,PERF_LOCK,lockStart,0,false);
        fflush(stdout);
        perf_command_active=perf_enabled;
        uint64_t commandStart=perf_start(perf_command_active);
        parseArgs(line, &argmain);
        perf_end(perf_command_active,PERF_COMMAND,commandStart,0,false);
        perf_command_active=false;
        if (echoCommands) {
            USBResponse reply = { .size = (u64)declared + 1, .data = line };
            sendUsbResponse(reply);
        }
        free(line);
        if (getFreezeCount(false) == 0) freeze_thr_state = Idle;
        mutexUnlock(&freezeMutex);
        if (mainLoopSleepTime != 0) {
            uint64_t sleepStart=perf_start(perf_enabled);
            svcSleepThread(mainLoopSleepTime * 1e+6L);
            perf_end(perf_enabled,PERF_SLEEP,sleepStart,0,false);
        }
    }
}

void sub_freeze(void* arg)
{
    u64 heap_base;
    u64 tid_now = 0;
    u64 pid = 0;
    bool wait_su = false;
    int freezecount = 0;

IDLE:while (freezecount == 0)
{
    if (*(FreezeThreadState*)arg == Exit)
        break;

    // do nothing
    svcSleepThread(1e+9L);
    freezecount = getFreezeCount(false);
}

while (1)
{
    if (*(FreezeThreadState*)arg == Exit)
        break;

    if (*(FreezeThreadState*)arg == Idle) // no freeze
    {
        mutexLock(&freezeMutex);
        freeze_thr_state = Active;
        mutexUnlock(&freezeMutex); // stupid but it works so is it really stupid? (yes)
        freezecount = 0;
        wait_su = false;
        goto IDLE;
    }
    else if (*(FreezeThreadState*)arg == Pause)
    {
        svcSleepThread(1e+8L); //1s
        continue;
    }

    mutexLock(&freezeMutex);
    attach();
    heap_base = getHeapBase(debughandle);
    pmdmntGetApplicationProcessId(&pid);
    tid_now = getTitleId(pid);
    detach();

    // don't freeze on startup of new tid to remove any chance of save corruption
    if (tid_now == 0)
    {
        mutexUnlock(&freezeMutex);
        svcSleepThread(1e+10L);
        wait_su = true;
        continue;
    }

    if (wait_su)
    {
        mutexUnlock(&freezeMutex);
        svcSleepThread(3e+10L);
        wait_su = false;
        mutexLock(&freezeMutex);
    }

    u64 currentPid = 0;
    if (heap_base > 0 && R_SUCCEEDED(pmdmntGetApplicationProcessId(&currentPid)) && currentPid == pid && attachProcess(pid))
    {
        heap_base = getHeapBase(debughandle);
        for (int j = 0; j < FREEZE_DIC_LENGTH; j++)
        {
            if (heap_base > 0 && freezes[j].state == 1 && freezes[j].titleId == tid_now)
            {
                writeMem(heap_base + freezes[j].address, freezes[j].size, freezes[j].vData);
            }
        }
        detach();
    }

    mutexUnlock(&freezeMutex);
    svcSleepThread(freezeRate * 1e+6L);
    tid_now = 0;
    pid = 0;
}
}

void sub_touch(void* arg)
{
    while (1)
    {
        TouchData* touchPtr = (TouchData*)arg;
        if (touchPtr->state == 1)
        {
            mutexLock(&touchMutex); // don't allow any more assignments to the touch var (will lock the main thread)
            touch(touchPtr->states, touchPtr->sequentialCount, touchPtr->holdTime, touchPtr->hold, &touchToken);
            free(touchPtr->states);
            touchPtr->states = NULL;
            touchPtr->state = 0;
            mutexUnlock(&touchMutex);
        }

        svcSleepThread(1e+6L);

        touchToken = 0;

        if (touchPtr->state == 3)
            break;
    }
}

void sub_key(void* arg)
{
    while (1)
    {
        KeyData* keyPtr = (KeyData*)arg;
        if (keyPtr->state == 1)
        {
            mutexLock(&keyMutex);
            key(keyPtr->states, keyPtr->sequentialCount);
            free(keyPtr->states);
            keyPtr->states = NULL;
            keyPtr->state = 0;
            mutexUnlock(&keyMutex);
        }

        svcSleepThread(1e+6L);

        if (keyPtr->state == 3)
            break;
    }
}

void sub_click(void* arg)
{
    while (1)
    {
        if (clickThreadState == 1)
            break;

        int replyFd = -1;
        bool completed = false;
        mutexLock(&clickMutex);
        if (currentClick != NULL)
        {
            clickSequence(currentClick, &clickToken);
            free(currentClick); currentClick = NULL;
            replyFd = currentClickReplyFd;
            currentClickReplyFd = -1;
            completed = true;
        }
        mutexUnlock(&clickMutex);

        if (completed) {
            // Never acquire outputMutex while holding clickMutex: the command
            // thread can submit a new sequence while serializing its output.
            mutexLock(&outputMutex);
            if (usb) printf("done\n"); // preserve legacy USB/local stdout behavior
            else if (replyFd >= 0) (void)legacy_reply_done(replyFd);
            mutexUnlock(&outputMutex);
        }
        clickToken = 0;
        svcSleepThread(1e+6L);
    }
    mutexLock(&clickMutex);
    free(currentClick);
    currentClick = NULL;
    if (currentClickReplyFd >= 0) close(currentClickReplyFd);
    currentClickReplyFd = -1;
    mutexUnlock(&clickMutex);
}

bool isUSB()
{
    char str[16] = {0};
    FILE* config = fopen("sdmc:/atmosphere/contents/430000000000000B/config.cfg", "r");
    if (config)
    {
        bool read = fgets(str, sizeof str, config) != NULL;
        fclose(config);
        if (!read) return true;
        str[strcspn(str, "\r\n")] = 0;
        for (char* p = str; *p; p++) *p = (char)tolower((unsigned char)*p);
        if (strcmp(str, "wifi") == 0)
            return false;
    }
    return true;
}

static void loadPerformanceProfile(void)
{
    PerformanceProfile profile = performance_legacy();
    FILE* config = fopen("sdmc:/atmosphere/contents/430000000000000B/performance.cfg", "rb");
    if (config) {
        char bytes[PERFORMANCE_CONFIG_MAX+1];
        size_t count = fread(bytes, 1, sizeof(bytes), config);
        if (!ferror(config)) (void)performance_parse(bytes, count, &profile);
        fclose(config);
    }
    mainLoopSleepTime = profile.sleep_ms;
    firmwareTcpNoDelay = profile.tcp_no_delay;
    perf_enabled = profile.metrics;
}

bool handle_connection()
{
    Result rc;
    usb = isUSB();
    loadPerformanceProfile();
    if (usb)
        rc = usbCommsInitialize();
    else rc = socketInitializeDefault();

    fsdevUnmountAll();
    fsExit();

    if (R_FAILED(rc))
        return false;
    return true;
}

void handle_disconnect()
{
    if (usb)
        usbCommsExit();
    else socketExit();
}

bool isConnectedToInternet(USBResponse* response)
{
    Result res = nifmInitialize(NifmServiceType_User);
    if (R_FAILED(res))
    {
        sendResult(0, response);
        return false;
    }

    NifmInternetConnectionStatus status;
    res = nifmGetInternetConnectionStatus(NULL, NULL, &status);
    if (R_FAILED(res) || status != NifmInternetConnectionStatus_Connected)
    {
        sendResult(0, response);
        nifmExit();
        return false;
    }

    nifmExit();
    return true;
}

void sendResult(uint16_t success, USBResponse* response)
{
    if (usb)
    {
        response->size = sizeof(uint16_t);
        response->data = &success;
        sendUsbResponse(*response);
    }
    else
    {
        printf("%u\n", success);
    }
}
