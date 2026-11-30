#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include "read_buffer.h"

#define MAX_COMMAND_ARGS 4096
#define INLINE_COMMAND_ARGS 16

int parseArgs(char* origargstr, int (*callback)(int, char**))
{
    if(!origargstr || !callback) return -1;
    size_t length=strlen(origargstr);
    if(length==SIZE_MAX) return -1;
    ReadBuffer text;
    if(!read_buffer_acquire(&text,length+1)) return -1;
    char* argstr=(char*)text.data;
    memcpy(argstr,origargstr,length+1);

    // Tokenize once, growing only on actual argument boundaries.
    // Keep the private mutable text, including the original echo input.
    char* local[INLINE_COMMAND_ARGS];
    char** argv=local;
    size_t capacity=INLINE_COMMAND_ARGS;
    int argc=0,ret=-1;
    char* save=NULL;
    for(char* token=strtok_r(argstr," \r\n",&save);token;token=strtok_r(NULL," \r\n",&save)) {
        if(argc==MAX_COMMAND_ARGS) goto done;
        if((size_t)argc==capacity) {
            size_t next=capacity*2;
            if(next>MAX_COMMAND_ARGS) next=MAX_COMMAND_ARGS;
            char** grown;
            if(argv==local) {
                grown=malloc(next*sizeof(*grown));
                if(grown) memcpy(grown,local,capacity*sizeof(*grown));
            } else grown=realloc(argv,next*sizeof(*grown));
            if(!grown) goto done;
            argv=grown;
            capacity=next;
        }
        argv[argc++]=token;
    }
    ret=callback(argc,argc?argv:NULL);
done:
    if(argv!=local) free(argv);
    read_buffer_release(&text);
    return ret;
}
