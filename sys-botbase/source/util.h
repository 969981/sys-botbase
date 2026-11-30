#include <switch.h>
#define MAX_LINE_LENGTH (344 * 32 * 2)
// USB uses a separate length-prefixed frame; keep its allocation bounded.
#define MAX_USB_COMMAND_LENGTH (1024 * 1024)

extern u64 mainLoopSleepTime;
extern bool debugResultCodes;

int setupServerSocket();
u64 parseStringToInt(char* arg);
s64 parseStringToSignedLong(char* arg);
u8* parseStringToByteBuffer(char* arg, u64* size);
HidNpadButton parseStringToButton(char* arg);
Result capsscCaptureForDebug(void* buffer, size_t buffer_size, u64* size); //big thanks to Behemoth from the Reswitched Discord!
void flashLed(void);
