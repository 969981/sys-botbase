#include <switch.h>
#include <stdarg.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <math.h>
#include "commands.h"
#include "util.h"
#include "legacy_hex.h"
#include "performance_metrics.h"
#include "relative_read.h"
#include "read_buffer.h"
#include "legacy_usb_response.h"
#include "performance_profile.h"

// Boot-only opt-in; default preserves individual SVC observation boundaries.
bool coalesceReads = false;
unsigned hexOutputBlockBytes = PERF_HEX_BLOCK_DEFAULT;
unsigned usbSvcReadBytes = PERF_USB_SVC_DEFAULT;
bool usbAlignedBuffers = false;
bool tcpCoalesceSmallReplies = false;
bool tcpDirectSmallReplies = false;
_Static_assert(PERF_USB_SVC_DEFAULT==MAX_LINE_LENGTH,"Preserve legacy read chunk size");
// Main dispatcher owns HEX output under its existing locks. Bounded BSS,
// no extra heap or large stack allocation for the experimental path.
static char extendedHexScratch[PERF_HEX_BLOCK_MAX*2];


//Controller:
bool bControllerIsInitialised = false;
HidDeviceType controllerInitializedType = HidDeviceType_FullKey3;
HiddbgHdlsHandle controllerHandle = { 0 };
HiddbgHdlsDeviceInfo controllerDevice = { 0 };
HiddbgHdlsState controllerState = { 0 };
USBResponse response;

//Keyboard:
HiddbgKeyboardAutoPilotState dummyKeyboardState = { 0 };

Handle debughandle = 0;
u64 buttonClickSleepTime = 50;
u64 keyPressSleepTime = 25;
u64 pollRate = 17; // polling is linked to screen refresh rate (system UI) or game framerate. Most cases this is 1/60 or 1/30
u32 fingerDiameter = 50;
HiddbgHdlsSessionId sessionId = { 0 };
bool initflag = 0;
u8* workmem = NULL;
size_t workmem_size = 0x1000;

void detach(void)
{
    Handle old = debughandle;
    debughandle = 0;
    if (old != 0) {
        uint64_t start=perf_start(perf_command_active);
        Result rc=svcCloseHandle(old);
        perf_end(perf_command_active,PERF_DETACH,start,0,R_FAILED(rc));
    }
}

bool attachProcess(u64 pid)
{
    detach();
    if (pid == 0)
        return false;
    Handle next = 0;
    uint64_t start=perf_start(perf_command_active);
    Result rc = svcDebugActiveProcess(&next, pid);
    perf_end(perf_command_active,PERF_ATTACH,start,0,R_FAILED(rc));
    if (R_FAILED(rc)) {
        if (debugResultCodes)
            printf("svcDebugActiveProcess: %d\n", rc);
        return false;
    }
    debughandle = next;
    return true;
}

void attach(void)
{
    u64 pid = 0;
    Result rc = pmdmntGetApplicationProcessId(&pid);
    if (R_FAILED(rc)) {
        detach();
        if (debugResultCodes)
            printf("pmdmntGetApplicationProcessId: %d\n", rc);
        return;
    }
    attachProcess(pid);
}

static bool getMainModule(u64 pid,LoaderModuleInfo* module)
{
    LoaderModuleInfo proc_modules[2];
    s32 numModules=0;
    Result rc=ldrDmntGetProcessModuleInfo(pid,proc_modules,2,&numModules);
    int index=metadata_main_module_index(numModules);
    if(R_FAILED(rc)||index<0) {
        if(debugResultCodes) printf("ldrDmntGetProcessModuleInfo: %d\n",rc);
        return false;
    }
    *module=proc_modules[index];
    return true;
}

u64 getMainNsoBase(u64 pid) {
    LoaderModuleInfo module;
    return getMainModule(pid,&module)?module.base_address:0;
}

u64 getHeapBase(Handle handle) {
    u64 heap_base = 0;
    Result rc = svcGetInfo(&heap_base, InfoType_HeapRegionAddress, handle, 0);
    if (R_FAILED(rc) && debugResultCodes)
        printf("svcGetInfo: %d\n", rc);

    return heap_base;
}

