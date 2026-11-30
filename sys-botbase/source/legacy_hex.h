#ifndef LEGACY_HEX_H
#define LEGACY_HEX_H
#include <stddef.h>
#include <stdint.h>
#include <stdio.h>
#include <stdbool.h>
#include "legacy_hex_neon.h"

#define LEGACY_HEX_BLOCK_BYTES 2048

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

// Bounded stack use; never allocate a full ASCII response.
// A short fwrite is retried while progress is possible.
static inline bool legacy_hex_write(FILE* stream, const uint8_t* input, size_t count)
{
    char encoded[LEGACY_HEX_BLOCK_BYTES * 2];
    while (count) {
        size_t n = count < LEGACY_HEX_BLOCK_BYTES ? count : LEGACY_HEX_BLOCK_BYTES;
        legacy_hex_encode(input, n, encoded);
        size_t written = 0;
        while (written < n * 2) {
            size_t k = fwrite(encoded + written, 1, n * 2 - written, stream);
            if (!k || ferror(stream)) return false;
            written += k;
        }
        input += n;
        count -= n;
    }
    return true;
}
#endif
