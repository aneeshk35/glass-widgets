#include "csystem.h"
#include <dlfcn.h>

// CGWindowListCreateImage is hidden from newer SDK headers, so look it up at runtime.
// Without Screen Recording permission macOS still returns this app's own windows and the wallpaper.
CGImageRef gw_capture_below(CGRect rect, uint32_t window) {
    typedef CGImageRef (*fn_t)(CGRect, uint32_t, uint32_t, uint32_t);
    static fn_t fn = NULL;
    if (!fn) fn = (fn_t)dlsym(RTLD_DEFAULT, "CGWindowListCreateImage");
    if (!fn) return NULL;
    // kCGWindowListOptionOnScreenBelowWindow | kCGWindowListOptionIncludingWindow
    return fn(rect, (1 << 2) | (1 << 3), window, 0);
}