u64 getTitleId(u64 pid) {
    u64 titleId = 0;
    Result rc = pminfoGetProgramId(&titleId, pid);
    if (R_FAILED(rc) && debugResultCodes)
        printf("pminfoGetProgramId: %d\n", rc);
    return titleId;
}

u64 GetTitleVersion(u64 pid) {
    u64 titleV = 0;
    s32 out = 0;

    Result rc = nsInitialize();
    if (R_FAILED(rc))
        fatalThrow(rc);

    NsApplicationContentMetaStatus* MetaStatus = malloc(sizeof(NsApplicationContentMetaStatus[100U]));
    if (MetaStatus == NULL) {
        // Handle allocation failure
        printf("Failed to allocate memory for MetaStatus\n");
        nsExit();
        return 0; // or another appropriate error value
    }
    rc = nsListApplicationContentMetaStatus(getTitleId(pid), 0, MetaStatus, 100, &out);
    if (R_FAILED(rc) && debugResultCodes)
        printf("nsListApplicationContentMetaStatus: %d\n", rc);
    if (R_FAILED(rc)) out = 0;
    for (int i = 0; i < out && i < 100; i++) {
        if (titleV < MetaStatus[i].version) titleV = MetaStatus[i].version;
    }

    free(MetaStatus);
    nsExit();

    return (titleV / 0x10000);
}

u64 getoutsize(NsApplicationControlData* buf) {
    Result rc = nsInitialize();
    if (R_FAILED(rc))
        fatalThrow(rc);
    u64 outsize = 0;
    u64 pid = 0;
    pmdmntGetApplicationProcessId(&pid);
    rc = nsGetApplicationControlData(NsApplicationControlSource_Storage, getTitleId(pid), buf, sizeof(NsApplicationControlData), &outsize);
    if (R_FAILED(rc)) {
        printf("nsGetApplicationControlData() failed: 0x%x\n", rc);
    }
    nsExit();
    return outsize;
}

void getBuildID(MetaData* meta,u64 pid) {
    LoaderModuleInfo module;
    if(!getMainModule(pid,&module)) {
        memset(meta->buildID,0,sizeof(meta->buildID));
        return;
    }
    memcpy(meta->buildID,module.build_id,sizeof(meta->buildID));
}

MetaData getMetaData() {
    uint64_t start=perf_start(perf_command_active);
    MetaData meta = {0};
    u64 pid = 0;
    Result rc = pmdmntGetApplicationProcessId(&pid);
    if (R_FAILED(rc)) {
        if (debugResultCodes)
            printf("pmdmntGetApplicationProcessId: %d\n", rc);
        detach();
        memset(&meta, 0, sizeof(meta));
        perf_end(perf_command_active,PERF_METADATA,start,0,true);
        return meta;
    }

    if (!attachProcess(pid)) {
        perf_end(perf_command_active,PERF_METADATA,start,0,true);
        return meta;
    }
    meta.main_nso_base = getMainNsoBase(pid);
    meta.heap_base = getHeapBase(debughandle);
    meta.titleID = getTitleId(pid);
    meta.titleVersion = GetTitleVersion(pid);
    getBuildID(&meta, pid);

    detach();
    perf_end(perf_command_active,PERF_METADATA,start,0,false);
    return meta;
}

// Explicit identity queries share one module lookup and fetch only their
// requested fields. Keep the existing debug attach and main-base gate;
// do not use cached process/module information across requests.
MetaData getMetaDataSelected(MetadataQuery query)
{
    MetaData meta={0};
    MetadataPlan plan;
    if(!metadata_query_plan(query,&plan)) return meta;
    uint64_t start=perf_start(perf_command_active);
    u64 pid=0,current=0;
    bool ok=false;
    LoaderModuleInfo module;
    Result rc=pmdmntGetApplicationProcessId(&pid);
    if(R_FAILED(rc)) {
        if(debugResultCodes) printf("pmdmntGetApplicationProcessId: %d\n",rc);
        goto done;
    }
    if(!pid || !attachProcess(pid)) goto done;
    if(!getMainModule(pid,&module) || module.base_address==0) goto done;
    meta.main_nso_base=module.base_address;
    if(plan.heap) meta.heap_base=getHeapBase(debughandle);
    if(plan.title) meta.titleID=getTitleId(pid);
    if(plan.version) meta.titleVersion=GetTitleVersion(pid);
    if(plan.build) memcpy(meta.buildID,module.build_id,sizeof(meta.buildID));
    ok=R_SUCCEEDED(pmdmntGetApplicationProcessId(&current)) && current==pid;
done:
    detach();
    if(!ok) memset(&meta,0,sizeof(meta));
    perf_end(perf_command_active,PERF_METADATA,start,0,!ok);
    return meta;
}

