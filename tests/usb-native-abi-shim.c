#include <libusb.h>
#include <stddef.h>
#include <stdint.h>
#include <string.h>
#ifndef _WIN32
#include <sys/time.h>
#endif

// Test-only ABI witness, built against the same Linux headers as the smoke.
// No device enumeration, open, claim or submit.
const char* usb_test_native_version(void) { return libusb_get_version()->describe; }
unsigned usb_test_native_version_component(unsigned index)
{
    const struct libusb_version* v=libusb_get_version();
    switch(index) {
        case 0: return v->major;
        case 1: return v->minor;
        case 2: return v->micro;
        case 3: return v->nano;
        default: return 0;
    }
}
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

// Test-only connection API. Does not alter configurations, detach a driver,
// or retry a failed claim. CI passes a no-discovery context only.
static int usb_botbase_endpoints(const struct libusb_config_descriptor* cfg)
{
    if(!cfg || cfg->bConfigurationValue!=1) return 0;
    for(unsigned i=0;i<cfg->bNumInterfaces;i++) {
        const struct libusb_interface* iface=&cfg->interface[i];
        for(int j=0;j<iface->num_altsetting;j++) {
            const struct libusb_interface_descriptor* alt=&iface->altsetting[j];
            if(alt->bInterfaceNumber!=0 || alt->bAlternateSetting!=0) continue;
            unsigned in=0,out=0;
            for(unsigned k=0;k<alt->bNumEndpoints;k++) {
                const struct libusb_endpoint_descriptor* ep=&alt->endpoint[k];
                if((ep->bmAttributes&LIBUSB_TRANSFER_TYPE_MASK)!=LIBUSB_TRANSFER_TYPE_BULK ||
                   !ep->wMaxPacketSize) continue;
                if(ep->bEndpointAddress==0x81) in++;
                if(ep->bEndpointAddress==0x01) out++;
            }
            return in==1 && out==1;
        }
    }
    return 0;
}
int usb_test_descriptor_fixture(void)
{
    struct libusb_endpoint_descriptor ep[2]={
        {.bEndpointAddress=0x81,.bmAttributes=LIBUSB_TRANSFER_TYPE_BULK,.wMaxPacketSize=512},
        {.bEndpointAddress=0x01,.bmAttributes=LIBUSB_TRANSFER_TYPE_BULK,.wMaxPacketSize=512}
    };
    struct libusb_interface_descriptor alt={.bInterfaceNumber=0,.bAlternateSetting=0,.bNumEndpoints=2,.endpoint=ep};
    struct libusb_interface iface={.altsetting=&alt,.num_altsetting=1};
    struct libusb_config_descriptor cfg={.bConfigurationValue=1,.bNumInterfaces=1,.interface=&iface};
    int count=0;
    if(usb_botbase_endpoints(&cfg)) count++;
    ep[1].bEndpointAddress=0x02;if(!usb_botbase_endpoints(&cfg)) count++;ep[1].bEndpointAddress=0x01;
    ep[0].bmAttributes=LIBUSB_TRANSFER_TYPE_INTERRUPT;if(!usb_botbase_endpoints(&cfg)) count++;ep[0].bmAttributes=LIBUSB_TRANSFER_TYPE_BULK;
    ep[0].wMaxPacketSize=0;if(!usb_botbase_endpoints(&cfg)) count++;ep[0].wMaxPacketSize=512;
    alt.bAlternateSetting=1;if(!usb_botbase_endpoints(&cfg)) count++;alt.bAlternateSetting=0;
    alt.bInterfaceNumber=1;if(!usb_botbase_endpoints(&cfg)) count++;alt.bInterfaceNumber=0;
    cfg.bConfigurationValue=2;if(!usb_botbase_endpoints(&cfg)) count++;cfg.bConfigurationValue=1;
    alt.bNumEndpoints=1;if(!usb_botbase_endpoints(&cfg)) count++;
    return count;
}
int usb_test_connect(libusb_context* ctx,unsigned port,libusb_device_handle** handle)
{
    if(!ctx || !handle || port==0 || port>255) return LIBUSB_ERROR_INVALID_PARAM;
    *handle=NULL;
    libusb_device** devices=NULL;
    ssize_t n=libusb_get_device_list(ctx,&devices);
    if(n<0) return (int)n;
    libusb_device* match=NULL;
    int result=LIBUSB_ERROR_NOT_FOUND;
    for(ssize_t i=0;i<n;i++) {
        struct libusb_device_descriptor desc;
        if(libusb_get_device_descriptor(devices[i],&desc)!=0 ||
            desc.idVendor!=0x057e || desc.idProduct!=0x3000) continue;
        uint8_t ports[8];
        int depth=libusb_get_port_numbers(devices[i],ports,sizeof ports);
        if(depth<=0 || depth>(int)sizeof ports || ports[depth-1]!=port) continue;
        if(match) { result=LIBUSB_ERROR_BUSY;goto done; }
        match=devices[i];
    }
    if(!match) goto done;
    struct libusb_config_descriptor* cfg=NULL;
    result=libusb_get_config_descriptor_by_value(match,1,&cfg);
    if(result!=LIBUSB_SUCCESS) goto done;
    int endpoints=usb_botbase_endpoints(cfg);
    libusb_free_config_descriptor(cfg);
    if(!endpoints) {result=LIBUSB_ERROR_NOT_SUPPORTED;goto done;}
    libusb_device_handle* opened=NULL;
    result=libusb_open(match,&opened);
    if(result!=LIBUSB_SUCCESS) goto done;
    int active=0;
    result=libusb_get_configuration(opened,&active);
    if(result==LIBUSB_SUCCESS && active!=1) result=LIBUSB_ERROR_NOT_SUPPORTED;
    if(result==LIBUSB_SUCCESS) result=libusb_claim_interface(opened,0);
    if(result!=LIBUSB_SUCCESS) {libusb_close(opened);goto done;}
    // Explicitly select the validated alternate setting. Failure rolls back.
    result=libusb_set_interface_alt_setting(opened,0,0);
    if(result!=LIBUSB_SUCCESS) {
        (void)libusb_release_interface(opened,0);
        libusb_close(opened);goto done;
    }
    *handle=opened;
done:
    libusb_free_device_list(devices,1);
    return result;
}
int usb_test_disconnect(libusb_device_handle* handle)
{
    if(!handle) return LIBUSB_ERROR_INVALID_PARAM;
    int result=libusb_release_interface(handle,0);
    libusb_close(handle);
    return result;
}

// Explicit hardware-only path. libusb 1.0.29 asserts dev_handle != NULL
// in submit_transfer; do not invoke it with an invalid test handle.
int usb_test_context_discover(libusb_context** ctx)
{
    return libusb_init_context(ctx,NULL,0);
}
int usb_test_submit(struct libusb_transfer* t,libusb_device_handle* handle)
{
    if(!t || !handle || t->dev_handle) return LIBUSB_ERROR_INVALID_PARAM;
    t->dev_handle=handle;
    return libusb_submit_transfer(t);
}
