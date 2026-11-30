#ifndef LEGACY_FRAME_H
#define LEGACY_FRAME_H
#include <stddef.h>
#include <stdint.h>

typedef enum { LEGACY_MORE, LEGACY_LINE, LEGACY_INVALID } LegacyLineResult;

// Caller resets used after consuming a complete line; CR is intentionally retained.
static inline LegacyLineResult legacy_line_feed(char* line, size_t capacity, size_t* used, char ch)
{
    if (capacity == 0 || *used >= capacity || ch == '\0') return LEGACY_INVALID;
    if (ch == '\n') {
        line[*used] = 0;
        return LEGACY_LINE;
    }
    if (*used >= capacity - 1) return LEGACY_INVALID;
    line[(*used)++] = ch;
    return LEGACY_MORE;
}

static inline int legacy_usb_header_valid(uint32_t declared, size_t received, uint32_t maximum)
{
    return received == sizeof(uint32_t) && declared >= 3 && declared <= maximum;
}

static inline int legacy_usb_payload_valid(uint32_t declared, size_t received)
{
    return declared >= 3 && (received == declared || received == declared - 2);
}
#endif