bool getIsProgramOpen(u64 id)
{
    u64 pid = 0;
    Result rc = pmdmntGetProcessId(&pid, id);
    if (pid == 0 || R_FAILED(rc))
        return false;

    return true;
}

void initController()
{
    if (bControllerIsInitialised) return;
    //taken from switchexamples github
    Result rc = hiddbgInitialize();

    //old
    //if (R_FAILED(rc) && debugResultCodes)
    //printf("hiddbgInitialize: %d\n", rc);

    //new
    if (R_FAILED(rc) && debugResultCodes) {
        printf("hiddbgInitialize(): 0x%x\n", rc);
    }
    else {
        workmem = aligned_alloc(0x1000, workmem_size);
        if (workmem) initflag = 1;
        else printf("workmem alloc failed\n");
    }

    // Set the controller type to Pro-Controller, and set the npadInterfaceType.
    controllerDevice.deviceType = controllerInitializedType;
    controllerDevice.npadInterfaceType = HidNpadInterfaceType_Bluetooth;
    // Set the controller colors. The grip colors are for Pro-Controller on [9.0.0+].
    controllerDevice.singleColorBody = RGBA8_MAXALPHA(255, 255, 255);
    controllerDevice.singleColorButtons = RGBA8_MAXALPHA(0, 0, 0);
    controllerDevice.colorLeftGrip = RGBA8_MAXALPHA(230, 255, 0);
    controllerDevice.colorRightGrip = RGBA8_MAXALPHA(0, 40, 20);

    // Setup example controller state.
    controllerState.battery_level = 4; // Set battery charge to full.
    controllerState.analog_stick_l.x = 0x0;
    controllerState.analog_stick_l.y = -0x0;
    controllerState.analog_stick_r.x = 0x0;
    controllerState.analog_stick_r.y = -0x0;

    rc = hiddbgAttachHdlsWorkBuffer(&sessionId, workmem, workmem_size);
    if (R_FAILED(rc) && debugResultCodes)
        printf("hiddbgAttachHdlsWorkBuffer: %d\n", rc);
    rc = hiddbgAttachHdlsVirtualDevice(&controllerHandle, &controllerDevice);
    if (R_FAILED(rc) && debugResultCodes)
        printf("hiddbgAttachHdlsVirtualDevice: %d\n", rc);
    //init a dummy keyboard state for assignment between keypresses
    dummyKeyboardState.keys[3] = 0x800000000000000UL; // Hackfix found by Red: an unused key press (KBD_MEDIA_CALC) is required to allow sequential same-key presses. bitfield[3]
    bControllerIsInitialised = true;
}

void detachController()
{
    initController();

    Result rc = hiddbgDetachHdlsVirtualDevice(controllerHandle);
    if (R_FAILED(rc) && debugResultCodes)
        printf("hiddbgDetachHdlsVirtualDevice: %d\n", rc);
    rc = hiddbgReleaseHdlsWorkBuffer(sessionId);
    if (R_FAILED(rc) && debugResultCodes)
        printf("hiddbgReleaseHdlsWorkBuffer: %d\n", rc);
    hiddbgExit();
    free(workmem);
    bControllerIsInitialised = false;
    sessionId.id = 0;
}

void poke(u64 offset, u64 size, u8* val)
{
    attach();
    writeMem(offset, size, val);
    detach();
}

