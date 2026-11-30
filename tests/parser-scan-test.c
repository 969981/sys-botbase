#include <assert.h>
#include <stdint.h>
#include <time.h>
#include "args.h"

#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include "read_buffer.h"

// Bound argument vectors before handlers allocate legacy stack arrays.
#define MAX_COMMAND_ARGS 4096
#define INLINE_COMMAND_ARGS 16

static int previousParseArgs(char* origargstr, int (*callback)(int, char**))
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


static uint64_t hash;
static int capture(int argc,char** argv)
{
    hash=1469598103934665603ULL;
    assert((argc==0)==(argv==NULL));
    for(int i=0;i<argc;i++) {
        for(const unsigned char* p=(const unsigned char*)argv[i];*p;p++)
            hash=(hash^*p)*1099511628211ULL;
        hash=(hash^255u)*1099511628211ULL;
    }
    return argc;
}
static void compare(char* line)
{
    char* copy=strdup(line);assert(copy);
    hash=0;
    int before=previousParseArgs(line,capture);uint64_t expected=hash;
    hash=0;
    int after=parseArgs(line,capture);
    assert(before==after&&hash==expected&&!strcmp(copy,line));
    free(copy);
}
static uint32_t rng=0x12345678;
static uint32_t next_random(void)
{
    rng^=rng<<13;rng^=rng>>17;rng^=rng<<5;return rng;
}
static double seconds(void)
{
    struct timespec t;clock_gettime(CLOCK_MONOTONIC,&t);
    return t.tv_sec+t.tv_nsec/1000000000.0;
}
int main(void)
{
    char line[9000];
    const char chars[]="abcDEF0123\r\n  \t*+-";
    for(size_t i=0;i<4096;i++) {
        size_t n=next_random()%2048;
        for(size_t j=0;j<n;j++)line[j]=chars[next_random()%(sizeof chars-1)];
        line[n]=0;compare(line);
    }
    const size_t counts[]={0,1,15,16,17,31,32,33,63,64,65,127,128,129,255,256,257,511,512,513,1023,1024,1025,2047,2048,2049,4095,4096,4097};
    for(size_t k=0;k<sizeof counts/sizeof counts[0];k++) {
        size_t n=counts[k];
        for(size_t i=0;i<n;i++){line[2*i]='x';line[2*i+1]=' ';}
        line[2*n]=0;compare(line);
    }
    memset(line,' ',sizeof line-1);line[sizeof line-1]=0;line[0]='x';compare(line);
    puts("Parser parity: 4096 generated strings, 29 argument boundaries and sparse separators passed.");
    char ordinary[]="peekAbsolute 0x0000000000001000 448\r\n";
    const int repeats=200000;
    double start=seconds();
    uint64_t sum=0;
    for(int i=0;i<repeats;i++) {assert(previousParseArgs(ordinary,capture)==3);sum+=hash;}
    double old=seconds()-start;
    start=seconds();
    uint64_t actual=0;
    for(int i=0;i<repeats;i++){assert(parseArgs(ordinary,capture)==3);actual+=hash;}
    double current=seconds()-start;
    assert(sum==actual);
    printf("Host parser %d commands: previous %.3f ms, one-pass %.3f ms (includes callback; not Switch).\n",repeats,old*1000,current*1000);
    return 0;
}
