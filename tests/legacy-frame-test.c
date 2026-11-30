#include <assert.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include "legacy_frame.h"
#include "legacy_socket.h"
#include "performance_profile.h"
#include "performance_metrics.h"
#include "relative_read.h"
#include "pointer_read.h"
#include "metadata_query.h"
#include "read_buffer.h"
#include "legacy_usb_response.h"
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
static void test_performance_profile(void)
{
    PerformanceProfile p=performance_legacy();
    assert(p.sleep_ms==50 && !p.tcp_no_delay);
    const char* valid[]={
        "[Performance]\nMode=Legacy\n",
        "[Performance]\r\nMode=Fast\r\n",
        "# comment\n MainLoopSleepTime = 7\n TcpNoDelay = FALSE\n Mode = fast\n",
        "Mode=Legacy\nMainLoopSleepTime=0\nTcpNoDelay=true\n"
    };
    const unsigned waits[]={50,0,7,0};
    const bool nd[]={false,true,false,true};
    for(size_t i=0;i<sizeof(valid)/sizeof(valid[0]);++i) {
        assert(performance_parse(valid[i],strlen(valid[i]),&p));
        assert(p.sleep_ms==waits[i] && p.tcp_no_delay==nd[i]);
    }
    const char* invalid[]={"","Mode=Unknown","Mode=Fast\nMode=Legacy","Mode=Fast\nMainLoopSleepTime=-1","Mode=Fast\nMainLoopSleepTime=1001","Mode=Fast\nTcpNoDelay=maybe","Mode=Fast\nUnknown=1","TcpNoDelay=true","[Other]\nMode=Fast","Mode=Fast\nTcpNoDelay=true\nTcpNoDelay=false","Mode=Fast\nMainLoopSleepTime=99999999999999"};
    for(size_t i=0;i<sizeof(invalid)/sizeof(invalid[0]);++i) {
        p=performance_fast();
        assert(!performance_parse(invalid[i],strlen(invalid[i]),&p));
        assert(p.sleep_ms==50 && !p.tcp_no_delay);
    }
    const char nul[]="Mode=Fast\0bad";
    assert(!performance_parse(nul,sizeof(nul)-1,&p));
    char huge[PERFORMANCE_CONFIG_MAX+1]; memset(huge,'x',sizeof huge);
    assert(!performance_parse(huge,sizeof huge,&p));
    int fd=socket(AF_INET,SOCK_STREAM,0);
    assert(fd>=0);
    int value=0; socklen_t n=sizeof value;
    assert(performance_apply_tcp(fd,false)==0);
    assert(getsockopt(fd,IPPROTO_TCP,TCP_NODELAY,&value,&n)==0 && value==0);
    assert(performance_apply_tcp(fd,true)==0);
    assert(getsockopt(fd,IPPROTO_TCP,TCP_NODELAY,&value,&n)==0 && value!=0);
    close(fd);
    puts("Performance profiles: 4 valid, 13 invalid, Legacy fallback and TCP_NODELAY passed (host only).");
}
static void test_performance_metrics(void)
{
    PerfCounter c={0};
    perf_record(&c,10,8,false);
    perf_record(&c,20,344,true);
    perf_record(&c,5,448,false);
    assert(c.count==3 && c.ticks==35 && c.max_ticks==20 && c.bytes==800 && c.errors==1);
    perf_record(&c,UINT64_MAX,UINT64_MAX,true);
    assert(c.count==4 && c.ticks==UINT64_MAX && c.max_ticks==UINT64_MAX && c.bytes==UINT64_MAX && c.errors==2);
    for(int i=0;i<PERF_STAGE_COUNT;i++) assert(perf_stage_find(perf_stage_name((PerfStage)i))==i);
    assert(perf_stage_find("unknown")==-1);
    PerformanceProfile p=performance_fast();
    assert(!p.metrics);
    const char* on="Mode=Fast\nMetrics=true";
    assert(performance_parse(on,strlen(on),&p) && p.metrics);
    const char* off="Mode=Legacy\nMetrics=false";
    assert(performance_parse(off,strlen(off),&p) && !p.metrics);
    const char* bad="Mode=Fast\nMetrics=maybe";
    assert(!performance_parse(bad,strlen(bad),&p) && !p.metrics && p.sleep_ms==50);
    const char* duplicate="Mode=Fast\nMetrics=true\nMetrics=false";
    assert(!performance_parse(duplicate,strlen(duplicate),&p) && !p.metrics);
    assert(PERF_SLEEP==10 && PERF_HEX_ENCODE==11 && PERF_HEX_WRITE==12 && PERF_STAGE_COUNT==13);
    puts("Firmware metrics: 13 stages, original indices, accumulation, saturation and default-off config passed (host only).");
}
static void test_relative_read_ranges(void)
{
    uint64_t offsets[]={8,0,16},sizes[]={8,344,448};
    assert(relative_read_resolve(0x1000,offsets,sizes,3));
    assert(offsets[0]==0x1008 && offsets[1]==0x1000 && offsets[2]==0x1010);
    uint64_t bad[]={1,UINT64_MAX},lengths[]={1,1};
    assert(!relative_read_resolve(0x1000,bad,lengths,2));
    assert(bad[0]==1 && bad[1]==UINT64_MAX);
    uint64_t end[]={UINT64_MAX-0x1000},size[]={1};
    assert(!relative_read_resolve(0x1000,end,size,1));
    assert(end[0]==UINT64_MAX-0x1000);
    assert(!relative_read_resolve(0,offsets,sizes,3));
    assert(!relative_read_resolve(1,offsets,sizes,0));
    assert(!relative_read_resolve(1,NULL,sizes,3));
    uint64_t zero[]={UINT64_MAX-1},empty[]={0};
    assert(relative_read_resolve(1,zero,empty,1) && zero[0]==UINT64_MAX);
    puts("Relative read ranges: order, overflow, no partial mutation and empty range passed (host only).");
}
typedef struct { size_t calls; bool fail; bool zero; } PointerFixture;
static bool mock_pointer_word(void* context,uint64_t address,uint64_t* value)
{
    PointerFixture* f=context;
    ++f->calls;
    if(f->fail) return false;
    if(f->zero) { *value=0; return true; }
    if(address==0x1010) { *value=0x2000; return true; }
    if(address==0x1ff8) { *value=0x3000; return true; }
    return false;
}
static void test_pointer_read(void)
{
    const int64_t jumps[]={16,-8};
    PointerReadChain chain={jumps,2,24,448};
    PointerFixture f={0};
    uint64_t result=0;
    assert(pointer_resolve_read(0x1000,&chain,mock_pointer_word,&f,&result));
    assert(result==0x3018 && f.calls==2);
    chain.final_jump=-24;
    assert(pointer_resolve_read(0x1000,&chain,mock_pointer_word,&f,&result) && result==0x2fe8);
    chain.final_jump=INT64_MIN;
    assert(!pointer_resolve_read(0x1000,&chain,mock_pointer_word,&f,&result) && result==0x2fe8);
    chain.final_jump=0;
    chain.size=UINT64_MAX;
    assert(!pointer_resolve_read(0x1000,&chain,mock_pointer_word,&f,&result));
    chain.size=8;
    f.fail=true;
    assert(!pointer_resolve_read(0x1000,&chain,mock_pointer_word,&f,&result));
    f.fail=false; f.zero=true;
    assert(!pointer_resolve_read(0x1000,&chain,mock_pointer_word,&f,&result));
    f.zero=false;
    size_t calls=f.calls;
    int64_t overflow[]={INT64_MAX};
    chain.jumps=overflow; chain.count=1;
    assert(!pointer_resolve_read(UINT64_MAX-1,&chain,mock_pointer_word,&f,&result) && f.calls==calls);
    chain.jumps=jumps; chain.count=0;
    assert(!pointer_resolve_read(0x1000,&chain,mock_pointer_word,&f,&result) && f.calls==calls);
    assert(pointer_add_signed(UINT64_C(1)<<63,INT64_MIN,&result)&&result==0);
    assert(!pointer_add_signed(UINT64_MAX,1,&result));
    puts("Pointer read resolver: positive/negative jumps, final offset, null/failure and overflow passed (host only).");
}
static void test_metadata_query(void)
{
    for(int i=0;i<META_QUERY_COUNT;i++) {
        MetadataPlan p={0};
        assert(metadata_query_plan((MetadataQuery)i,&p));
        assert(p.heap==(i==META_QUERY_HEAP));
        assert(p.title==(i==META_QUERY_TITLE));
        assert(p.version==(i==META_QUERY_VERSION));
        assert(p.build==(i==META_QUERY_BUILD));
    }
    MetadataPlan p={0};
    assert(!metadata_query_plan((MetadataQuery)-1,&p));
    assert(!metadata_query_plan(META_QUERY_COUNT,&p));
    assert(!metadata_query_plan(META_QUERY_MAIN,NULL));
    assert(metadata_main_module_index(-1)==-1 && metadata_main_module_index(0)==-1);
    assert(metadata_main_module_index(1)==0 && metadata_main_module_index(2)==1 && metadata_main_module_index(3)==0);
    puts("Metadata query plan: 5 selective paths, legacy module selection and invalid query passed (host only).");
}
static void test_read_buffer_and_groups(void)
{
    const size_t lengths[]={1,8,344,448,1024,1025,32768};
    for(size_t i=0;i<sizeof(lengths)/sizeof(lengths[0]);i++) {
        ReadBuffer a,b;
        assert(read_buffer_acquire(&a,lengths[i]));
        assert(read_buffer_acquire(&b,lengths[i]));
        assert(a.data!=b.data);
        assert((a.data==a.local)==(lengths[i]<=READ_INLINE_BYTES));
        memset(a.data,0xA5,lengths[i]); memset(b.data,0x5A,lengths[i]);
        for(size_t k=0;k<lengths[i];k++) assert(a.data[k]==0xA5 && b.data[k]==0x5A);
        read_buffer_release(&a); read_buffer_release(&b);
        assert(!a.data&&!b.data);
    }
    ReadBuffer empty; assert(!read_buffer_acquire(&empty,0)); read_buffer_release(&empty);
    uint64_t offsets[]={0x1000,0x1008,0x1010,0x2000,0x2004,0x2004,0x2008,0x2008,0x1000};
    uint64_t sizes[]={8,8,16,4,0,4,4,4,8};
    uint8_t plain[56]={0},merged[56]={0};
    size_t counts[2]={0};
    for(int mode=0;mode<2;mode++) {
        size_t pos=0;
        uint8_t* out=mode?merged:plain;
        for(size_t i=0;i<9;) {
            uint64_t len=0,address=offsets[i];
            i=read_group(offsets,sizes,9,i,mode!=0,&len);
            if(!len) continue;
            ++counts[mode];
            for(uint64_t k=0;k<len;k++) out[pos++]=(uint8_t)((address+k)%251);
        }
        assert(pos==56);
    }
    assert(counts[0]==8 && counts[1]==5 && !memcmp(plain,merged,sizeof plain));
    uint64_t capOffsets[]={0,16384,32768},capSizes[]={16384,16384,1},len=0;
    assert(read_group(capOffsets,capSizes,3,0,true,&len)==2 && len==32768);
    uint64_t edge[]={UINT64_MAX-3,0},edgeSizes[]={3,1};
    assert(read_group(edge,edgeSizes,2,0,true,&len)==1 && len==3);
    PerformanceProfile p=performance_fast(); assert(!p.coalesce_reads);
    const char* on="Mode=Fast\nCoalesceReads=true";
    assert(performance_parse(on,strlen(on),&p)&&p.coalesce_reads);
    const char* bad="Mode=Fast\nCoalesceReads=true\nCoalesceReads=false";
    assert(!performance_parse(bad,strlen(bad),&p)&&!p.coalesce_reads&&p.sleep_ms==50);
    puts("Read buffers: 7 sizes and distinct ownership; MultiRead: 8 -> 5 groups, exact fixture bytes, caps and default-off passed (host only).");
}
static int parser_check_count(int argc,char** argv)
{
    for(int i=0;i<argc;i++) assert(!strcmp(argv[i],"x"));
    return argc;
}
static int parser_nested_callback(int argc,char** argv)
{
    assert(argc==3 && !strcmp(argv[0],"peek") && !strcmp(argv[1],"0x10"));
    char inner[]="x x x";
    assert(parseArgs(inner,parser_check_count)==3);
    assert(!strcmp(inner,"x x x"));
    assert(!strcmp(argv[0],"peek") && !strcmp(argv[2],"4"));
    argv[0][0]='P';
    return 99;
}
static int parser_long_callback(int argc,char** argv)
{
    assert(argc==1 && strlen(argv[0])==1500);
    for(size_t i=0;i<1500;i++) assert(argv[0][i]=='a');
    return 123;
}
static void test_parser_inline(void)
{
    char command[]="peek 0x10 4\r\n";
    assert(parseArgs(command,parser_nested_callback)==99);
    assert(!strcmp(command,"peek 0x10 4\r\n"));
    assert(parseArgs(NULL,callback)==-1);
    assert(parseArgs(command,NULL)==-1);
    const int counts[]={1,15,16,17,4096};
    for(size_t j=0;j<sizeof(counts)/sizeof(counts[0]);j++) {
        int n=counts[j];
        char* line=malloc((size_t)n*2+1); assert(line);
        for(int i=0;i<n;i++){line[i*2]='x';line[i*2+1]=' ';}
        line[n*2]=0;
        assert(parseArgs(line,parser_check_count)==n);
        for(int i=0;i<n;i++) assert(line[i*2]=='x' && line[i*2+1]==' ');
        free(line);
    }
    char longLine[1501]; memset(longLine,'a',1500);longLine[1500]=0;
    assert(parseArgs(longLine,parser_long_callback)==123);
    for(size_t i=0;i<1500;i++) assert(longLine[i]=='a');
    puts("Command parser: inline/heap thresholds, 4096 arguments, nested callback, original echo bytes and long token passed (host only).");
}
static void test_hex_block_profile(void)
{
    PerformanceProfile p=performance_legacy();
    assert(p.hex_block_bytes==2048 && performance_fast().hex_block_bytes==2048);
    const char* good[]={"Mode=Fast\nHexBlockBytes=2048","HexBlockBytes=4096\nMode=Legacy","[Performance]\nMode=Fast\nHexBlockBytes=8192"};
    for(size_t i=0;i<3;i++) {
        assert(performance_parse(good[i],strlen(good[i]),&p));
        assert(p.hex_block_bytes==(2048u<<i));
    }
    const char* bad[]={"Mode=Fast\nHexBlockBytes=0","Mode=Fast\nHexBlockBytes=16384","Mode=Fast\nHexBlockBytes=4096\nHexBlockBytes=8192","Mode=Fast\nHexBlockBytes=4096x","Mode=Fast\nHexBlockBytes=18446744073709551616"};
    for(size_t i=0;i<sizeof bad/sizeof bad[0];i++)
        assert(!performance_parse(bad[i],strlen(bad[i]),&p)&&p.hex_block_bytes==2048&&p.sleep_ms==50);
    puts("HEX block profile: 3 sizes, 5 invalid cases and Legacy/Fast defaults passed (host only).");
}
typedef struct {
    size_t calls, short_call;
    uint8_t bytes[32];
    size_t used;
} UsbSendFixture;
static size_t mock_usb_write(void* context,const void* data,size_t size)
{
    UsbSendFixture* f=context;
    f->calls++;
    size_t n=f->short_call==f->calls?size-1:size;
    assert(n<=sizeof(f->bytes)-f->used);
    memcpy(f->bytes+f->used,data,n);f->used+=n;
    return n;
}
static void test_usb_response(void)
{
    uint8_t payload[]={0x00,0x01,0xFE,0xFF};
    UsbSendFixture f={0};
    LegacyUsbSendResult v=legacy_usb_send_response(4,payload,mock_usb_write,&f);
    const uint8_t expected[]={4,0,0,0,0,1,0xFE,0xFF};
    assert(v.ok&&v.accepted==8&&f.calls==2&&f.used==8&&!memcmp(expected,f.bytes,8));
    f=(UsbSendFixture){0};v=legacy_usb_send_response(0,NULL,mock_usb_write,&f);
    assert(v.ok&&v.accepted==4&&f.calls==1&&f.used==4&&!memcmp(f.bytes,"\0\0\0\0",4));
    f=(UsbSendFixture){.short_call=1};v=legacy_usb_send_response(4,payload,mock_usb_write,&f);
    assert(!v.ok&&v.accepted==3&&f.calls==1);
    f=(UsbSendFixture){.short_call=2};v=legacy_usb_send_response(4,payload,mock_usb_write,&f);
    assert(!v.ok&&v.accepted==7&&f.calls==2);
    f=(UsbSendFixture){0};v=legacy_usb_send_response((uint64_t)UINT32_MAX+1,payload,mock_usb_write,&f);
    assert(!v.ok&&!v.accepted&&!f.calls);
    v=legacy_usb_send_response(4,NULL,mock_usb_write,&f);
    assert(!v.ok&&!v.accepted&&!f.calls);
    puts("USB response: exact LE header/payload, empty frame, short header/payload, invalid length and null data passed (host only).");
}
static void test_usb_read_policy(void)
{
    PerformanceProfile p=performance_fast();
    assert(p.usb_svc_read_bytes==22016&&!p.usb_aligned_buffers);
    const char* good[]={"Mode=Legacy\nUsbSvcReadBytes=22016","Mode=Fast\nUsbSvcReadBytes=32768","Mode=Fast\nUsbSvcReadBytes=65536\nUsbAlignedBuffers=true","Mode=Fast\nUsbSvcReadBytes=131072\nUsbAlignedBuffers=false"};
    unsigned expected[]={22016,32768,65536,131072};
    for(size_t i=0;i<4;i++) {
        assert(performance_parse(good[i],strlen(good[i]),&p));
        assert(p.usb_svc_read_bytes==expected[i]&&p.usb_aligned_buffers==(i==2));
    }
    const char* bad[]={"Mode=Fast\nUsbSvcReadBytes=0","Mode=Fast\nUsbSvcReadBytes=262144","Mode=Fast\nUsbSvcReadBytes=32768\nUsbSvcReadBytes=65536","Mode=Fast\nUsbAlignedBuffers=maybe","Mode=Fast\nUsbAlignedBuffers=true\nUsbAlignedBuffers=false"};
    for(size_t i=0;i<sizeof bad/sizeof bad[0];i++)
        assert(!performance_parse(bad[i],strlen(bad[i]),&p)&&p.usb_svc_read_bytes==22016&&!p.usb_aligned_buffers);
    const size_t sizes[]={8,1024,4095,4096,4097,32768,131072};
    for(size_t i=0;i<sizeof sizes/sizeof sizes[0];i++) {
        ReadBuffer b;
        assert(read_buffer_acquire_usb(&b,sizes[i],true));
        if(sizes[i]>=4096) assert((uintptr_t)b.data%4096==0);
        memset(b.data,0x5A,sizes[i]);
        assert(b.data[sizes[i]-1]==0x5A);
        read_buffer_release(&b);
    }
    ReadBuffer b;
    assert(!read_buffer_acquire_usb(&b,SIZE_MAX,true)&&!b.data);
    read_buffer_release(&b);
    const uint64_t total=131072;
    const unsigned calls[]={6,4,2,1};
    for(size_t i=0;i<4;i++) {
        uint64_t remaining=total;unsigned count=0;
        while(remaining) {
            uint64_t n=read_chunk_bytes(remaining,expected[i]);
            assert(n&&n<=expected[i]&&n<=remaining);
            remaining-=n;count++;
        }
        assert(count==calls[i]);
    }
    puts("USB read policy: 4 SVC caps, 5 rejected configs, 7 buffer sizes, page alignment and 128KiB chunk counts passed (host only).");
}
static void test_small_tcp_profile(void)
{
    PerformanceProfile p=performance_legacy();
    assert(!p.tcp_coalesce_small_replies&&!performance_fast().tcp_coalesce_small_replies);
    const char* good="Mode=Fast\nTcpCoalesceSmallReplies=true";
    assert(performance_parse(good,strlen(good),&p)&&p.tcp_coalesce_small_replies);
    const char* off="TcpCoalesceSmallReplies=false\nMode=Legacy";
    assert(performance_parse(off,strlen(off),&p)&&!p.tcp_coalesce_small_replies);
    const char* bad[]={"Mode=Fast\nTcpCoalesceSmallReplies=1","Mode=Fast\nTcpCoalesceSmallReplies=true\nTcpCoalesceSmallReplies=false"};
    for(size_t i=0;i<sizeof bad/sizeof bad[0];i++)
        assert(!performance_parse(bad[i],strlen(bad[i]),&p)&&!p.tcp_coalesce_small_replies&&p.sleep_ms==50);
    puts("TCP small-reply config: defaults, explicit on/off and invalid/duplicate rejection passed (host only).");
}
static void test_direct_tcp_reply(void)
{
    int a[2],b[2];
    assert(socketpair(AF_UNIX,SOCK_STREAM,0,a)==0);
    assert(socketpair(AF_UNIX,SOCK_STREAM,0,b)==0);
    int alias=dup(a[0]);assert(alias>=0);
    FILE* output=fdopen(alias,"w");assert(output);
    char buffering[128];
    assert(setvbuf(output,buffering,_IOFBF,sizeof buffering)==0);
    assert(fputs("log:",output)>=0);
    size_t accepted=0;
    assert(legacy_socket_ordered_send(output,a[0],"ABCD\n",5,&accepted)&&accepted==5);
    assert(fputs("echo\n",output)>=0&&fflush(output)==0);
    char bytes[14];
    assert(recv(a[1],bytes,sizeof bytes,MSG_WAITALL)==sizeof bytes);
    assert(!memcmp(bytes,"log:ABCD\necho\n",sizeof bytes));
    int late=legacy_reply_capture(a[0]);assert(late>=0);
    assert(legacy_output_bind(output,alias,b[0])==0);
    assert(legacy_socket_ordered_send(output,b[0],"EF\n",3,&accepted)&&accepted==3);
    assert(legacy_reply_done(late)==0);
    assert(recv(b[1],bytes,3,MSG_WAITALL)==3&&!memcmp(bytes,"EF\n",3));
    assert(recv(a[1],bytes,5,MSG_WAITALL)==5&&!memcmp(bytes,"done\n",5));
    close(a[1]);
    assert(!legacy_socket_send_all(a[0],"bad",3,&accepted)&&accepted==0);
    assert(!legacy_socket_send_all(-1,"bad",3,&accepted)&&accepted==0);
    close(a[0]);close(b[0]);close(b[1]);assert(fclose(output)==0);

    PerformanceProfile p=performance_fast();
    assert(!p.tcp_direct_small_replies&&!performance_legacy().tcp_direct_small_replies);
    const char* on="Mode=Fast\nTcpDirectSmallReplies=true";
    assert(performance_parse(on,strlen(on),&p)&&p.tcp_direct_small_replies);
    const char* off="Mode=Legacy\nTcpDirectSmallReplies=false";
    assert(performance_parse(off,strlen(off),&p)&&!p.tcp_direct_small_replies);
    const char* bad[]={"Mode=Fast\nTcpDirectSmallReplies=maybe","Mode=Fast\nTcpDirectSmallReplies=true\nTcpDirectSmallReplies=false"};
    for(size_t i=0;i<sizeof bad/sizeof bad[0];i++)
        assert(!performance_parse(bad[i],strlen(bad[i]),&p)&&!p.tcp_direct_small_replies&&p.sleep_ms==50);
    puts("Direct TCP reply: buffered log/reply/echo order, two clients, async owner, closed peer and config passed (host only).");
}
int main(void)
{
    signal(SIGPIPE,SIG_IGN);
    test_socket_lifecycle();
    test_async_reply_owner();
    test_performance_profile();
    test_performance_metrics();
    test_hex_block_profile();
    test_usb_response();
    test_usb_read_policy();
    test_small_tcp_profile();
    test_direct_tcp_reply();
    test_relative_read_ranges();
    test_pointer_read();
    test_metadata_query();
    test_read_buffer_and_groups();
    test_parser_inline();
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
