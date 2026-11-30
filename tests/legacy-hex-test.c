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
static void compare_vector_boundaries(void)
{
    // Exact allocations plus deliberate byte offsets and output canaries.
    // Exercise all vector/tail sizes, mixed case, and invalid byte in every lane.
    const char digits[]="0123456789aBcDeF";
    for(size_t n=0;n<=129;n++) {
        uint8_t* data=malloc(n+1);
        char* encoded=malloc(2*n+3);
        char* scalar=malloc(2*n+1);
        uint8_t* decoded=malloc(n+2);
        assert(data&&encoded&&scalar&&decoded);
        for(size_t i=0;i<n;i++)data[i+1]=(uint8_t)(n*17+i*29);
        memset(encoded,0x5A,2*n+3);
        legacy_hex_encode(data+1,n,encoded+1);
        legacy_hex_encode_scalar(data+1,n,scalar);
        assert(!memcmp(encoded+1,scalar,2*n)&&encoded[0]==0x5A&&encoded[2*n+1]==0x5A);
        for(size_t i=0;i<n;i++) {
            encoded[1+2*i]=digits[data[i+1]>>4];
            encoded[2+2*i]=digits[data[i+1]&15];
        }
        memset(decoded,0x5A,n+2);
        legacy_decode_bytes(encoded+1,2*n,true,decoded+1);
        assert(!memcmp(data+1,decoded+1,n)&&decoded[0]==0x5A&&decoded[n+1]==0x5A);
        if(n) {
            reference_decode(encoded+1,2*n-1,true,data+1);
            legacy_decode_bytes(encoded+1,2*n-1,true,decoded+1);
            assert(!memcmp(data+1,decoded+1,n));
        }
        free(data);free(encoded);free(scalar);free(decoded);
    }
    for(unsigned lane=0;lane<32;lane++) {
        for(unsigned c=0;c<256;c++) {
            char input[64];memset(input,'A',sizeof input);input[lane]=(char)c;
            uint8_t ref[32],actual[32];
            reference_decode(input,sizeof input,true,ref);
            legacy_decode_bytes(input,sizeof input,true,actual);
            assert(!memcmp(ref,actual,sizeof ref));
#if LEGACY_HEX_HAS_NEON
            uint8_t block[16];memset(block,0x5A,sizeof block);
            bool valid=legacy_digit((unsigned char)c,true)>=0;
            assert(legacy_neon_decode16(input,block)==valid);
            if(valid)assert(!memcmp(block,ref,16));
            else for(size_t i=0;i<16;i++)assert(block[i]==0x5A);
#endif
        }
    }
    printf("HEX vector boundaries: 130 lengths, 8192 lane cases, unaligned buffers and canaries passed; NEON=%d.\n",LEGACY_HEX_HAS_NEON);
}