void writeMem(u64 offset, u64 size, u8* val)
{
    if (debughandle == 0 || !val || size == 0 || size > UINT64_MAX - offset) return;
    Result rc = svcWriteDebugProcessMemory(debughandle, val, offset, size);
    if (R_FAILED(rc) && debugResultCodes)
        printf("svcWriteDebugProcessMemory: %d\n", rc);
}

void sendReadFailure(void)
{
    if (usb) {
        USBResponse empty = {0};
        sendUsbResponse(empty);
    } else {
        printf("\n");
    }
}

static bool validReadRange(u64 address, u64 size)
{
    return size <= SIZE_MAX && size <= UINT64_MAX - address;
}

static void observeHexStage(void* context,bool encoding,bool begin,size_t bytes,bool ok)
{
    uint64_t* tick=context;
    if(begin) *tick=perf_start(true);
    else perf_end(true,encoding?PERF_HEX_ENCODE:PERF_HEX_WRITE,*tick,bytes,!ok);
}
static bool measuredHexWrite(const u8* data,size_t size)
{
    // Preserve default path and framing; larger blocks are opt-in only.
    unsigned block=hexOutputBlockBytes;
    if(block!=4096 && block!=8192) block=LEGACY_HEX_BLOCK_BYTES;
    if(size<=LEGACY_HEX_BLOCK_BYTES) block=LEGACY_HEX_BLOCK_BYTES;
    bool metrics=perf_command_active;
    if(!metrics && block==LEGACY_HEX_BLOCK_BYTES) return legacy_hex_write(stdout,data,size);
    uint64_t start=perf_start(metrics),phase=0;
    bool ok;
    if(block==LEGACY_HEX_BLOCK_BYTES) {
        char encoded[LEGACY_HEX_BLOCK_BYTES*2];
        ok=legacy_hex_write_buffered(stdout,data,size,encoded,block,metrics?observeHexStage:NULL,&phase);
    } else {
        ok=legacy_hex_write_buffered(stdout,data,size,extendedHexScratch,block,metrics?observeHexStage:NULL,&phase);
    }
    perf_end(metrics,PERF_HEX,start,size,!ok);
    return ok;
}

static bool measuredSmallHexReply(const u8* data,size_t size)
{
    bool metrics=perf_command_active;
    uint64_t start=perf_start(metrics),phase=0;
    bool ok;
    if(tcpDirectSmallReplies && tcpDirectReplyAvailable()) {
        char encoded[LEGACY_HEX_SMALL_REPLY_BYTES*2+1];
        uint64_t encodeStart=perf_start(metrics);
        legacy_hex_encode(data,size,encoded);
        size_t ascii=size*2,accepted=0;
        encoded[ascii]='\n';
        perf_end(metrics,PERF_HEX_ENCODE,encodeStart,size,false);
        uint64_t sendStart=perf_start(metrics);
        ok=sendDirectTcpReply(encoded,ascii+1,&accepted);
        perf_end(metrics,PERF_HEX_WRITE,sendStart,accepted<ascii?accepted:ascii,!ok);
    } else {
        ok=legacy_hex_write_small_reply(stdout,data,size,metrics?observeHexStage:NULL,&phase);
    }
    perf_end(metrics,PERF_HEX,start,size,!ok);
    return ok;
}

static void sendReadData(u8* data, u64 size)
{
    if (usb) {
        USBResponse result = { .size = size, .data = data };
        sendUsbResponse(result);
    } else if((tcpCoalesceSmallReplies||tcpDirectSmallReplies) && size<=LEGACY_HEX_SMALL_REPLY_BYTES) {
        (void)measuredSmallHexReply(data,(size_t)size);
    } else {
        if (measuredHexWrite(data, (size_t)size))
            fputc('\n', stdout);
    }
}

static void peekCore(u64 offset, u64 size,bool alreadyAttached)
{
    if (!validReadRange(offset, size) || (usb && size > UINT32_MAX)) {
        if(alreadyAttached) detach();
        sendReadFailure();
        return;
    }
    if (size == 0) {
        if(alreadyAttached) detach();
        sendReadFailure();
        return;
    }
    ReadBuffer buffer;
    if (!read_buffer_acquire_usb(&buffer,(size_t)size,usb&&usbAlignedBuffers)) {
        if(alreadyAttached) detach();
        sendReadFailure();
        return;
    }
    u8* out=buffer.data;
    if(!alreadyAttached) attach();
    Result rc = readMem(out, offset, size);
    detach();
    if (R_FAILED(rc)) sendReadFailure();
    else sendReadData(out, size);
    read_buffer_release(&buffer);
}

