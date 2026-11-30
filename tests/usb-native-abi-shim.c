#include <libusb.h>
#include <stddef.h>
#include <stdint.h>
#include <string.h>
#include <sys/time.h>

// Test-only ABI witness, built against the same Linux headers as the smoke.
// No device enumeration, open, claim or submit.
size_t usb_test_layout(unsigned index)
{
    static const size_t layout[]={
        sizeof(void*),sizeof(struct libusb_transfer),
        offsetof(struct libusb_transfer,dev_handle),
        offsetof(struct libusb_transfer,flags),
        offsetof(struct libusb_transfer,endpoint),
        offsetof(struct libusb_transfer,type),
        offsetof(struct libusb_transfer,timeout),
        offsetof(struct libusb_transfer,status),
        offsetof(struct libusb_transfer,length),
        offsetof(struct libusb_transfer,actual_length),
        offsetof(struct libusb_transfer,callback),
        offsetof(struct libusb_transfer,user_data),
        offsetof(struct libusb_transfer,buffer),
        offsetof(struct libusb_transfer,num_iso_packets)
    };
    return index<sizeof layout/sizeof layout[0]?layout[index]:SIZE_MAX;
}
struct libusb_transfer* usb_test_allocate(void)
{
    struct libusb_transfer* t=libusb_alloc_transfer(0);
    if(!t) return NULL;
    t->endpoint=0x81;
    t->type=LIBUSB_TRANSFER_TYPE_BULK;
    t->timeout=5000;
    t->status=LIBUSB_TRANSFER_TIMED_OUT;
    t->length=4096;
    t->actual_length=137;
    return t;
}
int usb_test_check(const struct libusb_transfer* t)
{
    return t && t->dev_handle==NULL && t->flags==0 &&
        t->endpoint==0x02 && t->type==LIBUSB_TRANSFER_TYPE_BULK &&
        t->timeout==2000 && t->status==LIBUSB_TRANSFER_COMPLETED &&
        t->length==1024 && t->actual_length==512 &&
        t->callback==NULL && t->user_data==NULL &&
        t->buffer==NULL && t->num_iso_packets==0;
}
void usb_test_free(struct libusb_transfer* t) { libusb_free_transfer(t); }
int usb_test_cancel(struct libusb_transfer* t) { return libusb_cancel_transfer(t); }
int usb_test_context_create(libusb_context** ctx)
{
    struct libusb_init_option option={.option=LIBUSB_OPTION_NO_DEVICE_DISCOVERY};
    return libusb_init_context(ctx,&option,1);
}
int usb_test_pump(libusb_context* ctx)
{
    struct timeval timeout={0,10000};
    return libusb_handle_events_timeout_completed(ctx,&timeout,NULL);
}
void usb_test_interrupt(libusb_context* ctx) { libusb_interrupt_event_handler(ctx); }
void usb_test_context_free(libusb_context* ctx) { libusb_exit(ctx); }

// Test bridge: actual libusb allocation and callback ABI, synthetic
// completion only. No libusb_submit_transfer and no device handle.
struct libusb_transfer* usb_test_prepare(void* buffer,int length,unsigned char endpoint,
    unsigned int timeout,libusb_transfer_cb_fn callback,void* user_data)
{
    if(!buffer || length<=0 || !callback) return NULL;
    struct libusb_transfer* t=libusb_alloc_transfer(0);
    if(!t) return NULL;
    libusb_fill_bulk_transfer(t,NULL,endpoint,buffer,length,callback,user_data,timeout);
    return t;
}
int usb_test_match(const struct libusb_transfer* t,const unsigned char* expected,int length)
{
    return t && expected && length==t->length &&
        memcmp(t->buffer,expected,(size_t)length)==0;
}
void usb_test_get_completion(const struct libusb_transfer* t,void** user_data,int* status,int* actual)
{
    *user_data=t->user_data;
    *status=(int)t->status;
    *actual=t->actual_length;
}
int usb_test_invoke(struct libusb_transfer* t,int status,int actual,const unsigned char* data,int data_length)
{
    if(!t || !t->callback || actual<0 || actual>t->length ||
        data_length<0 || data_length>actual || (data_length&&!data)) return 0;
    if(data_length) memcpy(t->buffer,data,(size_t)data_length);
    t->status=(enum libusb_transfer_status)status;
    t->actual_length=actual;
    // Callback may free the transfer. Do not dereference it afterwards.
    t->callback(t);
    return 1;
}
