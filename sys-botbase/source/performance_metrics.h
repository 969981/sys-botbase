#ifndef PERFORMANCE_METRICS_H
#define PERFORMANCE_METRICS_H
#include <stdint.h>
#include <stdbool.h>
#include <stddef.h>
#include <string.h>

typedef enum {
    PERF_COMMAND, PERF_RX, PERF_LOCK, PERF_ATTACH, PERF_DETACH,
    PERF_METADATA, PERF_READ, PERF_HEX, PERF_FLUSH, PERF_USB_TX,
    PERF_SLEEP, PERF_HEX_ENCODE, PERF_HEX_WRITE, PERF_STAGE_COUNT
} PerfStage;
typedef struct {
    uint64_t count, ticks, max_ticks, bytes, errors;
} PerfCounter;
static inline uint64_t perf_saturating_add(uint64_t a,uint64_t b)
{
    return b>UINT64_MAX-a?UINT64_MAX:a+b;
}
static inline void perf_record(PerfCounter* counter,uint64_t elapsed,uint64_t bytes,bool error)
{
    counter->count=perf_saturating_add(counter->count,1);
    counter->ticks=perf_saturating_add(counter->ticks,elapsed);
    if(elapsed>counter->max_ticks) counter->max_ticks=elapsed;
    counter->bytes=perf_saturating_add(counter->bytes,bytes);
    if(error) counter->errors=perf_saturating_add(counter->errors,1);
}
static inline const char* perf_stage_name(PerfStage stage)
{
    static const char* const names[]={"command","rx","lock","attach","detach","metadata","read","hex","flush","usbtx","sleep","hexencode","hexwrite"};
    return (unsigned)stage<PERF_STAGE_COUNT?names[stage]:NULL;
}
static inline int perf_stage_find(const char* name)
{
    for(int i=0;i<PERF_STAGE_COUNT;i++) if(strcmp(name,perf_stage_name((PerfStage)i))==0) return i;
    return -1;
}

#ifdef __SWITCH__
#include <switch.h>
// Only main dispatcher accesses enabled/counters. Nested memory operations
// run under freezeMutex and record only during a main-thread command.
// Freeze worker holds the same mutex, with perf_command_active false.
extern bool perf_enabled;
extern bool perf_command_active;
extern PerfCounter perf_counters[PERF_STAGE_COUNT];

static inline uint64_t perf_start(bool enabled) { return enabled?armGetSystemTick():0; }
static inline void perf_end(bool enabled,PerfStage stage,uint64_t start,uint64_t bytes,bool error)
{
    if(enabled) perf_record(&perf_counters[stage],armGetSystemTick()-start,bytes,error);
}
#endif
#endif