void peek(u64 offset,u64 size)
{
    peekCore(offset,size,false);
}

// Consumes an attached handle if supplied, including validation/allocation errors.
// Otherwise attaches only after allocating the response buffer as before.
static void peekInfiniteCore(u64 offset, u64 size, bool alreadyAttached)
{
    if (!validReadRange(offset, size) || (usb && size > UINT32_MAX) || size == 0) {
        if (alreadyAttached) detach();
        sendReadFailure();
        return;
    }
    // Wi-Fi streams chunks; only USB needs a full response buffer.
    ReadBuffer buffer;
    size_t capacity=usb?(size_t)size:(size_t)(size<MAX_LINE_LENGTH?size:MAX_LINE_LENGTH);
    if (!read_buffer_acquire_usb(&buffer,capacity,usb&&usbAlignedBuffers)) {
        if (alreadyAttached) detach();
        sendReadFailure();
        return;
    }
    u8* out=buffer.data;
    if (!alreadyAttached) attach();
    u64 fetched = 0;
    bool smallReply=!usb && (tcpCoalesceSmallReplies||tcpDirectSmallReplies) && size<=LEGACY_HEX_SMALL_REPLY_BYTES;
    unsigned limit=usb?usbSvcReadBytes:MAX_LINE_LENGTH;
    if(limit!=32768 && limit!=65536 && limit!=131072) limit=MAX_LINE_LENGTH;
    while (fetched < size) {
        u64 chunk = read_chunk_bytes(size-fetched,limit);
        u8* dest = usb ? out + fetched : out;
        Result rc = readMem(dest, offset + fetched, chunk);
        if (R_FAILED(rc)) {
            detach();
            read_buffer_release(&buffer);
            sendReadFailure();
            return;
        }
        if (!usb && !(smallReply?measuredSmallHexReply(out,(size_t)chunk):measuredHexWrite(out,(size_t)chunk))) {
            detach();
            read_buffer_release(&buffer);
            return;
        }
        fetched += chunk;
    }
    detach();
    if (usb) sendReadData(out, size);
    else if(!smallReply) printf("\n");
    read_buffer_release(&buffer);
}

static void peekMultiCore(u64* offset, u64* size, u64 count, bool alreadyAttached)
{
    u64 totalSize = 0;
    for (u64 i = 0; i < count; i++) {
        if (!validReadRange(offset[i], size[i]) || size[i] > SIZE_MAX - totalSize) {
            if (alreadyAttached) detach();
            sendReadFailure();
            return;
        }
        totalSize += size[i];
    }
    if (totalSize == 0 || (usb && totalSize > UINT32_MAX)) {
        if (alreadyAttached) detach();
        sendReadFailure();
        return;
    }
    ReadBuffer buffer;
    if (!read_buffer_acquire_usb(&buffer,(size_t)totalSize,usb&&usbAlignedBuffers)) {
        if (alreadyAttached) detach();
        sendReadFailure();
        return;
    }
    u8* out=buffer.data;
    u64 ofs = 0;
    if (!alreadyAttached) attach();
    for (size_t i=0;i<(size_t)count;) {
        uint64_t length=0;
        size_t first=i;
        i=read_group(offset,size,(size_t)count,i,coalesceReads,&length);
        if (!length) continue;
        Result rc = readMem(out + ofs, offset[first], length);
        if (R_FAILED(rc)) {
            detach();
            read_buffer_release(&buffer);
            sendReadFailure();
            return;
        }
        ofs += length;
    }
    detach();
    sendReadData(out, totalSize);
    read_buffer_release(&buffer);
}

void peekInfinite(u64 offset, u64 size)
{
    peekInfiniteCore(offset,size,false);
}

void peekMulti(u64* offset,u64* size,u64 count)
{
    peekMultiCore(offset,size,count,false);
}

