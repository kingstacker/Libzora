// Real-device, read-only regression for the bundled libmtp failure paths.
#include <stdio.h>
#include <stdlib.h>
#include <libmtp.h>

int main(void)
{
    LIBMTP_raw_device_t *raw = NULL;
    int count = 0, found = -1;
    LIBMTP_Init();
    LIBMTP_Detect_Raw_Devices(&raw, &count);
    for (int i = 0; i < count; i++) {
        if (raw[i].device_entry.vendor_id != 0x1949) continue;
        if (found >= 0) {
            fprintf(stderr, "Connect exactly one Kindle for this test.\n");
            free(raw);
            return 2;
        }
        found = i;
    }
    if (found < 0) {
        fprintf(stderr, "No Kindle attached; this is an opt-in hardware test.\n");
        free(raw);
        return 2;
    }
    int successful = 0;
    for (int i = 0; i < 3; i++) {
        LIBMTP_mtpdevice_t *device = LIBMTP_Open_Raw_Device_Uncached(&raw[found]);
        fprintf(stderr, "open attempt %d: %s\n", i + 1, device ? "success" : "failed");
        if (i == 0 && device != NULL) {
            fprintf(stderr, "Fault injection did not run.\n");
            LIBMTP_Release_Device(device);
            free(raw);
            return 1;
        }
        if (device != NULL) {
            successful++;
            if (LIBMTP_Get_Storage(device, 0) != 0 || device->storage == NULL) {
                fprintf(stderr, "Storage could not be read after recovery.\n");
                LIBMTP_Release_Device(device);
                free(raw);
                return 1;
            }
            LIBMTP_Release_Device(device);
        }
    }
    free(raw);
    return successful == 2 ? 0 : 1;
}
