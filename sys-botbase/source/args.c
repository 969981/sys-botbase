#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include "read_buffer.h"

// Bound argument vectors before handlers allocate legacy stack arrays.
#define MAX_COMMAND_ARGS 4096
#define INLINE_COMMAND_ARGS 16

int parseArgs(char* origargstr, int (*callback)(int, char**))
{
    // Keep a private mutable copy so callbacks, nested parsing and echo
    // preserve the historical lifetime and original command bytes.
    if(!origargstr || !callback) return -1;
    size_t length=strlen(origargstr);
    ReadBuffer text;
    if(!read_buffer_acquire(&text,length+1)) return -1;
    char* argstr=(char*)text.data;
    memcpy(argstr,origargstr,length+1);

    size_t capacity=1;
    for(const char* p=origargstr;*p;p++)
        if(*p==' '||*p=='\r'||*p=='\n') {
            if(capacity<MAX_COMMAND_ARGS) capacity++;
        }
    char* local[INLINE_COMMAND_ARGS];
    char** argv=capacity<=INLINE_COMMAND_ARGS?local:malloc(capacity*sizeof(*argv));
    if(!argv) {
        read_buffer_release(&text);
        return -1;
    }
    int argc=0;
    int ret=-1;
    char* save=NULL;
    for(char* p=strtok_r(argstr," \r\n",&save);p;p=strtok_r(NULL," \r\n",&save)) {
        if(argc==MAX_COMMAND_ARGS) goto done;
        argv[argc++]=p;
    }
    ret=callback(argc,argc?argv:NULL);
done:
    if(argv!=local) free(argv);
    read_buffer_release(&text);
    return ret;
}