// Resolve a fresh base against the SAME debug handle that will read memory.
// No cross-command cache. Caller holds freezeMutex. Check the active PID
// again after base discovery to reject observed process changes.
static bool beginRelativeRead(bool mainBase,u64* base,u64* pidOut)
{
    uint64_t start=perf_start(perf_command_active);
    u64 pid=0,current=0;
    *base=0;
    bool ok=false;
    if (R_SUCCEEDED(pmdmntGetApplicationProcessId(&pid)) && pid!=0 && attachProcess(pid)) {
        // Preserve the original requirement for a valid main module even on heap reads.
        u64 main=getMainNsoBase(pid);
        if (main!=0) {
            *base=mainBase?main:getHeapBase(debughandle);
            ok=*base!=0 && R_SUCCEEDED(pmdmntGetApplicationProcessId(&current)) && current==pid;
        }
    }
    if (!ok) {
        detach();
        *base=0;
    }
    if(pidOut) *pidOut=ok?pid:0;
    perf_end(perf_command_active,PERF_METADATA,start,0,!ok);
    return ok;
}

void peekRelative(u64 offset,u64 size,bool mainBase)
{
    u64 base=0;
    if (!beginRelativeRead(mainBase,&base,NULL)) { sendReadFailure(); return; }
    if (!relative_read_resolve(base,&offset,&size,1)) {
        detach();
        sendReadFailure();
        return;
    }
    peekInfiniteCore(offset,size,true);
}

void peekRelativeMulti(u64* offsets,u64* sizes,u64 count,bool mainBase)
{
    u64 base=0;
    if (!beginRelativeRead(mainBase,&base,NULL)) { sendReadFailure(); return; }
    if (!relative_read_resolve(base,offsets,sizes,(size_t)count)) {
        detach();
        sendReadFailure();
        return;
    }
    peekMultiCore(offsets,sizes,count,true);
}

static bool attachedPointerWord(void* context,uint64_t address,uint64_t* value)
{
    (void)context;
    return R_SUCCEEDED(readMem((u8*)value,address,sizeof(*value)));
}
static bool sameActivePid(u64 pid)
{
    u64 current=0;
    return pid!=0 && R_SUCCEEDED(pmdmntGetApplicationProcessId(&current)) && current==pid;
}

void peekPointer(const PointerReadChain* chain)
{
    u64 base=0,pid=0,address=0;
    if(!chain||!chain->size||!beginRelativeRead(true,&base,&pid)) { sendReadFailure(); return; }
    if(!pointer_resolve_read(base,chain,attachedPointerWord,NULL,&address)||!sameActivePid(pid)) {
        detach();
        sendReadFailure();
        return;
    }
    // Preserve pointerPeek's full-response allocation and single final read.
    peekCore(address,chain->size,true);
}

void peekPointerMulti(const PointerReadChain* chains,size_t count)
{
    if(!chains||!count||count>40) { sendReadFailure(); return; }
    u64 offsets[40],sizes[40],total=0,base=0,pid=0;
    // Reject invalid aggregate allocation sizes before attaching.
    for(size_t i=0;i<count;i++) {
        if(!chains[i].jumps||!chains[i].count||!chains[i].size||chains[i].size>SIZE_MAX-total) {
            sendReadFailure(); return;
        }
        sizes[i]=chains[i].size;
        total+=sizes[i];
    }
    if(usb && total>UINT32_MAX) { sendReadFailure(); return; }
    if(!beginRelativeRead(true,&base,&pid)) { sendReadFailure(); return; }
    for(size_t i=0;i<count;i++) {
        if(!pointer_resolve_read(base,&chains[i],attachedPointerWord,NULL,&offsets[i])) {
            detach(); sendReadFailure(); return;
        }
    }
    if(!sameActivePid(pid)) { detach(); sendReadFailure(); return; }
    // All chains use the same process handle; output order is unchanged.
    peekMultiCore(offsets,sizes,count,true);
}

