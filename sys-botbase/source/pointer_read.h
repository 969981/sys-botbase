#ifndef POINTER_READ_H
#define POINTER_READ_H
#include <stdint.h>
#include <stddef.h>
#include <stdbool.h>

typedef struct {
    const int64_t* jumps;
    size_t count;
    int64_t final_jump;
    uint64_t size;
} PointerReadChain;

typedef bool (*PointerReadWord)(void* context,uint64_t address,uint64_t* value);

static inline bool pointer_add_signed(uint64_t base,int64_t delta,uint64_t* result)
{
    if(delta>=0) {
        if((uint64_t)delta>UINT64_MAX-base) return false;
        *result=base+(uint64_t)delta;
    } else {
        uint64_t magnitude=(uint64_t)(-(delta+1))+1;
        if(magnitude>base) return false;
        *result=base-magnitude;
    }
    return true;
}
static inline bool pointer_walk(uint64_t base,const int64_t* jumps,size_t count,PointerReadWord read_word,void* context,uint64_t* result)
{
    if(!base||!jumps||!count||!read_word||!result) return false;
    uint64_t value=base,address=0;
    for(size_t i=0;i<count;i++) {
        if(!pointer_add_signed(value,jumps[i],&address) || sizeof(uint64_t)>UINT64_MAX-address ||
           !read_word(context,address,&value)||!value) return false;
    }
    *result=value;
    return true;
}
static inline bool pointer_resolve_read(uint64_t base,const PointerReadChain* chain,PointerReadWord read_word,void* context,uint64_t* result)
{
    if(!chain||!result||!chain->size||chain->size>SIZE_MAX) return false;
    uint64_t value,address;
    if(!pointer_walk(base,chain->jumps,chain->count,read_word,context,&value) ||
       !pointer_add_signed(value,chain->final_jump,&address)||chain->size>UINT64_MAX-address) return false;
    *result=address;
    return true;
}
#endif
