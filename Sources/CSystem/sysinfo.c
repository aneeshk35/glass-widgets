#include "csystem.h"
#include <libproc.h>
#include <mach/mach_time.h>
#include <net/if.h>
#include <net/if_dl.h>
#include <net/route.h>
#include <stdlib.h>
#include <string.h>
#include <sys/socket.h>
#include <sys/sysctl.h>

net_totals_t net_read_totals(void) {
    net_totals_t t = {0, 0};
    int mib[6] = {CTL_NET, PF_ROUTE, 0, 0, NET_RT_IFLIST2, 0};
    size_t len = 0;
    if (sysctl(mib, 6, NULL, &len, NULL, 0) < 0) return t;
    char *buf = malloc(len);
    if (!buf) return t;
    if (sysctl(mib, 6, buf, &len, NULL, 0) < 0) { free(buf); return t; }

    for (char *p = buf; p < buf + len;) {
        struct if_msghdr *ifm = (struct if_msghdr *)p;
        if (ifm->ifm_msglen == 0) break;
        if (ifm->ifm_type == RTM_IFINFO2) {
            struct if_msghdr2 *m2 = (struct if_msghdr2 *)p;
            struct sockaddr_dl *sdl = (struct sockaddr_dl *)(m2 + 1);
            if (sdl->sdl_nlen >= 2 && strncmp(sdl->sdl_data, "en", 2) == 0) {
                t.ibytes += m2->ifm_data.ifi_ibytes;
                t.obytes += m2->ifm_data.ifi_obytes;
            }
        }
        p += ifm->ifm_msglen;
    }
    free(buf);
    return t;
}

static int kind_for_name(const char *n) {
    if (!strcmp(n, "claude")) return AI_KIND_CLAUDE;
    if (!strcmp(n, "codex")) return AI_KIND_CODEX;
    if (!strcmp(n, "gemini")) return AI_KIND_GEMINI;
    return 0;
}

static int is_script_host(const char *n) {
    return !strcmp(n, "node") || !strcmp(n, "bun") || !strcmp(n, "deno");
}

/// Copies a process's KERN_PROCARGS2 data (argc, executable path, argv, environment) into `buf`,
/// which must hold `cap + 1` bytes, and NUL-terminates it. The kernel copies whatever is in the
/// process's argument area, which the process can overwrite, so the last string may have no NUL of
/// its own; the extra byte keeps every strstr/strcmp/strlen inside the buffer. Returns the size, or 0.
static size_t read_procargs(pid_t pid, char *buf, size_t cap) {
    int mib[3] = {CTL_KERN, KERN_PROCARGS2, pid};
    size_t size = cap;
    if (sysctl(mib, 3, buf, &size, NULL, 0) < 0 || size <= sizeof(int) || size > cap) return 0;
    buf[size] = 0;
    return size;
}

static size_t procargs_cap(void) {
    int mib_max[2] = {CTL_KERN, KERN_ARGMAX};
    int argmax = 0;
    size_t sz = sizeof argmax;
    if (sysctl(mib_max, 2, &argmax, &sz, NULL, 0) < 0 || argmax <= 0) argmax = 1 << 20;
    return (size_t)argmax;
}

/// For node/bun processes, looks at the executable path and arguments (never the environment)
/// to tell whether it is running Claude Code, Codex or Gemini CLI.
static int kind_for_args(pid_t pid) {
    static char *buf = NULL;
    static size_t cap = 0;
    if (!buf) {
        cap = procargs_cap();
        buf = malloc(cap + 1);
        if (!buf) return 0;
    }
    size_t size = read_procargs(pid, buf, cap);
    if (!size) return 0;

    int argc;
    memcpy(&argc, buf, sizeof argc);
    char *p = buf + sizeof(int);
    char *end = buf + size;

    // Executable path, then padding NULs, then argv.
    int strings = argc + 1;
    for (int i = 0; i < strings && p < end; i++) {
        while (p < end && *p == 0) p++;
        if (p >= end) break;
        const char *s = p;
        if (strstr(s, "claude-code") || strstr(s, "/bin/claude")) return AI_KIND_CLAUDE;
        if (strstr(s, "@openai/codex") || strstr(s, "/bin/codex")) return AI_KIND_CODEX;
        if (strstr(s, "gemini-cli") || strstr(s, "/bin/gemini")) return AI_KIND_GEMINI;
        p += strnlen(p, (size_t)(end - p)) + 1;
    }
    return 0;
}

int ai_scan(ai_proc_t *out, int max) {
    static mach_timebase_info_data_t tb = {0, 0};
    if (tb.denom == 0) mach_timebase_info(&tb);

    int bytes = proc_listallpids(NULL, 0);
    if (bytes <= 0) return 0;
    int cap = bytes + 64;
    pid_t *pids = malloc(sizeof(pid_t) * (size_t)cap);
    if (!pids) return 0;
    int n = proc_listallpids(pids, (int)(sizeof(pid_t) * (size_t)cap));
    int found = 0;

    for (int i = 0; i < n && found < max; i++) {
        pid_t pid = pids[i];
        if (pid <= 0) continue;
        char name[2 * MAXCOMLEN + 1] = {0};
        if (proc_name(pid, name, sizeof name) <= 0) continue;

        int kind = kind_for_name(name);
        if (!kind && is_script_host(name)) kind = kind_for_args(pid);
        if (!kind) continue;

        struct proc_taskinfo ti;
        uint64_t cpu = 0;
        if (proc_pidinfo(pid, PROC_PIDTASKINFO, 0, &ti, sizeof ti) == (int)sizeof ti) {
            cpu = (ti.pti_total_user + ti.pti_total_system) * tb.numer / tb.denom;
        }
        out[found].pid = pid;
        out[found].kind = kind;
        out[found].cpu_ns = cpu;
        found++;
    }
    free(pids);
    return found;
}