Result readMem(u8* out, u64 offset, u64 size)
{
    if (debughandle == 0 || !out || size == 0 || !validReadRange(offset, size))
        return MAKERESULT(Module_Libnx, LibnxError_BadInput);
    uint64_t start=perf_start(perf_command_active);
    Result rc = svcReadDebugProcessMemory(out, debughandle, offset, size);
    perf_end(perf_command_active,PERF_READ,start,size,R_FAILED(rc));
    if (R_FAILED(rc) && debugResultCodes)
        printf("svcReadDebugProcessMemory: %d\n", rc);
    return rc;
}

void click(HidNpadButton btn)
{
    initController();
    press(btn);
    svcSleepThread(buttonClickSleepTime * 1e+6L);
    release(btn);
}

void press(HidNpadButton btn)
{
    initController();
    controllerState.buttons |= btn;
    Result rc = hiddbgSetHdlsState(controllerHandle, &controllerState);
    if (R_FAILED(rc) && debugResultCodes)
        printf("hiddbgSetHdlsState: %d\n", rc);
}

void release(HidNpadButton btn)
{
    initController();
    controllerState.buttons &= ~btn;
    Result rc = hiddbgSetHdlsState(controllerHandle, &controllerState);
    if (R_FAILED(rc) && debugResultCodes)
        printf("hiddbgSetHdlsState: %d\n", rc);
}

void setStickState(int side, int dxVal, int dyVal)
{
    initController();
    if (side == JOYSTICK_LEFT)
    {
        controllerState.analog_stick_l.x = dxVal;
        controllerState.analog_stick_l.y = dyVal;
    }
    else
    {
        controllerState.analog_stick_r.x = dxVal;
        controllerState.analog_stick_r.y = dyVal;
    }
    hiddbgSetHdlsState(controllerHandle, &controllerState);
}

void reverseArray(u8* arr, int start, int end)
{
    int temp;
    while (start < end)
    {
        temp = arr[start];
        arr[start] = arr[end];
        arr[end] = temp;
        start++;
        end--;
    }
}

static bool addSignedOffset(u64 base, s64 delta, u64* result)
{
    if (delta >= 0) {
        if ((u64)delta > UINT64_MAX - base) return false;
        *result = base + (u64)delta;
    } else {
        u64 magnitude = (u64)(-(delta + 1)) + 1;
        if (magnitude > base) return false;
        *result = base - magnitude;
    }
    return true;
}

u64 followMainPointer(s64* jumps, size_t count)
{
    if (!jumps || count == 0) return 0;
    u64 pid = 0, offset = 0, address = 0;
    if (R_FAILED(pmdmntGetApplicationProcessId(&pid)) || !attachProcess(pid))
        return 0;
    offset = getMainNsoBase(pid);
    if (!offset) {
        detach();
        return 0;
    }
    for (size_t i = 0; i < count; i++) {
        if (!addSignedOffset(offset, jumps[i], &address) ||
            R_FAILED(readMem((u8*)&offset, address, sizeof offset)) || offset == 0) {
            detach();
            return 0;
        }
    }
    detach();
    return offset;
}

void touch(HidTouchState* state, u64 sequentialCount, u64 holdTime, bool hold, u8* token)
{
    initController();
    state->delta_time = holdTime; // only the first touch needs this for whatever reason
    for (u32 i = 0; i < sequentialCount; i++)
    {
        hiddbgSetTouchScreenAutoPilotState(&state[i], 1);
        svcSleepThread(holdTime);
        if (!hold)
        {
            hiddbgSetTouchScreenAutoPilotState(NULL, 0);
            svcSleepThread(pollRate * 1e+6L);
        }

        if ((*token) == 1)
            break;
    }

    if (hold) // send finger release event
    {
        hiddbgSetTouchScreenAutoPilotState(NULL, 0);
        svcSleepThread(pollRate * 1e+6L);
    }

    hiddbgUnsetTouchScreenAutoPilotState();
}

