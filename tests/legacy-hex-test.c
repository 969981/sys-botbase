#include "legacy_hex.h"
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
int main(void)
{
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
