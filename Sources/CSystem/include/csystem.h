#pragma once
#include <stdint.h>

// ---- SMC (fans, temperatures). Works without admin rights on Intel and Apple Silicon.
int smc_open(void);
/// Reads a numeric SMC key ("F0Ac", "FNum", "Tp09"...). Returns -1 when missing or unreadable.
double smc_read_number(const char *key);
/// Number of keys the SMC exposes.
int smc_key_count(void);
/// Key name and data type at an index. Both buffers must hold 5 bytes. Returns 0 on success.
int smc_key_at(int index, char *key_out, char *type_out);

// ---- Network byte counters (64-bit, physical "en" interfaces only).
typedef struct {
    uint64_t ibytes;
    uint64_t obytes;
} net_totals_t;
net_totals_t net_read_totals(void);

// ---- AI command-line tools running on this Mac.
enum { AI_KIND_CLAUDE = 1, AI_KIND_CODEX = 2, AI_KIND_GEMINI = 3 };
typedef struct {
    int32_t pid;
    int32_t kind;
    uint64_t cpu_ns;  // total CPU time used so far, in nanoseconds
} ai_proc_t;
/// Fills `out` with up to `max` AI CLI processes. Returns how many were found.
int ai_scan(ai_proc_t *out, int max);

enum { AI_HOST_NONE = 0, AI_HOST_CLAUDE_APP = 1, AI_HOST_CODEX_APP = 2 };
typedef struct {
    int32_t ppid;
    int32_t host;        // AI_HOST_*: which desktop app (if any) started this process
    int64_t start_sec;   // process start time, unix seconds
    char cwd[1024];      // working directory
    char session[40];    // session id given with --resume or --session-id, or ""
    int32_t fork_session;  // --fork-session was given: `session` names the parent, not this process's file
    char claude_dir[1024]; // CLAUDE_CONFIG_DIR from the process's environment, or ""
    char codex_home[1024]; // CODEX_HOME from the process's environment, or ""
} ai_proc_info_t;
/// Details used to match a CLI process to its session log. Reads no argument other than a session id
/// and --fork-session, and no environment variable other than CLAUDE_CONFIG_DIR and CODEX_HOME.
int ai_proc_info(int32_t pid, ai_proc_info_t *out);
/// Start time (unix milliseconds) of the process's newest child, 0 when it has none, -1 on error.
/// A tool call that runs a command has a child that started after the call was logged.
int64_t ai_newest_child_start_ms(int32_t pid);

// ---- Debug: capture a region of the screen (used by `--snapshot`). Returns NULL if unavailable.
#include <CoreGraphics/CoreGraphics.h>
/// Captures `rect` showing `window` and everything beneath it (so windows in front are left out).
CGImageRef gw_capture_below(CGRect rect, uint32_t window);

// ---- Keychain
/// Whether keychain reads in this process may show macOS's password dialog. On at launch.
void keychain_allow_dialogs(int allowed);

// ---- UDP discovery beacon (broadcast to every IPv4 interface's broadcast address).
/// Opens a non-blocking UDP socket bound to `port` that can send and receive broadcasts. Returns -1 on failure.
int beacon_open(uint16_t port);
/// Sends `len` bytes to the broadcast address of every up, non-loopback IPv4 interface. Returns how many sends succeeded.
int beacon_broadcast(int fd, const void *buf, size_t len, uint16_t port);
/// Reads one datagram. Writes the sender's IPv4 address into `ip_out` (at least 64 bytes). Returns bytes read or -1.
long beacon_receive(int fd, void *buf, size_t cap, char *ip_out);