static void benchmark_decode(void)
{
    const size_t n=1024*1024;
    const char digits[]="0123456789aBcDeF";
    char* input=malloc(n*2);uint8_t* old=malloc(n),*fast=malloc(n),*scalar=malloc(n);
    assert(input&&old&&fast&&scalar);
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
        legacy_decode_bytes_scalar(input,n*2,true,scalar);
        assert(scalar[(size_t)repeat*12345]==(uint8_t)((size_t)repeat*12345));
    }
    double scalar_time=seconds()-begin;
    begin=seconds();
    for(int repeat=0;repeat<8;repeat++) {
        legacy_decode_bytes(input,n*2,true,fast);
        assert(fast[(size_t)repeat*12345]==(uint8_t)((size_t)repeat*12345));
    }
    double b=seconds()-begin;
    assert(!memcmp(old,fast,n)&&!memcmp(old,scalar,n));
    printf("Host 8 MiB decoding: strtoul %.3f ms, scalar %.3f ms, selected %.3f ms; NEON=%d (not Switch throughput).\n",a*1000,scalar_time*1000,b*1000,LEGACY_HEX_HAS_NEON);
    free(input);free(old);free(fast);free(scalar);
}
typedef struct {
    size_t blocks, encoded, written;
    int state;
} HexObservation;
static void observe(void* context,bool encoding,bool begin,size_t bytes,bool ok)
{
    HexObservation* o=context;
    assert(ok);
    assert(o->state==(encoding?(begin?0:1):(begin?2:3)));
    if(!begin&&encoding) o->encoded+=bytes;
    if(!begin&&!encoding) { o->written+=bytes; o->blocks++; }
    o->state=(o->state+1)%4;
}
static void compare_output_blocks(void)
{
    const size_t blocks[]={512,2048,4096,8192,16384};
    const size_t n=32769;
    uint8_t* data=malloc(n);char* expected=malloc(n*2),*actual=malloc(n*2);
    assert(data&&expected&&actual);
    for(size_t i=0;i<n;i++)data[i]=(uint8_t)i;
    legacy_hex_encode_scalar(data,n,expected);
    for(size_t j=0;j<sizeof blocks/sizeof blocks[0];j++) {
        size_t block=blocks[j];
        char* scratch=malloc(block*2);assert(scratch);
        FILE* sink=tmpfile();assert(sink);
        HexObservation o={0};
        assert(legacy_hex_write_buffered(sink,data,n,scratch,block,observe,&o));
        assert(o.state==0&&o.encoded==n&&o.written==2*n&&o.blocks==(n+block-1)/block);
        assert(fflush(sink)==0);rewind(sink);
        assert(fread(actual,1,n*2,sink)==n*2&&fgetc(sink)==EOF&&!memcmp(expected,actual,n*2));
        fclose(sink);
        sink=fopen("/dev/null","wb");assert(sink);
        double begin=seconds();
        for(int k=0;k<128;k++)assert(legacy_hex_write_buffered(sink,data,n,scratch,block,NULL,NULL));
        assert(fflush(sink)==0);
        printf("Host HEX block %zu: %zu blocks per request, %.3f ms for 128 requests (stdio fixture only).\n",block,o.blocks,(seconds()-begin)*1000);
        fclose(sink);free(scratch);
    }
    free(data);free(expected);free(actual);
    puts("HEX output blocks: 5 sizes, exact bytes, observer stage order and byte counts passed.");
}
static void compare_small_replies(void)
{
    const size_t lengths[]={0,1,8,15,16,17,344,448,512,1023,1024};
    uint8_t data[LEGACY_HEX_SMALL_REPLY_BYTES];
    char expected[LEGACY_HEX_SMALL_REPLY_BYTES*2+1],actual[sizeof expected];
    for(size_t i=0;i<sizeof data;i++) data[i]=(uint8_t)i;
    for(size_t i=0;i<sizeof lengths/sizeof lengths[0];i++) {
        size_t n=lengths[i];
        legacy_hex_encode_scalar(data,n,expected);
        expected[n*2]='\n';
        FILE* sink=tmpfile();assert(sink);
        HexObservation o={0};
        assert(legacy_hex_write_small_reply(sink,data,n,observe,&o));
        assert(o.blocks==1&&o.state==0&&o.encoded==n&&o.written==n*2);
        assert(fflush(sink)==0);rewind(sink);
        assert(fread(actual,1,n*2+1,sink)==n*2+1&&fgetc(sink)==EOF);
        assert(!memcmp(expected,actual,n*2+1));
        fclose(sink);
    }
    FILE* sink=tmpfile();assert(sink);
    assert(!legacy_hex_write_small_reply(sink,data,sizeof data+1,NULL,NULL));
    assert(!legacy_hex_write_small_reply(sink,NULL,1,NULL,NULL));
    assert(ftell(sink)==0);fclose(sink);
    // Linux host and QEMU both expose /dev/full. Disable stdio buffering
    // so a failed write is observable immediately, not at later fflush.
    sink=fopen("/dev/full","wb");assert(sink);
    assert(setvbuf(sink,NULL,_IONBF,0)==0);
    assert(!legacy_hex_write_small_reply(sink,data,448,NULL,NULL));
    assert(ferror(sink));fclose(sink);
    puts("Small HEX replies: 11 sizes, exact LF framing, metric byte counts, bounds and output failure passed.");
}
int main(void)
{
#ifdef EXPECT_NEON
    assert(LEGACY_HEX_HAS_NEON==EXPECT_NEON);
#endif
    compare_decode();
    compare_vector_boundaries();
    compare_output_blocks();
    compare_small_replies();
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
    fclose(sink);
    char* scalar_hex=malloc(2*size),*selected_hex=malloc(2*size);
    assert(scalar_hex&&selected_hex);
    begin=seconds();
    for(int repeat=0;repeat<8;repeat++) {
        legacy_hex_encode_scalar(data,size,scalar_hex);
        assert(scalar_hex[0]=='0');
    }
    double scalar_encode=seconds()-begin;
    begin=seconds();
    for(int repeat=0;repeat<8;repeat++) {
        legacy_hex_encode(data,size,selected_hex);
        assert(selected_hex[0]=='0');
    }
    double selected_encode=seconds()-begin;
    assert(!memcmp(scalar_hex,selected_hex,2*size));
    printf("Host 8 MiB pure encoding: scalar %.3f ms, selected %.3f ms; NEON=%d.\n",scalar_encode*1000,selected_encode*1000,LEGACY_HEX_HAS_NEON);
    free(scalar_hex);free(selected_hex);free(data);
    printf("HEX byte-equivalence: %zu cases passed (all byte values covered).\n",sizeof sizes/sizeof sizes[0]);
    printf("Host 8 MiB encoding: legacy %.3f ms, lookup %.3f ms (not Switch throughput).\n",old*1000,fast*1000);
    return 0;
}
