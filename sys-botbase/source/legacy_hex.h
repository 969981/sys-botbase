#ifndef LEGACY_HEX_H
#define LEGACY_HEX_H
#include <stddef.h>
#include <stdint.h>
#include <stdio.h>
#include <stdbool.h>
#include "legacy_hex_neon.h"

#define LEGACY_HEX_BLOCK_BYTES 2048
#define LEGACY_HEX_SMALL_REPLY_BYTES 1024

// Uppercase legacy HEX, no terminator. Caller owns response framing.
static inline void legacy_hex_encode_scalar(const uint8_t* input, size_t count, char* output)
{
    static const char alphabet[] = "0123456789ABCDEF";
    for (size_t i = 0; i < count; ++i) {
        output[2 * i] = alphabet[input[i] >> 4];
        output[2 * i + 1] = alphabet[input[i] & 15];
    }
}

static inline void legacy_hex_encode(const uint8_t* input,size_t count,char* output)
{
#if LEGACY_HEX_HAS_NEON
    while(count>=16) {
        legacy_neon_encode16(input,output);
        input+=16;output+=32;count-=16;
    }
#endif
    legacy_hex_encode_scalar(input,count,output);
}

typedef void (*LegacyHexObserver)(void* context,bool encoding,bool begin,size_t bytes,bool ok);

// The caller supplies a bounded scratch buffer of 2*block_bytes bytes.
// Observer is optional; encoding counts input bytes, writing counts
// successfully accepted ASCII bytes (not necessarily transmitted on wire).
static inline bool legacy_hex_write_buffered(FILE* stream,const uint8_t* input,size_t count,char* encoded,size_t block_bytes,LegacyHexObserver observer,void* context)
{
    if(!block_bytes||block_bytes>SIZE_MAX/2) return false;
    while(count) {
        size_t n=count<block_bytes?count:block_bytes;
        if(observer) observer(context,true,true,n,true);
        legacy_hex_encode(input,n,encoded);
        if(observer) observer(context,true,false,n,true);
        if(observer) observer(context,false,true,n*2,true);
        size_t written=0;
        bool ok=true;
        while(written<n*2) {
            size_t k=fwrite(encoded+written,1,n*2-written,stream);
            written+=k;
            if(!k||ferror(stream)) { ok=false; break; }
        }
        if(observer) observer(context,false,false,written,ok);
        if(!ok) return false;
        input+=n;
        count-=n;
    }
    return true;
}

// Experimental: one complete small ASCII reply, including the LF, passed
// to stdio together. A partial fwrite may still need another call, and
// stdio/TCP may split it; this is not a packet-boundary guarantee.
// Keep hexwrite byte counts excluding LF, as in the existing metrics.
static inline bool legacy_hex_write_small_reply(FILE* stream,const uint8_t* input,size_t count,LegacyHexObserver observer,void* context)
{
    if(count>LEGACY_HEX_SMALL_REPLY_BYTES || (count&&!input)) return false;
    char encoded[LEGACY_HEX_SMALL_REPLY_BYTES*2+1];
    if(observer) observer(context,true,true,count,true);
    legacy_hex_encode(input,count,encoded);
    if(observer) observer(context,true,false,count,true);
    size_t ascii=count*2;
    encoded[ascii]='\n';
    if(observer) observer(context,false,true,ascii,true);
    size_t written=0;
    bool ok=true;
    while(written<ascii+1) {
        size_t n=fwrite(encoded+written,1,ascii+1-written,stream);
        written+=n;
        if(!n||ferror(stream)) { ok=false; break; }
    }
    if(observer) observer(context,false,false,written<ascii?written:ascii,ok);
    return ok;
}

// Bounded stack use; original production block size remains 2048 bytes.
static inline bool legacy_hex_write(FILE* stream,const uint8_t* input,size_t count)
{
    char encoded[LEGACY_HEX_BLOCK_BYTES*2];
    return legacy_hex_write_buffered(stream,input,count,encoded,LEGACY_HEX_BLOCK_BYTES,NULL,NULL);
}
#endif
