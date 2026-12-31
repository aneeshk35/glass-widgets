#include "csystem.h"
#include <IOKit/IOKitLib.h>
#include <string.h>

// Layout mirrors the AppleSMC kernel extension's user-client structure (80 bytes).
typedef struct { char major, minor, build, reserved; uint16_t release; } smc_vers_t;
typedef struct { uint16_t version, length; uint32_t cpu, gpu, mem; } smc_plimit_t;
typedef struct { uint32_t size; uint32_t type; char attributes; } smc_keyinfo_t;
typedef struct {
    uint32_t key;
    smc_vers_t vers;
    smc_plimit_t plimit;
    smc_keyinfo_t info;
    char result, status, data8;
    uint32_t data32;
    unsigned char bytes[32];
} smc_param_t;

enum { SMC_INDEX = 2, CMD_READ_BYTES = 5, CMD_READ_INDEX = 8, CMD_READ_KEYINFO = 9 };

static io_connect_t conn = 0;

static uint32_t key_to_u32(const char *k) {
    return ((uint32_t)(unsigned char)k[0] << 24) | ((uint32_t)(unsigned char)k[1] << 16) |
           ((uint32_t)(unsigned char)k[2] << 8) | (uint32_t)(unsigned char)k[3];
}

static void u32_to_key(uint32_t v, char *out) {
    out[0] = (char)(v >> 24); out[1] = (char)(v >> 16); out[2] = (char)(v >> 8); out[3] = (char)v; out[4] = 0;
}

int smc_open(void) {
    if (conn) return 0;
    io_service_t svc = IOServiceGetMatchingService(kIOMainPortDefault, IOServiceMatching("AppleSMC"));
    if (!svc) return -1;
    kern_return_t r = IOServiceOpen(svc, mach_task_self(), 0, &conn);
    IOObjectRelease(svc);
    if (r != KERN_SUCCESS) { conn = 0; return -1; }
    return 0;
}

static int smc_call(smc_param_t *in, smc_param_t *out) {
    size_t size = sizeof(smc_param_t);
    kern_return_t r = IOConnectCallStructMethod(conn, SMC_INDEX, in, sizeof(smc_param_t), out, &size);
    return (r == KERN_SUCCESS && out->result == 0) ? 0 : -1;
}

static int read_key(uint32_t key, smc_keyinfo_t *info, unsigned char *bytes) {
    smc_param_t in, out;
    memset(&in, 0, sizeof in); memset(&out, 0, sizeof out);
    in.key = key;
    in.data8 = CMD_READ_KEYINFO;
    if (smc_call(&in, &out)) return -1;
    *info = out.info;

    memset(&in, 0, sizeof in); memset(&out, 0, sizeof out);
    in.key = key;
    in.info.size = info->size;
    in.data8 = CMD_READ_BYTES;
    if (smc_call(&in, &out)) return -1;
    memcpy(bytes, out.bytes, 32);
    return 0;
}

double smc_read_number(const char *key) {
    if (!key || strlen(key) != 4 || smc_open()) return -1;
    smc_keyinfo_t info;
    unsigned char b[32];
    if (read_key(key_to_u32(key), &info, b)) return -1;
    char t[5];
    u32_to_key(info.type, t);

    if (!strcmp(t, "flt ") && info.size == 4) { float f; memcpy(&f, b, 4); return f; }  // Apple Silicon, little-endian
    if (!strcmp(t, "fpe2") && info.size == 2) return ((b[0] << 8) | b[1]) / 4.0;         // Intel fan speeds
    if (!strcmp(t, "sp78") && info.size == 2) return (int16_t)((b[0] << 8) | b[1]) / 256.0; // Intel temperatures
    if (!strcmp(t, "ui8 ")) return b[0];
    if (!strcmp(t, "ui16")) return (b[0] << 8) | b[1];
    if (!strcmp(t, "ui32")) return ((uint32_t)b[0] << 24) | ((uint32_t)b[1] << 16) | ((uint32_t)b[2] << 8) | b[3];
    return -1;
}

int smc_key_count(void) {
    double v = smc_read_number("#KEY");
    return v < 0 ? 0 : (int)v;
}

int smc_key_at(int index, char *key_out, char *type_out) {
    if (smc_open()) return -1;
    smc_param_t in, out;
    memset(&in, 0, sizeof in); memset(&out, 0, sizeof out);
    in.data8 = CMD_READ_INDEX;
    in.data32 = (uint32_t)index;
    if (smc_call(&in, &out)) return -1;
    uint32_t key = out.key;
    u32_to_key(key, key_out);

    memset(&in, 0, sizeof in); memset(&out, 0, sizeof out);
    in.key = key;
    in.data8 = CMD_READ_KEYINFO;
    if (smc_call(&in, &out)) return -1;
    u32_to_key(out.info.type, type_out);
    return 0;
}
