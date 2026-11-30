#include <assert.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include "legacy_frame.h"
#include "legacy_socket.h"
#include <signal.h>
#include "args.h"

static int callback(int argc, char** argv)
{
    if (!argc) { assert(argv == NULL); return 17; }
    assert(strcmp(argv[0], "peek") == 0);
    assert(argc == 3);
    assert(strcmp(argv[1], "0x10") == 0);
    assert(strcmp(argv[2], "4") == 0);
    return 42;
}
static int never_called(int argc, char** argv)
{
    (void)argc; (void)argv;
    abort();
}
static void feed(char* b, size_t cap, size_t* used, const char* data, int* lines)
{
    for (; *data; data++) {
        LegacyLineResult state = legacy_line_feed(b, cap, used, *data);
        assert(state != LEGACY_INVALID);
        if (state == LEGACY_LINE) {
            assert(parseArgs(b, callback) == 42);
            *used = 0;
            ++*lines;
        }
    }
}
static void test_socket_lifecycle(void)
{
    int a[2], b[2];
    assert(socketpair(AF_UNIX, SOCK_STREAM, 0, a)==0);
    assert(socketpair(AF_UNIX, SOCK_STREAM, 0, b)==0);
    int alias = dup(a[0]);
    assert(alias>=0);
    FILE* output=fdopen(alias,"w");
    assert(output);
    assert(setvbuf(output,NULL,_IONBF,0)==0);
    assert(fputs("first",output)>=0);
    char data[5];
    assert(recv(a[1],data,sizeof data,MSG_WAITALL)==5 && memcmp(data,"first",5)==0);
    legacy_socket_drop(a[0]);
    // Peer EOF even while the aliased descriptor remains open.
    assert(recv(a[1],data,sizeof data,0)==0);
    assert(fputs("failed",output)==EOF && ferror(output));
    assert(legacy_output_bind(output,alias,b[0])==0 && !ferror(output));
    assert(fputs("fresh",output)>=0 && fflush(output)==0);
    assert(recv(b[1],data,sizeof data,MSG_WAITALL)==5 && memcmp(data,"fresh",5)==0);
    legacy_socket_drop(b[0]);
    assert(recv(b[1],data,sizeof data,0)==0);
    assert(fclose(output)==0);
    close(a[1]); close(b[1]);
    puts("Legacy socket alias shutdown, sticky error recovery and next-client output passed (host only).");
}
static void test_async_reply_owner(void)
{
    int a[2], b[2];
    assert(socketpair(AF_UNIX, SOCK_STREAM, 0, a)==0);
    assert(socketpair(AF_UNIX, SOCK_STREAM, 0, b)==0);
    int reply=legacy_reply_capture(a[0]);
    assert(reply>=0 && reply!=a[0]);
    // A later client can become stdout owner without changing the task owner.
    int alias=dup(b[0]);
    assert(alias>=0);
    FILE* output=fdopen(alias,"w");
    assert(output);
    assert(fputs("other",output)>=0 && fflush(output)==0);
    assert(legacy_reply_done(reply)==0);
    char data[5];
    assert(recv(a[1],data,5,MSG_WAITALL)==5 && memcmp(data,"done\n",5)==0);
    assert(recv(b[1],data,5,MSG_WAITALL)==5 && memcmp(data,"other",5)==0);
    // A disconnected owner must not route a late done to a reused fd number.
    reply=legacy_reply_capture(a[0]);
    assert(reply>=0);
    int old=a[0];
    legacy_socket_drop(a[0]);
    assert(recv(a[1],data,5,0)==0);
    assert(dup2(b[0],old)==old);
    assert(legacy_reply_done(reply)<0);
    assert(send(old,"fresh",5,0)==5);
    assert(recv(b[1],data,5,MSG_WAITALL)==5 && memcmp(data,"fresh",5)==0);
    close(old);
    assert(fclose(output)==0);
    close(a[1]); close(b[0]); close(b[1]);
    puts("Async completion owner and disconnected descriptor reuse passed (host only).");
}
int main(void)
{
    signal(SIGPIPE,SIG_IGN);
    test_socket_lifecycle();
    test_async_reply_owner();
    char a[64], b[64]; size_t ua=0, ub=0; int lines=0;
    feed(a,sizeof a,&ua,"peek 0x",&lines);
    assert(lines == 0);
    feed(b,sizeof b,&ub,"peek 0x10 4\n",&lines);
    feed(a,sizeof a,&ua,"10 4\r\npeek 0x10 4\n",&lines);
    assert(lines == 3 && ua == 0 && ub == 0);
    for (size_t i=0;i<sizeof a-1;i++)
        assert(legacy_line_feed(a,sizeof a,&ua,'X') == LEGACY_MORE);
    assert(legacy_line_feed(a,sizeof a,&ua,'\n') == LEGACY_LINE);
    assert(legacy_line_feed(a,sizeof a,&ua,'X') == LEGACY_INVALID);
    ua=0;
    assert(legacy_line_feed(a,sizeof a,&ua,'\0') == LEGACY_INVALID);
    assert(parseArgs(" \r\n",callback) == 17);
    char* big=malloc(9000); assert(big);
    for(int i=0;i<4097;i++) { big[2*i]='x'; big[2*i+1]=' '; }
    big[8194]=0;
    assert(parseArgs(big,never_called) == -1);
    free(big);
    assert(legacy_usb_header_valid(20,4,1024*1024));
    assert(!legacy_usb_header_valid(20,3,1024*1024));
    assert(!legacy_usb_header_valid(2,4,1024*1024));
    assert(!legacy_usb_header_valid(1024*1024+1,4,1024*1024));
    assert(legacy_usb_payload_valid(20,18));
    assert(legacy_usb_payload_valid(20,20));
    assert(!legacy_usb_payload_valid(20,19));
    assert(!legacy_usb_payload_valid(20,17));
    assert(!legacy_usb_payload_valid(0,0));
    puts("Legacy line, parser and USB framing helper tests passed (host only).");
    return 0;
}
