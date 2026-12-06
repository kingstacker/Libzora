// Opt-in macOS USB regression fixture. No device files are written.
// Fail the first GetDeviceInfo command before it reaches USB, after libmtp
// has already claimed the interface and opened its PTP session.
#include <stdio.h>
#include <libusb.h>

static int injected;
static int fail_first_device_info(libusb_device_handle *handle, unsigned char endpoint,
    unsigned char *data, int length, int *actual, unsigned int timeout)
{
    if (!injected && !(endpoint & LIBUSB_ENDPOINT_IN) && length >= 12 &&
        data[4] == 1 && data[5] == 0 && data[6] == 1 && data[7] == 0x10) {
        injected = 1;
        *actual = 0;
        fprintf(stderr, "TEST: injecting one GetDeviceInfo write timeout\n");
        return LIBUSB_ERROR_TIMEOUT;
    }
    return libusb_bulk_transfer(handle, endpoint, data, length, actual, timeout);
}

__attribute__((used)) static struct {
    const void *replacement;
    const void *original;
} interpose __attribute__((section("__DATA,__interpose"))) = {
    (const void *)fail_first_device_info, (const void *)libusb_bulk_transfer
};
