#ifndef LEGACY_USB_RESPONSE_H
#define LEGACY_USB_RESPONSE_H
#include <stdint.h>
#include <stddef.h>
#include <stdbool.h>
typedef size_t (*LegacyUsbWrite)(void* context,const void* data,size_t size);
typedef struct {
    uint64_t accepted;
    bool ok;
} LegacyUsbSendResult;

// Legacy framing: little-endian uint32 header, then exactly one payload
// call. A failed transfer is not retried: USB short packet boundaries may
// already have terminated a peer transfer. Caller resets the connection.
static inline LegacyUsbSendResult legacy_usb_send_response(uint64_t size,const void* data,LegacyUsbWrite write,void* context)
{
    LegacyUsbSendResult result={0,false};
    if(size>UINT32_MAX||(size&&!data)||!write) return result;
    uint8_t header[4]={(uint8_t)size,(uint8_t)(size>>8),(uint8_t)(size>>16),(uint8_t)(size>>24)};
    size_t n=write(context,header,sizeof header);
    result.accepted=n;
    if(n!=sizeof header) return result;
    if(size) {
        n=write(context,data,(size_t)size);
        result.accepted+=n;
        if(n!=size) return result;
    }
    result.ok=true;
    return result;
}
#endif
