#ifndef LEGACY_HEX_DECODE_H
#define LEGACY_HEX_DECODE_H
#include <stdint.h>
#include <stddef.h>
#include <stdlib.h>
#include <string.h>
#include <stdbool.h>
#include "legacy_hex_neon.h"

static inline int legacy_digit(unsigned char c,bool hex)
{
    if(c>='0'&&c<='9') return c-'0';
    if(hex) {
        unsigned char lower=(unsigned char)(c|32u);
        if(lower>='a'&&lower<='f') return lower-'a'+10;
    }
    return -1;
}

// Preserve legacy permissive conversion for unusual pairs, including
// signs, whitespace, partial numbers and invalid characters.
static inline uint8_t legacy_decode_pair(unsigned char a,unsigned char b,bool hex)
{
    int hi=legacy_digit(a,hex),lo=legacy_digit(b,hex);
    if(hi>=0&&lo>=0) return (uint8_t)(hi*(hex?16:10)+lo);
    char pair[3]={(char)a,(char)b,0};
    return (uint8_t)strtoul(pair,NULL,hex?16:10);
}

static inline void legacy_decode_bytes_scalar(const char* text,size_t length,bool hex,uint8_t* out)
{
    size_t pos=0,i=0;
    if(length&1u) out[pos++]=legacy_decode_pair('0',(unsigned char)text[i++],hex);
    while(i<length) {
        out[pos++]=legacy_decode_pair((unsigned char)text[i],(unsigned char)text[i+1],hex);
        i+=2;
    }
}

static inline void legacy_decode_bytes(const char* text,size_t length,bool hex,uint8_t* out)
{
#if LEGACY_HEX_HAS_NEON
    if(hex) {
        if(length&1u) {
            *out++=legacy_decode_pair('0',(unsigned char)*text++,true);
            --length;
        }
        while(length>=32) {
            if(!legacy_neon_decode16(text,out))
                legacy_decode_bytes_scalar(text,32,true,out);
            text+=32;out+=16;length-=32;
        }
    }
#endif
    legacy_decode_bytes_scalar(text,length,hex,out);
}

// Historical syntax recognizes a lowercase x at index 1 when length >2,
// even if index 0 is not '0'. Do not silently reinterpret uppercase X.
static inline uint8_t* legacy_decode_argument(const char* arg,size_t* size)
{
    if(!size) return NULL;
    *size=0;
    if(!arg) return NULL;
    size_t length=strlen(arg);
    bool hex=length>2&&arg[1]=='x';
    if(hex) { arg+=2; length-=2; }
    size_t count=length/2+(length&1u);
    uint8_t* buffer=malloc(count?count:1);
    if(!buffer) return NULL;
    legacy_decode_bytes(arg,length,hex,buffer);
    *size=count;
    return buffer;
}
#endif
