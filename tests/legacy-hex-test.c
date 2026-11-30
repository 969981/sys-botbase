#include "legacy_hex.h"
#include "legacy_hex_decode.h"
#include <assert.h>
#include <stdlib.h>
#include <string.h>
#include <time.h>

static void compare(size_t size)
{
    uint8_t* data = malloc(size ? size : 1);
    char* expected = malloc(2 * size + 2);
    char* actual = malloc(2 * size + 2);
    assert(data && expected && actual);
    for (size_t i=0;i<size;i++) {
        data[i]=(uint8_t)i;
        snprintf(expected+2*i,3,"%02X",(unsigned)data[i]);
    }
    expected[2*size]='\n';
    expected[2*size+1]=0;
    FILE* stream=tmpfile(); assert(stream);
    assert(legacy_hex_write(stream,data,size));
    assert(fputc('\n',stream)!=EOF);
    assert(fflush(stream)==0);
    rewind(stream);
    assert(fread(actual,1,2*size+1,stream)==2*size+1);
    assert(fgetc(stream)==EOF);
    assert(memcmp(actual,expected,2*size+1)==0);
    fclose(stream);
    free(data); free(expected); free(actual);
}
static double seconds(void) {
    struct timespec t; timespec_get(&t,TIME_UTC);
    return t.tv_sec + t.tv_nsec / 1000000000.0;
}
static void reference_decode(const char* text,size_t length,bool hex,uint8_t* out)
{
    size_t i=0,pos=0;
    char pair[3]={0};
    if(length&1u) {
        pair[0]='0';pair[1]=text[i++];
        out[pos++]=(uint8_t)strtoul(pair,NULL,hex?16:10);
    }
    while(i<length) {
        pair[0]=text[i];pair[1]=text[i+1];i+=2;
        out[pos++]=(uint8_t)strtoul(pair,NULL,hex?16:10);
    }
}
static void compare_decode(void)
{
    // All non-NUL byte pairs in both bases, including non-ASCII and
    // malformed legacy input. Single digits cover odd-length padding.
    char pair[3]={0}; uint8_t expected=0,actual=0;
    for(int hex=0;hex<2;hex++) {
        for(unsigned a=1;a<256;a++) {
            pair[0]=(char)a;
            reference_decode(pair,1,hex,&expected);
            legacy_decode_bytes(pair,1,hex,&actual);
            assert(expected==actual);
            for(unsigned b=1;b<256;b++) {
                pair[1]=(char)b;
                reference_decode(pair,2,hex,&expected);
                legacy_decode_bytes(pair,2,hex,&actual);
                assert(expected==actual);
            }
        }
    }
    const char* cases[]={"","0","0x","0X","0x1","0x123","0xFF00aB","axff","0Xff","123","-1","0x-1","0x1g","1 2","0x+f","0x 1","0x0x","0x\tF"};
    for(size_t i=0;i<sizeof(cases)/sizeof(cases[0]);i++) {
        const char* input=cases[i];size_t n=strlen(input);
        bool hex=n>2&&input[1]=='x';
        if(hex){input+=2;n-=2;}
        uint8_t ref[32]={0};reference_decode(input,n,hex,ref);
        size_t count=99;uint8_t* data=legacy_decode_argument(cases[i],&count);
        assert(data&&count==(n+1)/2&&!memcmp(data,ref,count));free(data);
    }
    size_t count=99;
    assert(!legacy_decode_argument(NULL,&count)&&count==0);
    assert(!legacy_decode_argument("0x12",NULL));
    puts("HEX decode equivalence: 130050 byte pairs, 510 odd digits, 18 legacy arguments and null guards passed.");
}
static void benchmark_decode(void)
{
    const size_t n=1024*1024;
    const char digits[]="0123456789aBcDeF";
    char* input=malloc(n*2);uint8_t* old=malloc(n),*fast=malloc(n);
    assert(input&&old&&fast);
    for(size_t i=0;i<n;i++) {
        input[2*i]=digits[(i>>4)&15];input[2*i+1]=digits[i&15];
    }
    double begin=seconds();
    for(int repeat=0;repeat<8;repeat++) {
        reference_decode(input,n*2,true,old);
        assert(old[(size_t)repeat*12345]==(uint8_t)((size_t)repeat*12345));
    }
    double a=seconds()-begin;
    begin=seconds();
    for(int repeat=0;repeat<8;repeat++) {
        legacy_decode_bytes(input,n*2,true,fast);
        assert(fast[(size_t)repeat*12345]==(uint8_t)((size_t)repeat*12345));
    }
    double b=seconds()-begin;
    assert(!memcmp(old,fast,n));
    printf("Host 8 MiB decoding: strtoul %.3f ms, scalar fast %.3f ms (not Switch throughput).\n",a*1000,b*1000);
    free(input);free(old);free(fast);
}
int main(void)
{
    compare_decode();
    benchmark_decode();
    const size_t sizes[]={0,1,8,256,344,448,2047,2048,2049,22016,32768,131072,1048576};
    for (size_t i=0;i<sizeof sizes/sizeof sizes[0];i++) compare(sizes[i]);
    // Verify 1 MiB streaming against the legacy byte-for-byte printf contract.
    // Performance measures only host stdio encoding/output, not Switch I/O.
    const size_t size=1024*1024;
    uint8_t* data=malloc(size); assert(data);
    for(size_t i=0;i<size;i++) data[i]=(uint8_t)i;
    FILE* sink=fopen("/dev/null","wb"); assert(sink);
    double begin=seconds();
    for(int repeat=0;repeat<8;repeat++)
        for(size_t i=0;i<size;i++) fprintf(sink,"%02X",(unsigned)data[i]);
    assert(fflush(sink)==0);
    double old=seconds()-begin;
    begin=seconds();
    for(int repeat=0;repeat<8;repeat++) assert(legacy_hex_write(sink,data,size));
    assert(fflush(sink)==0);
    double fast=seconds()-begin;
    fclose(sink); free(data);
    printf("HEX byte-equivalence: %zu cases passed (all byte values covered).\n",sizeof sizes/sizeof sizes[0]);
    printf("Host 8 MiB encoding: legacy %.3f ms, lookup %.3f ms (not Switch throughput).\n",old*1000,fast*1000);
    return 0;
}