static int is_uuid(const char *s) {
    if (strlen(s) != 36) return 0;
    for (int i = 0; i < 36; i++) {
        char c = s[i];
        if (i == 8 || i == 13 || i == 18 || i == 23) { if (c != '-') return 0; }
        else if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F'))) return 0;
    }
    return 1;
}

static void copy_value(char *out, size_t cap, const char *value) {
    if (strlen(value) < cap) strlcpy(out, value, cap);
}

/// Reads the few things the session matching needs from the process's arguments and environment:
/// the session id passed with --resume / --session-id, whether --fork-session was given, and the
/// CLAUDE_CONFIG_DIR and CODEX_HOME variables. Every other argument and variable is skipped unread
/// (arguments can hold prompt text, the environment can hold secrets).
static void args_info(pid_t pid, ai_proc_info_t *out) {
    size_t cap = procargs_cap();
    char *buf = malloc(cap + 1);
    if (!buf) return;
    size_t size = read_procargs(pid, buf, cap);
    if (!size) { free(buf); return; }

    int argc;
    memcpy(&argc, buf, sizeof argc);
    char *p = buf + sizeof(int);
    char *end = buf + size;
    p += strnlen(p, (size_t)(end - p));  // executable path
    int want_next = 0;
    int i = 0;
    for (; i < argc && p < end; i++) {
        while (p < end && *p == 0) p++;
        if (p >= end) break;
        const char *s = p;
        p += strnlen(p, (size_t)(end - p)) + 1;
        const char *value = NULL;
        if (want_next) { value = s; want_next = 0; }
        else if (!strcmp(s, "--resume") || !strcmp(s, "-r") || !strcmp(s, "--session-id")) { want_next = 1; continue; }
        else if (!strcmp(s, "--fork-session")) { out->fork_session = 1; continue; }
        else if (!strncmp(s, "--resume=", 9)) value = s + 9;
        else if (!strncmp(s, "--session-id=", 13)) value = s + 13;
        if (value && !out->session[0] && is_uuid(value)) copy_value(out->session, sizeof out->session, value);
    }
    // The environment follows argv, one NAME=value string each, ending at an empty string.
    if (i == argc) {
        while (p < end && *p == 0) p++;
        while (p < end && *p) {
            const char *s = p;
            p += strnlen(p, (size_t)(end - p)) + 1;
            if (!strncmp(s, "CLAUDE_CONFIG_DIR=", 18)) copy_value(out->claude_dir, sizeof out->claude_dir, s + 18);
            else if (!strncmp(s, "CODEX_HOME=", 11)) copy_value(out->codex_home, sizeof out->codex_home, s + 11);
        }
    }
    free(buf);
}

int ai_proc_info(int32_t pid, ai_proc_info_t *out) {
    memset(out, 0, sizeof *out);
    struct proc_bsdinfo bi;
    if (proc_pidinfo(pid, PROC_PIDTBSDINFO, 0, &bi, sizeof bi) != (int)sizeof bi) return -1;
    out->ppid = (int32_t)bi.pbi_ppid;
    out->start_sec = (int64_t)bi.pbi_start_tvsec;

    struct proc_vnodepathinfo vpi;
    if (proc_pidinfo(pid, PROC_PIDVNODEPATHINFO, 0, &vpi, sizeof vpi) == (int)sizeof vpi) {
        strlcpy(out->cwd, vpi.pvi_cdir.vip_path, sizeof out->cwd);
    }

    // Walk up a few parents to see whether a desktop app started this session.
    pid_t cur = pid;
    for (int depth = 0; depth < 5 && cur > 1; depth++) {
        char path[PROC_PIDPATHINFO_MAXSIZE];
        if (proc_pidpath(cur, path, sizeof path) > 0) {
            if (strstr(path, "/Claude.app/Contents/")) { out->host = AI_HOST_CLAUDE_APP; break; }
            if (strstr(path, "/ChatGPT.app/Contents/") || strstr(path, "/Codex.app/Contents/")) { out->host = AI_HOST_CODEX_APP; break; }
        }
        struct proc_bsdinfo pi;
        if (proc_pidinfo(cur, PROC_PIDTBSDINFO, 0, &pi, sizeof pi) != (int)sizeof pi) break;
        cur = (pid_t)pi.pbi_ppid;
    }
    args_info(pid, out);
    return 0;
}

int64_t ai_newest_child_start_ms(int32_t pid) {
    int bytes = proc_listpids(PROC_PPID_ONLY, (uint32_t)pid, NULL, 0);
    if (bytes < 0) return -1;
    int cap = bytes / (int)sizeof(pid_t) + 16;
    pid_t *kids = malloc(sizeof(pid_t) * (size_t)cap);
    if (!kids) return -1;
    int n = proc_listpids(PROC_PPID_ONLY, (uint32_t)pid, kids, (int)(sizeof(pid_t) * (size_t)cap));
    if (n < 0) { free(kids); return -1; }
    n /= (int)sizeof(pid_t);
    int64_t newest = 0;
    for (int i = 0; i < n; i++) {
        if (kids[i] <= 0) continue;
        struct proc_bsdinfo bi;
        if (proc_pidinfo(kids[i], PROC_PIDTBSDINFO, 0, &bi, sizeof bi) != (int)sizeof bi) continue;
        if ((pid_t)bi.pbi_ppid != pid) continue;
        int64_t ms = (int64_t)bi.pbi_start_tvsec * 1000 + (int64_t)bi.pbi_start_tvusec / 1000;
        if (ms > newest) newest = ms;
    }
    free(kids);
    return newest;
}
