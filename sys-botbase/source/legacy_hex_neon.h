#ifndef LEGACY_HEX_NEON_H
#define LEGACY_HEX_NEON_H
#include <stdint.h>
#include <stdbool.h>
#if defined(__aarch64__) && defined(__ARM_NEON) && !defined(LEGACY_HEX_FORCE_SCALAR)
#define LEGACY_HEX_HAS_NEON 1
#include <arm_neon.h>

static inline void legacy_neon_encode16(const uint8_t* input,char* output)
{
    static const uint8_t alphabet[16]={'0','1','2','3','4','5','6','7','8','9','A','B','C','D','E','F'};
    const uint8x16_t table=vld1q_u8(alphabet);
    const uint8x16_t v=vld1q_u8(input);
    uint8x16x2_t chars;
    chars.val[0]=vqtbl1q_u8(table,vshrq_n_u8(v,4));
    chars.val[1]=vqtbl1q_u8(table,vandq_u8(v,vdupq_n_u8(15)));
    vst2q_u8((uint8_t*)output,chars);
}

// Return a validity mask and numeric nibble for each lane. Invalid lanes
// are never committed; caller falls back to legacy permissive scalar parse.
static inline uint8x16_t legacy_neon_nibbles(uint8x16_t c,uint8x16_t* valid)
{
    uint8x16_t lower=vorrq_u8(c,vdupq_n_u8(32));
    uint8x16_t digit=vsubq_u8(c,vdupq_n_u8('0'));
    uint8x16_t alpha=vsubq_u8(lower,vdupq_n_u8('a'));
    uint8x16_t isdigit=vcleq_u8(digit,vdupq_n_u8(9));
    uint8x16_t isalpha=vcleq_u8(alpha,vdupq_n_u8(5));
    *valid=vorrq_u8(isdigit,isalpha);
    return vbslq_u8(isdigit,digit,vaddq_u8(alpha,vdupq_n_u8(10)));
}
static inline bool legacy_neon_decode16(const char* input,uint8_t* output)
{
    const uint8x16x2_t c=vld2q_u8((const uint8_t*)input);
    uint8x16_t hi_valid,lo_valid;
    uint8x16_t hi=legacy_neon_nibbles(c.val[0],&hi_valid);
    uint8x16_t lo=legacy_neon_nibbles(c.val[1],&lo_valid);
    if(vminvq_u8(vandq_u8(hi_valid,lo_valid))!=255) return false;
    vst1q_u8(output,vorrq_u8(vshlq_n_u8(hi,4),lo));
    return true;
}
#else
#define LEGACY_HEX_HAS_NEON 0
#endif
#endif
