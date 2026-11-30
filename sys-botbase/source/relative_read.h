#ifndef RELATIVE_READ_H
#define RELATIVE_READ_H
#include <stdint.h>
#include <stddef.h>
#include <stdbool.h>

// Check all ranges before modifying offsets, including the end of each range.
// The original read core checks the same end/size bound for absolute requests.
static inline bool relative_read_resolve(uint64_t base,uint64_t* offsets,const uint64_t* sizes,size_t count)
{
    if(!base || !offsets || !sizes || !count) return false;
    for(size_t i=0;i<count;i++) {
        if(offsets[i]>UINT64_MAX-base) return false;
        uint64_t address=base+offsets[i];
        if(sizes[i]>UINT64_MAX-address || sizes[i]>SIZE_MAX) return false;
    }
    for(size_t i=0;i<count;i++) offsets[i]+=base;
    return true;
}
#endif
