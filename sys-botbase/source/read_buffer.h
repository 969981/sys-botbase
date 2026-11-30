#ifndef READ_BUFFER_H
#define READ_BUFFER_H
#include <stdint.h>
#include <stddef.h>
#include <stdlib.h>
#include <stdbool.h>

#define READ_INLINE_BYTES 1024
#define READ_MERGE_MAX_BYTES 32768
#define USB_BUFFER_ALIGNMENT 4096

// Local ownership only. Never copy this struct after acquisition.
// Each caller keeps its buffer until synchronous output has completed.
typedef struct {
    uint8_t* data;
    _Alignas(16) uint8_t local[READ_INLINE_BYTES];
} ReadBuffer;

static inline bool read_buffer_acquire(ReadBuffer* b,size_t size)
{
    b->data=NULL;
    if(!size) return false;
    b->data=size<=sizeof(b->local)?b->local:malloc(size);
    return b->data!=NULL;
}
// Opt-in only for >= one page. Allocate whole pages because usbds uses
// page-aligned transfer buffers. Keep ordinary ownership/free semantics.
static inline bool read_buffer_acquire_usb(ReadBuffer* b,size_t size,bool aligned)
{
    if(!aligned || size<USB_BUFFER_ALIGNMENT) return read_buffer_acquire(b,size);
    b->data=NULL;
    if(size>SIZE_MAX-(USB_BUFFER_ALIGNMENT-1)) return false;
    size_t rounded=(size+USB_BUFFER_ALIGNMENT-1)&~((size_t)USB_BUFFER_ALIGNMENT-1);
    b->data=aligned_alloc(USB_BUFFER_ALIGNMENT,rounded);
    return b->data!=NULL;
}
static inline uint64_t read_chunk_bytes(uint64_t remaining,uint64_t limit)
{
    return remaining<limit?remaining:limit;
}

static inline void read_buffer_release(ReadBuffer* b)
{
    if(b->data!=b->local) free(b->data);
    b->data=NULL;
}

// Inputs have already been range/total validated by the caller.
// Only merge adjacent, nonempty entries in original order. Never read gaps,
// overlaps or beyond the explicit cap; zero-length entries are barriers.
static inline size_t read_group(const uint64_t* offsets,const uint64_t* sizes,size_t count,size_t first,bool merge,uint64_t* length)
{
    *length=0;
    if(first>=count) return first;
    uint64_t start=offsets[first],len=sizes[first];
    size_t next=first+1;
    if(merge && len && len<=READ_MERGE_MAX_BYTES) {
        while(next<count && sizes[next] && sizes[next]<=READ_MERGE_MAX_BYTES-len &&
              len<=UINT64_MAX-start && offsets[next]==start+len) {
            len+=sizes[next++];
        }
    }
    *length=len;
    return next;
}
#endif
