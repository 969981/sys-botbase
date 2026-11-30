#include <assert.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include "legacy_frame.h"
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
int main(void)
{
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
