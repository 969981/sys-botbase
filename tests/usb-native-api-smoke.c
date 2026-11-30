#include <assert.h>
#include <stddef.h>
#include <stdio.h>
#include <stdint.h>
#include <libusb.h>
#include <sys/time.h>

// Linux native library smoke only. Never open, claim or submit to a device.
// A freshly allocated transfer is not in flight, so cancel must not invoke
// a callback and must report NOT_FOUND. It is safe to free in this case.
int main(void)
{
    const struct libusb_version* v=libusb_get_version();
    printf("Native libusb version: %u.%u.%u.%u; API=0x%08x\n",
        (unsigned)v->major,(unsigned)v->minor,(unsigned)v->micro,(unsigned)v->nano,(unsigned)LIBUSB_API_VERSION);
    printf("Native ABI: pointer=%zu transfer=%zu dev_handle=%zu endpoint=%zu status=%zu actual_length=%zu callback=%zu user_data=%zu buffer=%zu\n",
        sizeof(void*),sizeof(struct libusb_transfer),
        offsetof(struct libusb_transfer,dev_handle),offsetof(struct libusb_transfer,endpoint),
        offsetof(struct libusb_transfer,status),offsetof(struct libusb_transfer,actual_length),
        offsetof(struct libusb_transfer,callback),offsetof(struct libusb_transfer,user_data),
        offsetof(struct libusb_transfer,buffer));
    // This option is Linux-specific and avoids reliance on USB enumeration
    // or permissions in the CI runner. Set before initializing the context.
    assert(libusb_set_option(NULL,LIBUSB_OPTION_NO_DEVICE_DISCOVERY)==LIBUSB_SUCCESS);
    libusb_context* ctx=NULL;
    assert(libusb_init(&ctx)==LIBUSB_SUCCESS && ctx!=NULL);
    for(int i=0;i<1024;i++) {
        struct libusb_transfer* t=libusb_alloc_transfer(0);
        assert(t!=NULL);
        assert(libusb_cancel_transfer(t)==LIBUSB_ERROR_NOT_FOUND);
        assert(libusb_cancel_transfer(t)==LIBUSB_ERROR_NOT_FOUND);
        libusb_free_transfer(t);
    }
    // Bounded native event pump, no actual submitted transfers.
    for(int i=0;i<16;i++) {
        struct timeval timeout={0,1000};
        int result=libusb_handle_events_timeout_completed(ctx,&timeout,NULL);
        assert(result==LIBUSB_SUCCESS || result==LIBUSB_ERROR_INTERRUPTED);
    }
    libusb_exit(ctx);
    puts("Native libusb smoke: 1024 allocations/frees, 2048 non-flight cancellations, 16 bounded event calls passed; no device opened or transfer submitted.");
    return 0;
}