void key(HiddbgKeyboardAutoPilotState* states, u64 sequentialCount)
{
    initController();
    HiddbgKeyboardAutoPilotState tempState = { 0 };
    u32 i;
    for (i = 0; i < sequentialCount; i++)
    {
        memcpy(&tempState.keys, states[i].keys, sizeof(u64) * 4);
        tempState.modifiers = states[i].modifiers;
        hiddbgSetKeyboardAutoPilotState(&tempState);
        svcSleepThread(keyPressSleepTime * 1e+6L);

        if (i != (sequentialCount - 1))
        {
            if (memcmp(states[i].keys, states[i + 1].keys, sizeof(u64) * 4) == 0 && states[i].modifiers == states[i + 1].modifiers)
            {
                hiddbgSetKeyboardAutoPilotState(&dummyKeyboardState);
                svcSleepThread(pollRate * 1e+6L);
            }
        }
        else
        {
            hiddbgSetKeyboardAutoPilotState(&dummyKeyboardState);
            svcSleepThread(pollRate * 1e+6L);
        }
    }

    hiddbgUnsetKeyboardAutoPilotState();
}

void clickSequence(char* seq, u8* token)
{
    const char delim[] = ","; // NUL-terminated delimiter for reentrant tokenization
    const char startWait = 'W';
    const char startPress = '+';
    const char startRelease = '-';
    const char startLStick = '%';
    const char startRStick = '&';
    char* state = NULL;
    char* command = strtok_r(seq, delim, &state);
    HidNpadButton currKey = { 0 };
    u64 currentWait = 0;

    initController();
    while (command != NULL)
    {
        if ((*token) == 1)
            break;

        if (!strncmp(command, &startLStick, 1))
        {
            // l stick
            s64 x = parseStringToSignedLong(&command[1]);
            if (x > JOYSTICK_MAX) x = JOYSTICK_MAX;
            if (x < JOYSTICK_MIN) x = JOYSTICK_MIN;
            s64 y = 0;
            command = strtok_r(NULL, delim, &state);
            if (command != NULL)
                y = parseStringToSignedLong(command);
            if (y > JOYSTICK_MAX) y = JOYSTICK_MAX;
            if (y < JOYSTICK_MIN) y = JOYSTICK_MIN;
            setStickState(JOYSTICK_LEFT, (s32)x, (s32)y);
        }
        else if (!strncmp(command, &startRStick, 1))
        {
            // r stick
            s64 x = parseStringToSignedLong(&command[1]);
            if (x > JOYSTICK_MAX) x = JOYSTICK_MAX;
            if (x < JOYSTICK_MIN) x = JOYSTICK_MIN;
            s64 y = 0;
            command = strtok_r(NULL, delim, &state);
            if (command != NULL)
                y = parseStringToSignedLong(command);
            if (y > JOYSTICK_MAX) y = JOYSTICK_MAX;
            if (y < JOYSTICK_MIN) y = JOYSTICK_MIN;
            setStickState(JOYSTICK_RIGHT, (s32)x, (s32)y);
        }
        else if (!strncmp(command, &startPress, 1))
        {
            // press
            currKey = parseStringToButton(&command[1]);
            press(currKey);
        }
        else if (!strncmp(command, &startRelease, 1))
        {
            // release
            currKey = parseStringToButton(&command[1]);
            release(currKey);
        }
        else if (!strncmp(command, &startWait, 1))
        {
            // wait
            currentWait = parseStringToInt(&command[1]);
            svcSleepThread(currentWait * 1e+6l);
        }
        else
        {
            // click
            currKey = parseStringToButton(command);
            press(currKey);
            svcSleepThread(buttonClickSleepTime * 1e+6L);
            release(currKey);
        }

        command = strtok_r(NULL, delim, &state);
    }
}

// Only the USB dispatcher sends these frames. Once broken, suppress all
// subsequent responses (including echo) until it resets the transport.
bool usbResponseFailed=false;
static size_t usbResponseWrite(void* context,const void* data,size_t size)
{
    (void)context;
    return usbCommsWrite(data,size);
}
void sendUsbResponse(USBResponse response)
{
    if(usbResponseFailed) return;
    uint64_t start=perf_start(perf_command_active);
    LegacyUsbSendResult result=legacy_usb_send_response(response.size,response.data,usbResponseWrite,NULL);
    perf_end(perf_command_active,PERF_USB_TX,start,result.accepted,!result.ok);
    if(!result.ok) usbResponseFailed=true;
}
