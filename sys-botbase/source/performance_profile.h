#ifndef PERFORMANCE_PROFILE_H
#define PERFORMANCE_PROFILE_H
#include <stdbool.h>
#include <stddef.h>
#include <stdint.h>
#include <string.h>
#include <ctype.h>
#include <sys/socket.h>
#include <netinet/in.h>
#include <netinet/tcp.h>

#define PERFORMANCE_CONFIG_MAX 1024
#define PERF_HEX_BLOCK_DEFAULT 2048
#define PERF_HEX_BLOCK_MAX 8192
#define PERF_USB_SVC_DEFAULT 22016

typedef struct {
    unsigned sleep_ms;
    bool tcp_no_delay;
    bool metrics;
    bool coalesce_reads;
    unsigned hex_block_bytes;
    unsigned usb_svc_read_bytes;
    bool usb_aligned_buffers;
    bool tcp_coalesce_small_replies;
    bool tcp_direct_small_replies;
} PerformanceProfile;

static inline PerformanceProfile performance_legacy(void)
{
    return (PerformanceProfile){50, false, false, false, PERF_HEX_BLOCK_DEFAULT, PERF_USB_SVC_DEFAULT, false, false, false};
}
static inline PerformanceProfile performance_fast(void)
{
    return (PerformanceProfile){0, true, false, false, PERF_HEX_BLOCK_DEFAULT, PERF_USB_SVC_DEFAULT, false, false, false};
}
static inline char* profile_trim(char* s)
{
    while (isspace((unsigned char)*s)) ++s;
    char* end=s+strlen(s);
    while (end>s && isspace((unsigned char)end[-1])) *--end=0;
    return s;
}
static inline bool profile_equal(const char* a, const char* b)
{
    while (*a && *b) {
        if (tolower((unsigned char)*a++) != tolower((unsigned char)*b++)) return false;
    }
    return *a==*b;
}
// Strict bounded INI subset. Unknown/duplicate/malformed keys reject the whole file.
// Mode is required; optional overrides are applied independent of key order.
static inline bool performance_parse(const char* bytes, size_t length, PerformanceProfile* out)
{
    *out=performance_legacy();
    if (!bytes || length==0 || length>PERFORMANCE_CONFIG_MAX || memchr(bytes,0,length)) return false;
    char buf[PERFORMANCE_CONFIG_MAX+1];
    memcpy(buf,bytes,length); buf[length]=0;
    bool section=false, mode=false, sleep=false, delay=false, fast=false, no_delay=false, metrics_seen=false, metrics=false, coalesce_seen=false, coalesce=false, hex_seen=false, usb_svc_seen=false, usb_align_seen=false, usb_align=false, tcp_small_seen=false, tcp_small=false, direct_seen=false, direct=false;
    unsigned ms=0, hex_block=PERF_HEX_BLOCK_DEFAULT, usb_svc=PERF_USB_SVC_DEFAULT;
    char* save=NULL;
    for(char* raw=strtok_r(buf,"\n",&save);raw;raw=strtok_r(NULL,"\n",&save)) {
        char* line=profile_trim(raw);
        if (!*line || *line=='#' || *line==';') continue;
        if (profile_equal(line,"[Performance]")) {
            if (section || mode || sleep || delay || metrics_seen || coalesce_seen || hex_seen || usb_svc_seen || usb_align_seen || tcp_small_seen || direct_seen) return false;
            section=true; continue;
        }
        char* eq=strchr(line,'=');
        if (!eq || strchr(eq+1,'=')) return false;
        *eq=0;
        char* key=profile_trim(line), *value=profile_trim(eq+1);
        if (profile_equal(key,"Mode")) {
            if (mode) return false;
            if (profile_equal(value,"Fast")) fast=true;
            else if (!profile_equal(value,"Legacy")) return false;
            mode=true;
        } else if (profile_equal(key,"MainLoopSleepTime")) {
            if (sleep || !*value) return false;
            for(const char* d=value;*d;++d) {
                if (*d<'0' || *d>'9') return false;
                ms=ms*10+(unsigned)(*d-'0');
                if (ms>1000) return false;
            }
            sleep=true;
        } else if (profile_equal(key,"TcpNoDelay")) {
            if (delay) return false;
            if (profile_equal(value,"true")) no_delay=true;
            else if (!profile_equal(value,"false")) return false;
            delay=true;
        } else if (profile_equal(key,"Metrics")) {
            if (metrics_seen) return false;
            if (profile_equal(value,"true")) metrics=true;
            else if (!profile_equal(value,"false")) return false;
            metrics_seen=true;
        } else if (profile_equal(key,"CoalesceReads")) {
            if (coalesce_seen) return false;
            if (profile_equal(value,"true")) coalesce=true;
            else if (profile_equal(value,"false")) coalesce=false;
            else return false;
            coalesce_seen=true;
        } else if (profile_equal(key,"HexBlockBytes")) {
            if (hex_seen) return false;
            if (!strcmp(value,"2048")) hex_block=2048;
            else if (!strcmp(value,"4096")) hex_block=4096;
            else if (!strcmp(value,"8192")) hex_block=8192;
            else return false;
            hex_seen=true;
        } else if (profile_equal(key,"UsbSvcReadBytes")) {
            if (usb_svc_seen) return false;
            if (!strcmp(value,"22016")) usb_svc=PERF_USB_SVC_DEFAULT;
            else if (!strcmp(value,"32768")) usb_svc=32768;
            else if (!strcmp(value,"65536")) usb_svc=65536;
            else if (!strcmp(value,"131072")) usb_svc=131072;
            else return false;
            usb_svc_seen=true;
        } else if (profile_equal(key,"UsbAlignedBuffers")) {
            if (usb_align_seen) return false;
            if (profile_equal(value,"true")) usb_align=true;
            else if (profile_equal(value,"false")) usb_align=false;
            else return false;
            usb_align_seen=true;
        } else if (profile_equal(key,"TcpCoalesceSmallReplies")) {
            if (tcp_small_seen) return false;
            if (profile_equal(value,"true")) tcp_small=true;
            else if (!profile_equal(value,"false")) return false;
            tcp_small_seen=true;
        } else if (profile_equal(key,"TcpDirectSmallReplies")) {
            if (direct_seen) return false;
            if (profile_equal(value,"true")) direct=true;
            else if (profile_equal(value,"false")) direct=false;
            else return false;
            direct_seen=true;
        } else return false;
    }
    if (!mode) return false;
    PerformanceProfile result=fast?performance_fast():performance_legacy();
    if (sleep) result.sleep_ms=ms;
    if (delay) result.tcp_no_delay=no_delay;
    result.metrics=metrics;
    result.coalesce_reads=coalesce;
    result.hex_block_bytes=hex_block;
    result.usb_svc_read_bytes=usb_svc;
    result.usb_aligned_buffers=usb_align;
    result.tcp_coalesce_small_replies=tcp_small;
    result.tcp_direct_small_replies=direct;
    *out=result;
    return true;
}
static inline int performance_apply_tcp(int fd, bool enabled)
{
    // Do not touch socket defaults in Legacy mode. Failure in Fast is nonfatal.
    if (!enabled) return 0;
    int yes=1;
    return setsockopt(fd,IPPROTO_TCP,TCP_NODELAY,&yes,sizeof(yes));
}
#endif
