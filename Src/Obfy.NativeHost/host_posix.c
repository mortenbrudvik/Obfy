#if defined(__linux__) && !defined(_GNU_SOURCE)
#define _GNU_SOURCE
#endif
#if defined(__APPLE__) && !defined(_DARWIN_C_SOURCE)
#define _DARWIN_C_SOURCE
#endif

#ifndef NETHOST_USE_AS_STATIC
#define NETHOST_USE_AS_STATIC
#endif

#include <dirent.h>
#include <dlfcn.h>
#include <errno.h>
#include <fcntl.h>
#include <limits.h>
#include <stddef.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/mman.h>
#include <sys/resource.h>
#include <sys/stat.h>
#include <sys/types.h>
#include <unistd.h>

#if defined(__linux__)
#include <link.h>
#include <sys/prctl.h>
#elif defined(__APPLE__)
#include <mach-o/dyld.h>
#include <sys/ptrace.h>
#include <sys/sysctl.h>
#endif

#include <nethost.h>
#include <coreclr_delegates.h>
struct hostfxr_dotnet_environment_info;
#include <hostfxr.h>

#include "host_core.h"
#include "vm_core.h"
#include "host.generated.h"

#ifndef O_CLOEXEC
#define O_CLOEXEC 0
#endif
#ifndef O_NOFOLLOW
#define O_NOFOLLOW 0
#endif
#ifndef MAP_ANONYMOUS
#define MAP_ANONYMOUS MAP_ANON
#endif

#define OBFY_PATH_CAP 4096u

/* Placed in writable data (.data / __DATA,__data) so patching never mutates .text/.rodata or __TEXT. */
volatile uint64_t ObfyOverlayOffset = OBFY_SENTINEL;

typedef void (CORECLR_DELEGATE_CALLTYPE *obfy_set_args_fn)(
    int argc,
    char **argv);

typedef void (CORECLR_DELEGATE_CALLTYPE *obfy_set_native_vm_fn)(
    void *exec_fn_ptr);

typedef int (CORECLR_DELEGATE_CALLTYPE *obfy_run_fn)(
    void *payload,
    int payload_len,
    void *host_digest,
    int host_digest_len);

typedef struct ObfyCorInfoMethodInfoPrefix
{
    void *ftn;           /* +0x00 */
    void *scope;         /* +0x08 */
    uint8_t *ILCode;     /* +0x10 */
    uint32_t ILCodeSize; /* +0x18 */
} ObfyCorInfoMethodInfoPrefix;

typedef int32_t (CORECLR_DELEGATE_CALLTYPE *obfy_warmup_fn)(void);
typedef void *(*obfy_get_jit_fn)(void);
typedef int32_t (*obfy_compile_method_fn)(
    void *this_ptr,
    void *comp,
    ObfyCorInfoMethodInfoPrefix *info,
    uint32_t flags,
    uint8_t **native_entry,
    uint32_t *native_size_of_code);

static ObfyJitMethodEntry *g_jit_entries = NULL;
static size_t g_jit_alloc_bytes = 0u;
static uint32_t g_jit_entry_count = 0u;
static uint32_t g_min_il_size = 0u;
static uint32_t g_max_il_size = 0u;
static uint8_t g_masked_key[OBFY_KEY_SIZE];
static uint8_t g_key_pad[OBFY_KEY_SIZE];
static obfy_compile_method_fn g_orig_compile_method = NULL;
static void **g_jit_vtable = NULL;
static void *g_hook_addr = NULL;
static uint32_t g_host_flags = 0u;
static uint32_t g_jit_compile_hits = 0u;
static int g_hook_installed = 0;

static void emit_error(const char *message)
{
    fprintf(stderr, "%s\n", message);
    fflush(stderr);
}

static int invalid_payload(void)
{
    emit_error("Packed host: invalid payload.");
    return 1;
}

static int host_failed(const char *message)
{
    emit_error(message);
    return 1;
}

static int host_failed_rc(const char *fmt, int32_t rc)
{
    char buf[512];
    snprintf(buf, sizeof(buf), fmt, (int)rc);
    return host_failed(buf);
}

static int posix_read_range(void *ctx, uint64_t offset, void *buf, size_t len)
{
    int fd = *(const int *)ctx;
    uint8_t *p = (uint8_t *)buf;
    size_t done = 0u;

    if (offset > (uint64_t)INT64_MAX)
        return 0;

    while (done < len)
    {
        size_t rem = len - done;
        ssize_t n;
        if (offset > (uint64_t)INT64_MAX - (uint64_t)done)
            return 0;
        do
        {
            n = pread(fd, p + done, rem, (off_t)(offset + (uint64_t)done));
        } while (n < 0 && errno == EINTR);

        if (n <= 0)
            return 0;
        done += (size_t)n;
    }

    return 1;
}

static int get_self_path(char *buf, size_t buf_size)
{
    if (buf == NULL || buf_size < 2u)
        return 0;

#if defined(__linux__)
    {
        ssize_t n = readlink("/proc/self/exe", buf, buf_size - 1u);
        if (n <= 0 || (size_t)n >= buf_size - 1u)
            return 0;
        buf[n] = '\0';
        return 1;
    }
#elif defined(__APPLE__)
    {
        uint32_t sz = (uint32_t)buf_size;
        char *tmp = (char *)malloc(buf_size);
        char *resolved = NULL;
        if (tmp == NULL)
            return 0;

        if (_NSGetExecutablePath(tmp, &sz) != 0)
        {
            free(tmp);
            tmp = (char *)malloc((size_t)sz + 1u);
            if (tmp == NULL)
                return 0;
            if (_NSGetExecutablePath(tmp, &sz) != 0)
            {
                free(tmp);
                return 0;
            }
        }

        resolved = realpath(tmp, NULL);
        free(tmp);
        if (resolved == NULL)
            return 0;

        if (strlen(resolved) >= buf_size)
        {
            free(resolved);
            return 0;
        }
        strcpy(buf, resolved);
        free(resolved);
        return 1;
    }
#else
    (void)buf;
    (void)buf_size;
    return 0;
#endif
}

static int is_ascii_ext_ci(const char *ext, const char *target)
{
    size_t i;
    for (i = 0u; i < 4u; i++)
    {
        unsigned char a = (unsigned char)ext[i];
        unsigned char b = (unsigned char)target[i];
        if (a >= (unsigned char)'A' && a <= (unsigned char)'Z')
            a = (unsigned char)(a + ((unsigned char)'a' - (unsigned char)'A'));
        if (a != b)
            return 0;
    }
    return ext[4] == '\0';
}

static int runtimeconfig_path(const char *exe_path, char *buf, size_t buf_size)
{
    static const char suffix[] = ".runtimeconfig.json";
    const char *slash;
    const char *dot;
    size_t path_len;
    size_t base_len;

    if (exe_path == NULL || buf == NULL || buf_size == 0u)
        return 0;

    path_len = strlen(exe_path);
    base_len = path_len;
    slash = strrchr(exe_path, '/');
    dot = strrchr(exe_path, '.');
    if (dot != NULL && (slash == NULL || dot > slash) &&
        (size_t)(path_len - (size_t)(dot - exe_path)) == 4u &&
        (is_ascii_ext_ci(dot, ".dll") || is_ascii_ext_ci(dot, ".exe")))
    {
        base_len = (size_t)(dot - exe_path);
    }

    if (base_len + sizeof(suffix) > buf_size)
        return 0;

    memcpy(buf, exe_path, base_len);
    memcpy(buf + base_len, suffix, sizeof(suffix));
    return 1;
}

static int exe_directory(const char *exe_path, char *buf, size_t buf_size)
{
    const char *slash;
    size_t dir_len;

    if (exe_path == NULL || buf == NULL || buf_size == 0u)
        return 0;

    slash = strrchr(exe_path, '/');
    if (slash == NULL)
        return 0;

    dir_len = (size_t)(slash - exe_path) + 1u;
    if (dir_len + 1u > buf_size)
        return 0;

    memcpy(buf, exe_path, dir_len);
    buf[dir_len] = '\0';
    return 1;
}

static int compute_file_sha256_fd(
    const char *path,
    uint8_t out_hash[OBFY_HASH_SIZE],
    int *keep_fd_out)
{
    int fd;
    struct stat st;
    uint64_t file_size;
    uint64_t pos = 0ULL;
    uint8_t *scratch = NULL;
    ObfySha256Ctx sha;
    int ok = 0;

    if (keep_fd_out != NULL)
        *keep_fd_out = -1;

    fd = open(path, O_RDONLY | O_CLOEXEC);
    if (fd < 0)
        return 0;

    if (fstat(fd, &st) != 0 ||
        !S_ISREG(st.st_mode) ||
        st.st_size <= 0 ||
        (uint64_t)st.st_size > 1024ULL * 1024ULL)
    {
        close(fd);
        return 0;
    }
    file_size = (uint64_t)st.st_size;

    scratch = (uint8_t *)malloc(OBFY_HASH_CHUNK_SIZE);
    if (scratch == NULL)
    {
        close(fd);
        return 0;
    }

    obfy_sha256_init(&sha);
    while (pos < file_size)
    {
        uint64_t rem = file_size - pos;
        size_t chunk = rem > (uint64_t)OBFY_HASH_CHUNK_SIZE ? OBFY_HASH_CHUNK_SIZE : (size_t)rem;
        if (!posix_read_range(&fd, pos, scratch, chunk))
        {
            obfy_secure_zero(&sha, sizeof(sha));
            goto cleanup;
        }
        obfy_sha256_update(&sha, scratch, chunk);
        pos += (uint64_t)chunk;
    }
    obfy_sha256_final(&sha, out_hash);
    ok = 1;

cleanup:
    obfy_secure_zero(scratch, OBFY_HASH_CHUNK_SIZE);
    free(scratch);
    if (ok && keep_fd_out != NULL)
        *keep_fd_out = fd;
    else
        close(fd);
    return ok;
}

static int run_native_anti_debug(void)
{
#if defined(__linux__)
    static const uint8_t enc_proc_self_status[17] = {
        0x15u, 0x3Bu, 0x2Eu, 0x02u, 0x1Du, 0xA0u, 0xD3u, 0xD4u, 0xAEu, 0xB5u,
        0xCBu, 0x86u, 0x72u, 0x76u, 0x5Cu, 0x4Cu, 0x39u
    };
    static const uint8_t enc_tracer_pid[10] = {
        0x3Au, 0xE7u, 0xDDu, 0x80u, 0x6Fu, 0x43u, 0x08u, 0x16u, 0xC2u, 0xF7u
    };
    char status_path[18];
    char tracer_key[11];
    char buf[4096];
    int fd;
    ssize_t n;
    char *line;
    size_t key_len = 10u;

    obfy_decode_astr(status_path, enc_proc_self_status, 17u, 0x3Au, 0x11u);
    fd = open(status_path, O_RDONLY | O_CLOEXEC);
    obfy_secure_zero(status_path, sizeof(status_path));
    if (fd >= 0)
    {
        size_t total = 0u;
        while (total < sizeof(buf) - 1u)
        {
            do
            {
                n = read(fd, buf + total, sizeof(buf) - 1u - total);
            } while (n < 0 && errno == EINTR);
            if (n <= 0)
                break;
            total += (size_t)n;
        }
        close(fd);
        buf[total] = '\0';

        obfy_decode_astr(tracer_key, enc_tracer_pid, key_len, 0x6Eu, 0x27u);
        line = buf;
        while (*line != '\0')
        {
            char *nl = strchr(line, '\n');
            if (nl != NULL)
                *nl = '\0';

            if (strncmp(line, tracer_key, key_len) == 0)
            {
                const char *p = line + key_len;
                long pid;
                while (*p == ' ' || *p == '\t')
                    p++;
                pid = strtol(p, NULL, 10);
                obfy_secure_zero(tracer_key, sizeof(tracer_key));
                obfy_secure_zero(buf, sizeof(buf));
                if (pid != 0L)
                    return 0;
                break;
            }

            if (nl == NULL)
                break;
            line = nl + 1;
        }
        obfy_secure_zero(tracer_key, sizeof(tracer_key));
        obfy_secure_zero(buf, sizeof(buf));
    }

    {
        struct rlimit rl;
        rl.rlim_cur = 0;
        rl.rlim_max = 0;
        (void)setrlimit(RLIMIT_CORE, &rl);
    }
    (void)prctl(PR_SET_DUMPABLE, 0, 0, 0, 0);
    return 1;
#elif defined(__APPLE__)
    int mib[4];
    struct kinfo_proc info;
    size_t size = sizeof(info);

    memset(&info, 0, sizeof(info));
    mib[0] = CTL_KERN;
    mib[1] = KERN_PROC;
    mib[2] = KERN_PROC_PID;
    mib[3] = getpid();

    if (sysctl(mib, 4u, &info, &size, NULL, 0u) == 0)
    {
        if ((info.kp_proc.p_flag & P_TRACED) != 0)
            return 0;
    }

    {
        struct rlimit rl;
        rl.rlim_cur = 0;
        rl.rlim_max = 0;
        (void)setrlimit(RLIMIT_CORE, &rl);
    }
    (void)ptrace(PT_DENY_ATTACH, 0, (caddr_t)0, 0);
    return 1;
#else
    return 1;
#endif
}

static void unset_encoded_env(const uint8_t *enc, size_t len, uint8_t mask, uint8_t step)
{
    char name[40];
    if (len >= sizeof(name))
        return;
    obfy_decode_astr(name, enc, len, mask, step);
    (void)unsetenv(name);
    obfy_secure_zero(name, sizeof(name));
}

static void set_encoded_env_zero(const uint8_t *enc, size_t len, uint8_t mask, uint8_t step)
{
    char name[40];
    if (len >= sizeof(name))
        return;
    obfy_decode_astr(name, enc, len, mask, step);
    (void)setenv(name, "0", 1);
    obfy_secure_zero(name, sizeof(name));
}

static void sanitize_environment(uint32_t flags)
{
    static const uint8_t enc_env_startup_hooks[20] = {
        0x6Fu, 0x0Du, 0x0Du, 0x3Eu, 0xC2u, 0xCAu, 0xEAu, 0x9Fu, 0xB7u, 0xBBu,
        0x43u, 0x7Cu, 0x6Au, 0x06u, 0x32u, 0xCCu, 0xD4u, 0xFDu, 0x82u, 0xB3u
    };
    static const uint8_t enc_env_additional_deps[22] = {
        0x19u, 0xCFu, 0xF7u, 0x88u, 0xACu, 0x58u, 0x70u, 0x13u, 0x31u, 0xDCu, 0xF2u,
        0x8Au, 0x48u, 0x6Bu, 0x09u, 0x2Bu, 0xC1u, 0xEFu, 0x97u, 0xB3u, 0x49u, 0x6Fu
    };

    unset_encoded_env(enc_env_startup_hooks, sizeof(enc_env_startup_hooks), 0x2Bu, 0x17u);
    unset_encoded_env(enc_env_additional_deps, sizeof(enc_env_additional_deps), 0x5Du, 0x23u);

    if ((flags & (OBFY_FLAG_ANTI_DEBUG | OBFY_FLAG_JIT_HOOK)) != 0u)
    {
        static const uint8_t enc_env_ld_preload[10] = {
            0x1Fu, 0x34u, 0xD2u, 0xFAu, 0x95u, 0xA1u, 0x4Du, 0x51u, 0x7Au, 0x1Cu
        };
        static const uint8_t enc_env_dyld_insert[21] = {
            0x23u, 0xD7u, 0xF9u, 0x98u, 0x5Cu, 0x63u, 0x1Fu, 0x2Bu, 0xDAu, 0x94u, 0xB9u, 0x4Bu,
            0x77u, 0x2Bu, 0xCBu, 0xE2u, 0x96u, 0xACu, 0x6Cu, 0x09u, 0x20u
        };
        static const uint8_t enc_env_dyld_flat[25] = {
            0x3Fu, 0xCDu, 0xE1u, 0x82u, 0x80u, 0xBEu, 0x5Eu, 0x78u, 0x00u, 0x19u, 0x2Au, 0xC8u,
            0xEBu, 0x81u, 0x8Du, 0xADu, 0x45u, 0x65u, 0x70u, 0x13u, 0x3Cu, 0xD8u, 0xE0u, 0xF9u,
            0x96u
        };
        static const uint8_t enc_env_coreclr_enable_prof[24] = {
            0x70u, 0x1Fu, 0x3Fu, 0xCFu, 0xE4u, 0x88u, 0xB3u, 0xA1u, 0x5Eu, 0x76u, 0x14u, 0x30u,
            0xC3u, 0xE9u, 0x96u, 0xB6u, 0x51u, 0x6Fu, 0x7Bu, 0x13u, 0x3Bu, 0xDDu, 0xFFu, 0x89u
        };
        static const uint8_t enc_env_cor_enable_prof[20] = {
            0x32u, 0xD5u, 0x91u, 0xB3u, 0x50u, 0x70u, 0x26u, 0xD2u, 0xF5u, 0xA7u,
            0x54u, 0x64u, 0x0Fu, 0xC9u, 0xE9u, 0x91u, 0x4Du, 0x63u, 0x1Du, 0x3Bu
        };
        static const uint8_t enc_env_coreclr_prof[16] = {
            0x0Cu, 0x25u, 0xD7u, 0xE5u, 0xF8u, 0x9Au, 0xA3u, 0x53u,
            0x77u, 0x10u, 0x12u, 0x3Eu, 0xDAu, 0xE2u, 0x8Cu, 0xB6u
        };
        static const uint8_t enc_env_coreclr_prof_path[21] = {
            0x26u, 0xC5u, 0xFDu, 0x91u, 0xBAu, 0x52u, 0x11u, 0x37u, 0xDDu, 0xE0u, 0x98u,
            0xBAu, 0x68u, 0x0Au, 0x2Eu, 0xC2u, 0xEAu, 0x8Au, 0xBEu, 0x70u, 0x01u
        };
        static const uint8_t enc_env_cor_prof[12] = {
            0xCAu, 0xD3u, 0xFDu, 0x9Du, 0x85u, 0xBAu, 0xB4u, 0x48u, 0x68u, 0x78u, 0x02u, 0x08u
        };
        static const uint8_t enc_env_cor_prof_path[17] = {
            0xE0u, 0x9Bu, 0x57u, 0x69u, 0x37u, 0xCAu, 0x86u, 0xBCu, 0x62u,
            0x10u, 0xC8u, 0xECu, 0xB0u, 0x70u, 0x10u, 0xD6u, 0xFBu
        };
        static const uint8_t enc_env_dotnet_diag_ports[22] = {
            0x5Bu, 0x03u, 0x2Du, 0xE8u, 0x96u, 0x54u, 0x72u, 0x1Eu, 0xEEu, 0xD5u, 0x86u,
            0x60u, 0x54u, 0x1Bu, 0xE1u, 0xABu, 0x8Cu, 0x4Cu, 0x26u, 0x04u, 0xD7u, 0xA3u
        };
        static const uint8_t enc_env_complus_diag_ports[23] = {
            0xF4u, 0x83u, 0xACu, 0xA6u, 0x67u, 0x55u, 0x46u, 0x15u, 0x1Bu, 0x1Du, 0xE8u, 0xF9u,
            0xDDu, 0xA7u, 0xAEu, 0x86u, 0x6Eu, 0x7Fu, 0x61u, 0x29u, 0x29u, 0x04u, 0xF6u
        };
        static const uint8_t enc_env_dotnet_enable_diag[24] = {
            0x8Du, 0xA5u, 0x5Fu, 0x62u, 0x08u, 0x3Au, 0xD0u, 0xF5u, 0xBFu, 0x93u, 0x71u, 0x58u,
            0x30u, 0x32u, 0xFEu, 0xD9u, 0xBEu, 0x94u, 0x74u, 0x4Fu, 0x29u, 0x17u, 0xFCu, 0xB3u
        };
        static const uint8_t enc_env_complus_enable_diag[25] = {
            0x90u, 0xBDu, 0x5Cu, 0x60u, 0x23u, 0x1Bu, 0xFEu, 0xF3u, 0x8Eu, 0x84u, 0x68u, 0x4Au,
            0x2Bu, 0x03u, 0xC1u, 0xCDu, 0xA2u, 0x85u, 0x6Fu, 0x4Fu, 0x4Cu, 0x2Au, 0x14u, 0xFFu, 0xC8u
        };

        unset_encoded_env(enc_env_ld_preload, sizeof(enc_env_ld_preload), 0x53u, 0x1Du);
        unset_encoded_env(enc_env_dyld_insert, sizeof(enc_env_dyld_insert), 0x67u, 0x27u);
        unset_encoded_env(enc_env_dyld_flat, sizeof(enc_env_dyld_flat), 0x7Bu, 0x19u);
        unset_encoded_env(enc_env_coreclr_enable_prof, sizeof(enc_env_coreclr_enable_prof), 0x33u, 0x1Du);
        unset_encoded_env(enc_env_cor_enable_prof, sizeof(enc_env_cor_enable_prof), 0x71u, 0x29u);
        unset_encoded_env(enc_env_coreclr_prof, sizeof(enc_env_coreclr_prof), 0x4Fu, 0x1Bu);
        unset_encoded_env(enc_env_coreclr_prof_path, sizeof(enc_env_coreclr_prof_path), 0x65u, 0x25u);
        unset_encoded_env(enc_env_cor_prof, sizeof(enc_env_cor_prof), 0x89u, 0x13u);
        unset_encoded_env(enc_env_cor_prof_path, sizeof(enc_env_cor_prof_path), 0xA3u, 0x31u);
        unset_encoded_env(enc_env_dotnet_diag_ports, sizeof(enc_env_dotnet_diag_ports), 0x1Fu, 0x2Du);
        unset_encoded_env(enc_env_complus_diag_ports, sizeof(enc_env_complus_diag_ports), 0xB7u, 0x15u);
        set_encoded_env_zero(enc_env_dotnet_enable_diag, sizeof(enc_env_dotnet_enable_diag), 0xC9u, 0x21u);
        set_encoded_env_zero(enc_env_complus_enable_diag, sizeof(enc_env_complus_enable_diag), 0xD3u, 0x1Fu);
    }

    if ((flags & OBFY_FLAG_JIT_HOOK) != 0u)
    {
        static const uint8_t enc_dotnet_jitname[14] = {
            0x5Du, 0x01u, 0xD7u, 0xF6u, 0xA8u, 0x76u, 0x08u, 0xC6u, 0xA8u, 0x82u, 0x65u, 0x01u, 0xF8u, 0xAFu
        };
        static const uint8_t enc_complus_jitname[15] = {
            0x60u, 0x2Bu, 0xE8u, 0xB6u, 0x4Bu, 0x1Du, 0xDAu, 0xB5u, 0x61u, 0x05u, 0xD9u, 0xA0u, 0x4Eu, 0x1Du, 0xD4u
        };
        static const uint8_t enc_dotnet_altjit[13] = {
            0x75u, 0x11u, 0xDFu, 0xF6u, 0xA0u, 0x46u, 0x60u, 0x2Du, 0xF5u, 0xB2u, 0xB9u, 0x49u, 0x39u
        };
        static const uint8_t enc_complus_altjit[14] = {
            0x0Cu, 0x29u, 0x30u, 0xC4u, 0xC7u, 0xB7u, 0xAAu, 0xAFu, 0x46u, 0x72u, 0x41u, 0x06u, 0x0Au, 0x0Eu
        };
        static const uint8_t enc_dotnet_altjitname[17] = {
            0x1Fu, 0xCBu, 0xF9u, 0x98u, 0xBAu, 0x7Cu, 0x0Eu, 0x3Bu, 0xCFu, 0xB8u, 0xBFu, 0x77u, 0x33u, 0x3Eu, 0xF8u, 0xAFu, 0x8Eu
        };
        static const uint8_t enc_complus_altjitname[18] = {
            0x2Eu, 0xC3u, 0xE6u, 0x9Au, 0x85u, 0x7Du, 0x54u, 0x19u, 0x24u, 0xE8u, 0xD7u, 0x88u, 0x88u, 0x74u, 0x51u, 0x5Fu, 0x30u, 0x19u
        };

        unset_encoded_env(enc_dotnet_jitname, sizeof(enc_dotnet_jitname), 0x19u, 0x35u);
        unset_encoded_env(enc_complus_jitname, sizeof(enc_complus_jitname), 0x23u, 0x41u);
        unset_encoded_env(enc_dotnet_altjit, sizeof(enc_dotnet_altjit), 0x31u, 0x2Du);
        unset_encoded_env(enc_complus_altjit, sizeof(enc_complus_altjit), 0x4Fu, 0x17u);
        unset_encoded_env(enc_dotnet_altjitname, sizeof(enc_dotnet_altjitname), 0x5Bu, 0x29u);
        unset_encoded_env(enc_complus_altjitname, sizeof(enc_complus_altjitname), 0x6Du, 0x1Fu);
    }

    if ((flags & OBFY_FLAG_SELF_CONTAINED) != 0u)
    {
        static const uint8_t enc_env_dotnet_root[11] = {
            0x03u, 0x2Du, 0x29u, 0xD6u, 0xF6u, 0x9Au, 0xB6u, 0x56u, 0x50u, 0x75u, 0x01u
        };
        static const uint8_t enc_env_dotnet_root_x64[15] = {
            0x1Du, 0x33u, 0xCBu, 0x8Cu, 0xA0u, 0x5Cu, 0x74u, 0x1Cu,
            0x3Eu, 0xDBu, 0xE3u, 0x85u, 0xA5u, 0x16u, 0x77u
        };
        static const uint8_t enc_env_dotnet_root_arm64[17] = {
            0x2Fu, 0xD7u, 0x91u, 0xBCu, 0x5Au, 0x18u, 0x26u, 0xF4u,
            0x9Cu, 0x4Fu, 0x79u, 0x05u, 0xC6u, 0xE6u, 0xACu, 0x38u,
            0x0Fu
        };
        static const uint8_t enc_env_multilevel_lookup[24] = {
            0x39u, 0xE1u, 0x8Bu, 0x5Eu, 0x04u, 0x26u, 0xFCu, 0x99u,
            0x50u, 0x7Au, 0x33u, 0xD1u, 0x85u, 0xBFu, 0x7Du, 0x19u,
            0xC1u, 0xE1u, 0xA3u, 0x6Fu, 0x1Eu, 0xC9u, 0xE6u, 0xB4u
        };

        unset_encoded_env(enc_env_dotnet_root, sizeof(enc_env_dotnet_root), 0x47u, 0x1Bu);
        unset_encoded_env(enc_env_dotnet_root_x64, sizeof(enc_env_dotnet_root_x64), 0x59u, 0x23u);
        unset_encoded_env(enc_env_dotnet_root_arm64, sizeof(enc_env_dotnet_root_arm64), 0x6Bu, 0x2Du);
        set_encoded_env_zero(enc_env_multilevel_lookup, sizeof(enc_env_multilevel_lookup), 0x7Du, 0x31u);
    }
}

static void free_path_buffers(
    char **hostfxr_path,
    char **host_path,
    char **app_base,
    char **cfg,
    char **dotnet_root)
{
    free(*hostfxr_path);
    *hostfxr_path = NULL;
    free(*host_path);
    *host_path = NULL;
    free(*app_base);
    *app_base = NULL;
    free(*cfg);
    *cfg = NULL;
    free(*dotnet_root);
    *dotnet_root = NULL;
}

typedef struct ObfyFxrVersion
{
    uint32_t major;
    uint32_t minor;
    uint32_t patch;
    int is_stable;
} ObfyFxrVersion;

static int parse_u32_part_a(const char **pp, uint32_t *out)
{
    const char *p = *pp;
    uint32_t val = 0u;
    int digits = 0;

    while (*p >= '0' && *p <= '9')
    {
        uint32_t d = (uint32_t)(*p - '0');
        if (val > (UINT32_MAX - d) / 10u)
            return 0;
        val = val * 10u + d;
        digits = 1;
        p++;
    }

    if (!digits)
        return 0;
    *pp = p;
    *out = val;
    return 1;
}

static int parse_fxr_version_a(const char *name, ObfyFxrVersion *out)
{
    const char *p = name;
    ObfyFxrVersion v;

    if (name == NULL || out == NULL)
        return 0;
    if (!parse_u32_part_a(&p, &v.major) || *p != '.')
        return 0;
    p++;
    if (!parse_u32_part_a(&p, &v.minor) || *p != '.')
        return 0;
    p++;
    if (!parse_u32_part_a(&p, &v.patch))
        return 0;

    if (*p == '\0')
        v.is_stable = 1;
    else if (*p == '-' && p[1] != '\0')
        v.is_stable = 0;
    else
        return 0;

    *out = v;
    return 1;
}

static int is_fxr_version_newer_a(const ObfyFxrVersion *candidate, const ObfyFxrVersion *best)
{
    if (candidate->major != best->major)
        return candidate->major > best->major;
    if (candidate->minor != best->minor)
        return candidate->minor > best->minor;
    if (candidate->patch != best->patch)
        return candidate->patch > best->patch;
    return candidate->is_stable > best->is_stable;
}

static int copy_trimmed_dir_a(char *dst, size_t cap, const char *src)
{
    size_t len;
    if (dst == NULL || src == NULL || cap == 0u)
        return 0;
    len = strlen(src);
    while (len > 1u && src[len - 1u] == '/')
        len--;
    if (len + 1u > cap)
        return 0;
    memcpy(dst, src, len);
    dst[len] = '\0';
    return 1;
}

static int path_append_a(char *dst, size_t cap, const char *seg)
{
    size_t len;
    size_t slen;
    size_t need_slash;

    if (dst == NULL || seg == NULL || cap == 0u)
        return 0;
    len = strlen(dst);
    slen = strlen(seg);
    need_slash = (len > 0u && dst[len - 1u] != '/') ? 1u : 0u;
    if (len > cap || cap - len <= need_slash || cap - len - need_slash <= slen)
        return 0;

    if (need_slash)
        dst[len++] = '/';
    memcpy(dst + len, seg, slen);
    dst[len + slen] = '\0';
    return 1;
}

static int is_regular_file_a(const char *path)
{
    struct stat st;
    return stat(path, &st) == 0 && S_ISREG(st.st_mode);
}

static int is_directory_a(const char *path)
{
    struct stat st;
    return stat(path, &st) == 0 && S_ISDIR(st.st_mode);
}

static int find_highest_fxr_a(
    const char *root_dir,
    const char *host_seg,
    const char *fxr_seg,
    const char *lib_name,
    char *hostfxr_path,
    size_t hostfxr_cap)
{
    char *fxr_dir = NULL;
    char *entry_dir = NULL;
    char *candidate = NULL;
    DIR *dir = NULL;
    struct dirent *ent;
    ObfyFxrVersion best = { 0u, 0u, 0u, 0 };
    int found = 0;

    fxr_dir = (char *)calloc(OBFY_PATH_CAP, 1u);
    entry_dir = (char *)calloc(OBFY_PATH_CAP, 1u);
    candidate = (char *)calloc(OBFY_PATH_CAP, 1u);
    if (!fxr_dir || !entry_dir || !candidate)
        goto done;

    if (!copy_trimmed_dir_a(fxr_dir, OBFY_PATH_CAP, root_dir) ||
        !path_append_a(fxr_dir, OBFY_PATH_CAP, host_seg) ||
        !path_append_a(fxr_dir, OBFY_PATH_CAP, fxr_seg))
    {
        goto done;
    }

    dir = opendir(fxr_dir);
    if (dir == NULL)
        goto done;

    while ((ent = readdir(dir)) != NULL)
    {
        ObfyFxrVersion ver;
        size_t len;
        if (!parse_fxr_version_a(ent->d_name, &ver))
            continue;
        if (found && !is_fxr_version_newer_a(&ver, &best))
            continue;

        if (!copy_trimmed_dir_a(entry_dir, OBFY_PATH_CAP, fxr_dir) ||
            !path_append_a(entry_dir, OBFY_PATH_CAP, ent->d_name) ||
            !is_directory_a(entry_dir))
        {
            continue;
        }

        if (!copy_trimmed_dir_a(candidate, OBFY_PATH_CAP, entry_dir) ||
            !path_append_a(candidate, OBFY_PATH_CAP, lib_name) ||
            !is_regular_file_a(candidate))
        {
            continue;
        }

        len = strlen(candidate);
        if (len + 1u <= hostfxr_cap)
        {
            memcpy(hostfxr_path, candidate, len + 1u);
            best = ver;
            found = 1;
        }
    }

done:
    if (dir != NULL)
        closedir(dir);
    free(fxr_dir);
    free(entry_dir);
    free(candidate);
    return found;
}

static int resolve_self_contained_hostfxr(
    const char *exe_dir,
    char *hostfxr_path,
    size_t hostfxr_cap,
    char *dotnet_root,
    size_t root_cap)
{
#if defined(__APPLE__)
    static const uint8_t enc_lib_name[16] = {
        0xFFu, 0xD3u, 0x83u, 0x60u, 0x40u, 0x25u, 0x09u, 0xC2u,
        0xB3u, 0x80u, 0x37u, 0x24u, 0x1Eu, 0xE2u, 0xDCu, 0xBEu
    };
    char lib_name[17];
#else
    static const uint8_t enc_lib_name[13] = {
        0xE3u, 0xC5u, 0xABu, 0x8Eu, 0x6Cu, 0x53u, 0x49u, 0x3Cu,
        0x0Fu, 0xE6u, 0x9Fu, 0xBDu, 0x84u
    };
    char lib_name[14];
#endif
    static const uint8_t enc_runtime_seg[7] = {
        0xD7u, 0xB1u, 0x8Du, 0x76u, 0x48u, 0x2Du, 0x3Au
    };
    static const uint8_t enc_host_seg[4] = {
        0xDFu, 0x8Fu, 0x7Au, 0x46u
    };
    static const uint8_t enc_fxr_seg[3] = {
        0xAFu, 0x86u, 0x41u
    };
    char runtime_seg[8];
    char host_seg[5];
    char fxr_seg[4];
    char *runtime_dir = NULL;
    int ok = 0;

#if defined(__APPLE__)
    obfy_decode_astr(lib_name, enc_lib_name, sizeof(enc_lib_name), 0x93u, 0x27u);
#else
    obfy_decode_astr(lib_name, enc_lib_name, sizeof(enc_lib_name), 0x8Fu, 0x1Du);
#endif
    obfy_decode_astr(runtime_seg, enc_runtime_seg, sizeof(enc_runtime_seg), 0xA5u, 0x1Fu);
    obfy_decode_astr(host_seg, enc_host_seg, sizeof(enc_host_seg), 0xB7u, 0x29u);
    obfy_decode_astr(fxr_seg, enc_fxr_seg, sizeof(enc_fxr_seg), 0xC9u, 0x35u);

    runtime_dir = (char *)calloc(OBFY_PATH_CAP, 1u);
    if (!runtime_dir)
        goto done;

    if (!copy_trimmed_dir_a(runtime_dir, OBFY_PATH_CAP, exe_dir) ||
        !path_append_a(runtime_dir, OBFY_PATH_CAP, runtime_seg))
    {
        goto done;
    }

    /* 1. <exe_dir>/runtime/host/fxr/<highest>/<libhostfxr> */
    if (find_highest_fxr_a(runtime_dir, host_seg, fxr_seg, lib_name, hostfxr_path, hostfxr_cap) &&
        copy_trimmed_dir_a(dotnet_root, root_cap, runtime_dir))
    {
        ok = 1;
        goto done;
    }

    /* 2. <exe_dir>/host/fxr/<highest>/<libhostfxr> */
    if (find_highest_fxr_a(exe_dir, host_seg, fxr_seg, lib_name, hostfxr_path, hostfxr_cap) &&
        copy_trimmed_dir_a(dotnet_root, root_cap, exe_dir))
    {
        ok = 1;
        goto done;
    }

    /* 3. <exe_dir>/runtime/<libhostfxr> */
    if (copy_trimmed_dir_a(hostfxr_path, hostfxr_cap, runtime_dir) &&
        path_append_a(hostfxr_path, hostfxr_cap, lib_name) &&
        is_regular_file_a(hostfxr_path) &&
        copy_trimmed_dir_a(dotnet_root, root_cap, runtime_dir))
    {
        ok = 1;
        goto done;
    }

    /* 4. <exe_dir>/<libhostfxr> */
    if (copy_trimmed_dir_a(dotnet_root, root_cap, exe_dir) &&
        copy_trimmed_dir_a(hostfxr_path, hostfxr_cap, dotnet_root) &&
        path_append_a(hostfxr_path, hostfxr_cap, lib_name) &&
        is_regular_file_a(hostfxr_path))
    {
        ok = 1;
        goto done;
    }

done:
    free(runtime_dir);
    obfy_secure_zero(lib_name, sizeof(lib_name));
    obfy_secure_zero(runtime_seg, sizeof(runtime_seg));
    obfy_secure_zero(host_seg, sizeof(host_seg));
    obfy_secure_zero(fxr_seg, sizeof(fxr_seg));
    if (!ok)
    {
        hostfxr_path[0] = '\0';
        dotnet_root[0] = '\0';
    }
    return ok;
}

static int load_symbol(void *lib, const char *name, void *out_fn_ptr)
{
    void *sym = dlsym(lib, name);
    if (sym == NULL)
        return 0;
    memcpy(out_fn_ptr, &sym, sizeof(sym));
    return 1;
}

static int read_urandom(uint8_t *buf, size_t len)
{
    int fd;
    size_t done = 0u;

    if (buf == NULL || len == 0u)
        return 0;

    fd = open("/dev/urandom", O_RDONLY | O_CLOEXEC);
    if (fd < 0)
        return 0;

    while (done < len)
    {
        ssize_t n;
        do
        {
            n = read(fd, buf + done, len - done);
        } while (n < 0 && errno == EINTR);
        if (n <= 0)
        {
            close(fd);
            obfy_secure_zero(buf, len);
            return 0;
        }
        done += (size_t)n;
    }

    close(fd);
    return 1;
}

static int ends_with_str(const char *str, const char *suffix)
{
    size_t slen;
    size_t suflen;
    if (str == NULL || suffix == NULL)
        return 0;
    slen = strlen(str);
    suflen = strlen(suffix);
    if (slen < suflen)
        return 0;
    return memcmp(str + (slen - suflen), suffix, suflen) == 0 ? 1 : 0;
}

static void cleanup_jit_hook(void)
{
    if (g_hook_installed != 0)
        return;

    if (g_jit_entries != NULL)
    {
        if (mprotect(g_jit_entries, g_jit_alloc_bytes, PROT_READ | PROT_WRITE) == 0)
            obfy_secure_zero(g_jit_entries, g_jit_alloc_bytes);
        (void)munmap(g_jit_entries, g_jit_alloc_bytes);
        g_jit_entries = NULL;
    }
    g_jit_alloc_bytes = 0u;
    g_jit_entry_count = 0u;
    g_min_il_size = 0u;
    g_max_il_size = 0u;
    g_jit_vtable = NULL;
    g_hook_addr = NULL;
    g_host_flags = 0u;
    obfy_secure_zero(g_masked_key, sizeof(g_masked_key));
    obfy_secure_zero(g_key_pad, sizeof(g_key_pad));
}

static int parse_jit_table(uint8_t *plain, uint32_t plain_len, uint8_t **out_pe, int32_t *out_pe_len)
{
    ObfyJitTableHeader hdr;
    uint64_t table_bytes;
    uint32_t pe_len;
    uint32_t i;
    int sorted = 1;

    *out_pe = NULL;
    *out_pe_len = 0;

    if (plain_len < sizeof(ObfyJitTableHeader))
        return 0;

    memcpy(&hdr, plain, sizeof(hdr));
    if (!jit_table_magic_valid(hdr.magic) || hdr.version != OBFY_JIT_TABLE_VERSION)
    {
        obfy_secure_zero(&hdr, sizeof(hdr));
        return 0;
    }

    if (hdr.entry_count > 0x00FFFFFFu ||
        (uint64_t)hdr.entry_count > ((uint64_t)plain_len - sizeof(ObfyJitTableHeader)) / sizeof(ObfyJitMethodEntry))
    {
        obfy_secure_zero(&hdr, sizeof(hdr));
        return 0;
    }

    table_bytes = (uint64_t)sizeof(ObfyJitTableHeader) + (uint64_t)hdr.entry_count * (uint64_t)sizeof(ObfyJitMethodEntry);
    pe_len = hdr.pe_length;
    if (pe_len == 0u || (uint64_t)pe_len != (uint64_t)plain_len - table_bytes || pe_len > (uint32_t)INT32_MAX)
    {
        obfy_secure_zero(&hdr, sizeof(hdr));
        return 0;
    }

    if (hdr.entry_count > 0u)
    {
        size_t alloc_bytes = (size_t)hdr.entry_count * sizeof(ObfyJitMethodEntry);
        void *mapped = mmap(NULL, alloc_bytes, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANONYMOUS, -1, 0);
        ObfyJitMethodEntry *entries;
        if (mapped == MAP_FAILED)
        {
            obfy_secure_zero(&hdr, sizeof(hdr));
            return 0;
        }
        entries = (ObfyJitMethodEntry *)mapped;

        memcpy(entries, plain + sizeof(ObfyJitTableHeader), alloc_bytes);
        for (i = 0u; i < hdr.entry_count; i++)
        {
            if (entries[i].il_size == 0u || entries[i].flags != 0u)
            {
                obfy_secure_zero(entries, alloc_bytes);
                (void)munmap(entries, alloc_bytes);
                obfy_secure_zero(&hdr, sizeof(hdr));
                return 0;
            }
            if (i > 0u && entries[i].il_size < entries[i - 1u].il_size)
                sorted = 0;
        }
        if (!sorted)
            qsort(entries, (size_t)hdr.entry_count, sizeof(ObfyJitMethodEntry), obfy_jit_compare_entries);

        if (mprotect(entries, alloc_bytes, PROT_READ) != 0)
        {
            obfy_secure_zero(entries, alloc_bytes);
            (void)munmap(entries, alloc_bytes);
            obfy_secure_zero(&hdr, sizeof(hdr));
            return 0;
        }

        if (!read_urandom(g_key_pad, OBFY_KEY_SIZE))
        {
            if (mprotect(entries, alloc_bytes, PROT_READ | PROT_WRITE) == 0)
                obfy_secure_zero(entries, alloc_bytes);
            (void)munmap(entries, alloc_bytes);
            obfy_secure_zero(&hdr, sizeof(hdr));
            return 0;
        }

        for (i = 0u; i < OBFY_KEY_SIZE; i++)
            g_masked_key[i] = (uint8_t)(hdr.master_key[i] ^ g_key_pad[i]);

        g_jit_entries = entries;
        g_jit_alloc_bytes = alloc_bytes;
        g_jit_entry_count = hdr.entry_count;
        g_min_il_size = entries[0].il_size;
        g_max_il_size = entries[hdr.entry_count - 1u].il_size;
    }

    obfy_secure_zero(&hdr, sizeof(hdr));
    obfy_secure_zero(plain, (size_t)table_bytes);
    *out_pe = plain + table_bytes;
    *out_pe_len = (int32_t)pe_len;
    return 1;
}

static int32_t obfy_hook_compile_method(
    void *this_ptr,
    void *comp,
    ObfyCorInfoMethodInfoPrefix *info,
    uint32_t flags,
    uint8_t **native_entry,
    uint32_t *native_size_of_code)
{
    int32_t rc = OBFY_CORJIT_OUTOFMEM;
    uint8_t stack_buf[512];
    uint8_t key[OBFY_KEY_SIZE];
    uint8_t *heap_buf = NULL;
    uint8_t *plain_buf = NULL;
    uint8_t *orig_il = NULL;
    uint32_t il_size = 0u;
    const ObfyJitMethodEntry *matched;

    if (info == NULL || info->ILCode == NULL || info->ILCodeSize == 0u || g_jit_entry_count == 0u ||
        info->ILCodeSize < g_min_il_size || info->ILCodeSize > g_max_il_size)
    {
        return g_orig_compile_method(this_ptr, comp, info, flags, native_entry, native_size_of_code);
    }

    il_size = info->ILCodeSize;
    matched = obfy_jit_find_entry(g_jit_entries, g_jit_entry_count, info->ILCode, il_size);
    if (matched == NULL)
        return g_orig_compile_method(this_ptr, comp, info, flags, native_entry, native_size_of_code);

    if ((g_host_flags & OBFY_FLAG_ANTI_DEBUG) != 0u)
    {
        uint32_t hit = __atomic_add_fetch(&g_jit_compile_hits, 1u, __ATOMIC_RELAXED);
        if (hit == 1u || (hit & 15u) == 0u)
        {
            if (g_jit_vtable == NULL || g_jit_vtable[0] != g_hook_addr)
                _exit(1);
        }
    }

    if (il_size <= sizeof(stack_buf))
    {
        plain_buf = stack_buf;
    }
    else
    {
        heap_buf = (uint8_t *)malloc((size_t)il_size);
        plain_buf = heap_buf;
    }

    if (plain_buf != NULL)
    {
        uint32_t j;
        for (j = 0u; j < OBFY_KEY_SIZE; j++)
            key[j] = (uint8_t)(g_masked_key[j] ^ g_key_pad[j]);

        for (j = 0u; j < il_size; j++)
            plain_buf[j] = (uint8_t)(info->ILCode[j] ^ obfy_key_stream_byte(key, j, matched->nonce_lo, matched->nonce_hi));

        obfy_secure_zero(key, sizeof(key));
        orig_il = info->ILCode;
        info->ILCode = plain_buf;
        rc = g_orig_compile_method(this_ptr, comp, info, flags, native_entry, native_size_of_code);
        info->ILCode = orig_il;
        obfy_secure_zero(plain_buf, (size_t)il_size);
    }

    if (heap_buf != NULL)
        free(heap_buf);
    return rc;
}

static int is_suspicious_prologue_posix(const uint8_t *p)
{
    if (p == NULL)
        return 1;
#if defined(__aarch64__)
    {
        uint32_t insn = (uint32_t)p[0] |
                        ((uint32_t)p[1] << 8) |
                        ((uint32_t)p[2] << 16) |
                        ((uint32_t)p[3] << 24);
        if ((insn & 0xFFE0001Fu) == 0xD4200000u)
            return 1;
        if ((insn & 0xFC000000u) == 0x14000000u)
            return 1;
        {
            uint32_t insn2 = (uint32_t)p[4] |
                             ((uint32_t)p[5] << 8) |
                             ((uint32_t)p[6] << 16) |
                             ((uint32_t)p[7] << 24);
            if ((insn & 0xFF000000u) == 0x58000000u && (insn2 & 0xFFFFFC1Fu) == 0xD61F0000u)
                return 1;
        }
    }
    return 0;
#else
    if (p[0] == 0xCCu || p[0] == 0xE9u || p[0] == 0xEBu)
        return 1;
    if (p[0] == 0xFFu && p[1] == 0x25u)
        return 1;
    if (p[0] == 0x48u && p[1] == 0xB8u && p[10] == 0xFFu && p[11] == 0xE0u)
        return 1;
    return 0;
#endif
}

#if defined(__linux__)
typedef struct ObfyClrJitSearch
{
    const char *suffix;
    char *out_path;
    size_t out_cap;
    int found;
} ObfyClrJitSearch;

static int find_clrjit_phdr_cb(struct dl_phdr_info *info, size_t size, void *data)
{
    ObfyClrJitSearch *search = (ObfyClrJitSearch *)data;
    (void)size;
    if (info == NULL || info->dlpi_name == NULL || info->dlpi_name[0] == '\0')
        return 0;
    if (ends_with_str(info->dlpi_name, search->suffix))
    {
        size_t len = strlen(info->dlpi_name);
        if (len + 1u <= search->out_cap)
        {
            memcpy(search->out_path, info->dlpi_name, len + 1u);
            search->found = 1;
            return 1;
        }
    }
    return 0;
}
#endif

static int find_clrjit_path(const char *suffix, char *out_path, size_t out_cap)
{
#if defined(__linux__)
    ObfyClrJitSearch search;
    search.suffix = suffix;
    search.out_path = out_path;
    search.out_cap = out_cap;
    search.found = 0;
    (void)dl_iterate_phdr(find_clrjit_phdr_cb, &search);
    return search.found;
#elif defined(__APPLE__)
    uint32_t count = _dyld_image_count();
    uint32_t i;
    for (i = 0u; i < count; i++)
    {
        const char *name = _dyld_get_image_name(i);
        if (name != NULL && ends_with_str(name, suffix))
        {
            size_t len = strlen(name);
            if (len + 1u <= out_cap)
            {
                memcpy(out_path, name, len + 1u);
                return 1;
            }
        }
    }
    return 0;
#else
    (void)suffix;
    (void)out_path;
    (void)out_cap;
    return 0;
#endif
}

static int install_jit_hook(get_function_pointer_fn get_fn, const char *type_name, uint32_t host_flags)
{
    static const uint8_t enc_warmup_name[16] = {
        0x68u, 0xD8u, 0x2Bu, 0x99u, 0x23u, 0x67u, 0xFAu, 0x47u,
        0xDAu, 0x36u, 0xB2u, 0x19u, 0x79u, 0xF3u, 0x44u, 0xB4u
    };
    static const uint8_t enc_get_jit[6] = {
        0xC0u, 0xB5u, 0x8Du, 0x68u, 0x22u, 0x00u
    };
#if defined(__APPLE__)
    static const uint8_t enc_clrjit_suffix[16] = {
        0x4Cu, 0xE4u, 0xC4u, 0xB0u, 0x94u, 0x70u, 0x33u, 0x0Cu,
        0xE2u, 0xC4u, 0xFBu, 0x9Eu, 0x66u, 0x28u, 0x00u, 0xECu
    };
    char clrjit_suffix[17];
#else
    static const uint8_t enc_clrjit_suffix[13] = {
        0x62u, 0x04u, 0xEAu, 0xFCu, 0xDAu, 0xB8u, 0x9Du, 0x60u,
        0x4Cu, 0x34u, 0x75u, 0x05u, 0xFEu
    };
    char clrjit_suffix[14];
#endif
    char warmup_name[17];
    char get_jit_name[7];
    char *clrjit_path = NULL;
    obfy_warmup_fn warmup = NULL;
    void *clrjit = NULL;
    obfy_get_jit_fn get_jit = NULL;
    void *jit = NULL;
    void **vtable = NULL;
    void *orig_ptr = NULL;
    obfy_compile_method_fn orig = NULL;
    obfy_compile_method_fn hook_fn = obfy_hook_compile_method;
    void *hook_ptr = NULL;
    Dl_info dli;
    long page_size_l;
    uintptr_t page_size;
    uintptr_t slot_addr;
    uintptr_t page_start;
    size_t prot_len;
    int32_t rc;
    int ok = 0;

    g_host_flags = host_flags;

    obfy_decode_astr(warmup_name, enc_warmup_name, sizeof(enc_warmup_name), 0x27u, 0x93u);
    rc = get_fn(type_name, warmup_name, UNMANAGEDCALLERSONLY_METHOD, NULL, NULL, (void **)&warmup);
    obfy_secure_zero(warmup_name, sizeof(warmup_name));
    if (rc != 0 || warmup == NULL)
        return 0;

    (void)warmup();

#if defined(__APPLE__)
    obfy_decode_astr(clrjit_suffix, enc_clrjit_suffix, sizeof(enc_clrjit_suffix), 0x63u, 0x25u);
#else
    obfy_decode_astr(clrjit_suffix, enc_clrjit_suffix, sizeof(enc_clrjit_suffix), 0x4Du, 0x1Bu);
#endif

    clrjit_path = (char *)calloc(OBFY_PATH_CAP, 1u);
    if (clrjit_path == NULL)
        goto done;

    if (!find_clrjit_path(clrjit_suffix, clrjit_path, OBFY_PATH_CAP))
        goto done;

    clrjit = dlopen(clrjit_path, RTLD_NOW | RTLD_NOLOAD);
    if (clrjit == NULL)
        goto done;

    obfy_decode_astr(get_jit_name, enc_get_jit, sizeof(enc_get_jit), 0xA7u, 0x29u);
    if (!load_symbol(clrjit, get_jit_name, &get_jit))
    {
        obfy_secure_zero(get_jit_name, sizeof(get_jit_name));
        goto done;
    }
    obfy_secure_zero(get_jit_name, sizeof(get_jit_name));

    if ((g_host_flags & OBFY_FLAG_ANTI_DEBUG) != 0u)
    {
        void *get_jit_ptr = NULL;
        memcpy(&get_jit_ptr, &get_jit, sizeof(get_jit_ptr));
        if (is_suspicious_prologue_posix((const uint8_t *)get_jit_ptr))
            goto done;
    }

    jit = get_jit();
    if (jit == NULL)
        goto done;

    vtable = *(void ***)jit;
    if (vtable == NULL)
        goto done;

    orig_ptr = vtable[0];
    memcpy(&hook_ptr, &hook_fn, sizeof(hook_ptr));
    if (orig_ptr == NULL || orig_ptr == hook_ptr)
        goto done;

    memset(&dli, 0, sizeof(dli));
    if (dladdr(orig_ptr, &dli) == 0 || dli.dli_fname == NULL || !ends_with_str(dli.dli_fname, clrjit_suffix))
        goto done;

    if ((g_host_flags & OBFY_FLAG_ANTI_DEBUG) != 0u &&
        is_suspicious_prologue_posix((const uint8_t *)orig_ptr))
    {
        goto done;
    }

    page_size_l = sysconf(_SC_PAGESIZE);
    if (page_size_l <= 0L)
        goto done;
    page_size = (uintptr_t)page_size_l;
    slot_addr = (uintptr_t)&vtable[0];
    page_start = slot_addr & ~(page_size - 1u);
    prot_len = (size_t)(((slot_addr + sizeof(void *) - page_start) + page_size - 1u) & ~(page_size - 1u));

    if (mprotect((void *)page_start, prot_len, PROT_READ | PROT_WRITE) != 0)
        goto done;

    memcpy(&orig, &vtable[0], sizeof(orig));
    if (orig == NULL || vtable[0] == hook_ptr)
    {
        (void)mprotect((void *)page_start, prot_len, PROT_READ);
        goto done;
    }

    g_jit_vtable = vtable;
    g_orig_compile_method = orig;
    g_hook_addr = hook_ptr;
    __atomic_thread_fence(__ATOMIC_SEQ_CST);
    g_hook_installed = 1;
    (void)__atomic_exchange_n(&vtable[0], hook_ptr, __ATOMIC_SEQ_CST);

    if (mprotect((void *)page_start, prot_len, PROT_READ) != 0)
        goto done;

    ok = 1;

done:
    if (clrjit != NULL)
        (void)dlclose(clrjit);
    free(clrjit_path);
    obfy_secure_zero(clrjit_suffix, sizeof(clrjit_suffix));
    return ok;
}

static int resolve_hostfxr_in_root_a(
    const char *root_dir,
    char *hostfxr_path,
    size_t hostfxr_cap,
    char *dotnet_root,
    size_t root_cap)
{
#if defined(__APPLE__)
    static const uint8_t enc_lib_name[16] = {
        0xFFu, 0xD3u, 0x83u, 0x60u, 0x40u, 0x25u, 0x09u, 0xC2u,
        0xB3u, 0x80u, 0x37u, 0x24u, 0x1Eu, 0xE2u, 0xDCu, 0xBEu
    };
    char lib_name[17];
#else
    static const uint8_t enc_lib_name[13] = {
        0xE3u, 0xC5u, 0xABu, 0x8Eu, 0x6Cu, 0x53u, 0x49u, 0x3Cu,
        0x0Fu, 0xE6u, 0x9Fu, 0xBDu, 0x84u
    };
    char lib_name[14];
#endif
    static const uint8_t enc_host_seg[4] = {
        0xDFu, 0x8Fu, 0x7Au, 0x46u
    };
    static const uint8_t enc_fxr_seg[3] = {
        0xAFu, 0x86u, 0x41u
    };
    char host_seg[5];
    char fxr_seg[4];
    int ok = 0;

    if (root_dir == NULL || root_dir[0] == '\0')
        return 0;

#if defined(__APPLE__)
    obfy_decode_astr(lib_name, enc_lib_name, sizeof(enc_lib_name), 0x93u, 0x27u);
#else
    obfy_decode_astr(lib_name, enc_lib_name, sizeof(enc_lib_name), 0x8Fu, 0x1Du);
#endif
    obfy_decode_astr(host_seg, enc_host_seg, sizeof(enc_host_seg), 0xB7u, 0x29u);
    obfy_decode_astr(fxr_seg, enc_fxr_seg, sizeof(enc_fxr_seg), 0xC9u, 0x35u);

    if (find_highest_fxr_a(root_dir, host_seg, fxr_seg, lib_name, hostfxr_path, hostfxr_cap) &&
        copy_trimmed_dir_a(dotnet_root, root_cap, root_dir))
    {
        ok = 1;
        goto done;
    }

    if (copy_trimmed_dir_a(dotnet_root, root_cap, root_dir) &&
        copy_trimmed_dir_a(hostfxr_path, hostfxr_cap, dotnet_root) &&
        path_append_a(hostfxr_path, hostfxr_cap, lib_name) &&
        is_regular_file_a(hostfxr_path))
    {
        ok = 1;
        goto done;
    }

done:
    obfy_secure_zero(lib_name, sizeof(lib_name));
    obfy_secure_zero(host_seg, sizeof(host_seg));
    obfy_secure_zero(fxr_seg, sizeof(fxr_seg));
    if (!ok)
    {
        hostfxr_path[0] = '\0';
        dotnet_root[0] = '\0';
    }
    return ok;
}

static int ensure_dir_exists_a(const char *path, mode_t mode)
{
    struct stat st;
    if (mkdir(path, mode) == 0)
        return 1;
    if (errno == EEXIST && stat(path, &st) == 0 && S_ISDIR(st.st_mode))
        return 1;
    return 0;
}

static int ensure_parent_dirs_a(const char *root_dir, const char *full_file_path)
{
    size_t root_len = strlen(root_dir);
    size_t full_len = strlen(full_file_path);
    char *buf;
    size_t i;
    int ok = 1;

    if (full_len <= root_len)
        return 0;

    buf = (char *)malloc(full_len + 1u);
    if (buf == NULL)
        return 0;
    memcpy(buf, full_file_path, full_len + 1u);

    for (i = root_len + 1u; i < full_len; i++)
    {
        if (buf[i] == '/')
        {
            buf[i] = '\0';
            if (!ensure_dir_exists_a(buf, 0755))
            {
                ok = 0;
                break;
            }
            buf[i] = '/';
        }
    }

    free(buf);
    return ok;
}

static void delete_dir_recursive_a(const char *dir)
{
    DIR *d;
    struct dirent *ent;
    char *child;

    if (dir == NULL || dir[0] == '\0')
        return;

    child = (char *)calloc(OBFY_PATH_CAP, 1u);
    if (child == NULL)
        return;

    d = opendir(dir);
    if (d != NULL)
    {
        while ((ent = readdir(d)) != NULL)
        {
            struct stat st;
            if (strcmp(ent->d_name, ".") == 0 || strcmp(ent->d_name, "..") == 0)
                continue;
            if (copy_trimmed_dir_a(child, OBFY_PATH_CAP, dir) &&
                path_append_a(child, OBFY_PATH_CAP, ent->d_name))
            {
                if (lstat(child, &st) == 0 && S_ISDIR(st.st_mode))
                    delete_dir_recursive_a(child);
                else
                    (void)unlink(child);
            }
        }
        closedir(d);
    }

    free(child);
    (void)rmdir(dir);
}

static int write_exact_file_a(const char *path, const uint8_t *data, size_t len, mode_t mode)
{
    int fd = open(path, O_WRONLY | O_CREAT | O_EXCL | O_CLOEXEC, mode);
    size_t done = 0u;
    int ok = 1;

    if (fd < 0)
        return 0;

    while (done < len)
    {
        ssize_t n;
        do
        {
            n = write(fd, data + done, len - done);
        } while (n < 0 && errno == EINTR);
        if (n <= 0)
        {
            ok = 0;
            break;
        }
        done += (size_t)n;
    }

    if (close(fd) != 0)
        ok = 0;
    return ok;
}

static int check_bundle_ready_a(const char *cache_dir, const char expected_hex[65])
{
    char *ready_path = NULL;
    char *probe_fxr = NULL;
    char *probe_root = NULL;
    int fd = -1;
    struct stat st;
    uint8_t buf[64];
    int ok = 0;

    ready_path = (char *)calloc(OBFY_PATH_CAP, 1u);
    probe_fxr = (char *)calloc(OBFY_PATH_CAP, 1u);
    probe_root = (char *)calloc(OBFY_PATH_CAP, 1u);
    if (!ready_path || !probe_fxr || !probe_root)
        goto done;

    if (!copy_trimmed_dir_a(ready_path, OBFY_PATH_CAP, cache_dir) ||
        !path_append_a(ready_path, OBFY_PATH_CAP, ".ready"))
    {
        goto done;
    }

    fd = open(ready_path, O_RDONLY | O_CLOEXEC | O_NOFOLLOW);
    if (fd < 0)
        goto done;

    if (fstat(fd, &st) != 0 || !S_ISREG(st.st_mode) || st.st_size != 64 ||
        !posix_read_range(&fd, 0ULL, buf, 64u))
    {
        goto done;
    }

    if (!obfy_ct_equal(buf, (const uint8_t *)expected_hex, 64u))
        goto done;

    if (!resolve_hostfxr_in_root_a(cache_dir, probe_fxr, OBFY_PATH_CAP, probe_root, OBFY_PATH_CAP))
        goto done;

    ok = 1;

done:
    if (fd >= 0)
        close(fd);
    free(ready_path);
    free(probe_fxr);
    free(probe_root);
    return ok;
}

static int resolve_bundle_cache_dir_a(const char hex16[17], char *out_dir, size_t out_cap)
{
    const char *xdg = getenv("XDG_CACHE_HOME");
    const char *home = getenv("HOME");

    if (xdg != NULL && xdg[0] != '\0')
    {
        if (!copy_trimmed_dir_a(out_dir, out_cap, xdg) ||
            !ensure_dir_exists_a(out_dir, 0700) ||
            !path_append_a(out_dir, out_cap, ".dotnet-rt") ||
            !ensure_dir_exists_a(out_dir, 0700) ||
            !path_append_a(out_dir, out_cap, "rt") ||
            !ensure_dir_exists_a(out_dir, 0700) ||
            !path_append_a(out_dir, out_cap, hex16))
        {
            out_dir[0] = '\0';
            return 0;
        }
        return 1;
    }

    if (home != NULL && home[0] != '\0')
    {
        if (!copy_trimmed_dir_a(out_dir, out_cap, home) ||
            !path_append_a(out_dir, out_cap, ".cache") ||
            !ensure_dir_exists_a(out_dir, 0700) ||
            !path_append_a(out_dir, out_cap, ".dotnet-rt") ||
            !ensure_dir_exists_a(out_dir, 0700) ||
            !path_append_a(out_dir, out_cap, "rt") ||
            !ensure_dir_exists_a(out_dir, 0700) ||
            !path_append_a(out_dir, out_cap, hex16))
        {
            out_dir[0] = '\0';
            return 0;
        }
        return 1;
    }

    {
        struct stat st;
        int n = snprintf(out_dir, out_cap, "/tmp/dotnet-rt-%lu", (unsigned long)getuid());
        if (n <= 0 || (size_t)n >= out_cap)
        {
            out_dir[0] = '\0';
            return 0;
        }
        if (!ensure_dir_exists_a(out_dir, 0700) ||
            lstat(out_dir, &st) != 0 ||
            !S_ISDIR(st.st_mode) ||
            st.st_uid != getuid())
        {
            out_dir[0] = '\0';
            return 0;
        }
        if (!path_append_a(out_dir, out_cap, hex16))
        {
            out_dir[0] = '\0';
            return 0;
        }
        return 1;
    }
}

static int extract_single_file_bundle_a(
    int self_fd,
    uint64_t bundle_offset,
    const ObfyBundleRefHeader *ref,
    char *out_cache_dir,
    size_t out_cap)
{
    char hex_full[OBFY_HASH_SIZE * 2u + 1u];
    char hex16[17];
    char *cache_dir = NULL;
    char *tmp_dir = NULL;
    char *file_path = NULL;
    char *ready_path = NULL;
    uint8_t *scratch = NULL;
    uint8_t *comp_buf = NULL;
    uint8_t *uncomp_buf = NULL;
    ObfySha256Ctx sha;
    uint8_t actual_sha256[OBFY_HASH_SIZE];
    ObfyBundleArchiveHeader ahdr;
    uint8_t rnd_bytes[4];
    uint32_t rnd_val = 0u;
    uint64_t pos;
    uint64_t remaining;
    uint32_t i;
    int written;
    int tmp_created = 0;
    int ok = 0;

    obfy_hex_encode_lower(ref->bundle_sha256, OBFY_HASH_SIZE, hex_full);
    memcpy(hex16, hex_full, 16u);
    hex16[16] = '\0';

    cache_dir = (char *)calloc(OBFY_PATH_CAP, 1u);
    tmp_dir = (char *)calloc(OBFY_PATH_CAP, 1u);
    file_path = (char *)calloc(OBFY_PATH_CAP, 1u);
    ready_path = (char *)calloc(OBFY_PATH_CAP, 1u);
    if (!cache_dir || !tmp_dir || !file_path || !ready_path)
        goto cleanup;

    if (!resolve_bundle_cache_dir_a(hex16, cache_dir, OBFY_PATH_CAP))
        goto cleanup;

    /* Fast path: cache directory already extracted and verified. */
    if (check_bundle_ready_a(cache_dir, hex_full))
    {
        if (copy_trimmed_dir_a(out_cache_dir, out_cap, cache_dir))
            ok = 1;
        goto cleanup;
    }

    /* Stream-verify SHA-256 of the entire trailing bundle before touching the filesystem. */
    scratch = (uint8_t *)malloc(OBFY_HASH_CHUNK_SIZE);
    if (scratch == NULL)
        goto cleanup;

    obfy_sha256_init(&sha);
    pos = bundle_offset;
    remaining = ref->bundle_length;
    while (remaining > 0ULL)
    {
        size_t chunk = remaining > (uint64_t)OBFY_HASH_CHUNK_SIZE ? OBFY_HASH_CHUNK_SIZE : (size_t)remaining;
        if (!posix_read_range(&self_fd, pos, scratch, chunk))
        {
            obfy_secure_zero(&sha, sizeof(sha));
            goto cleanup;
        }
        obfy_sha256_update(&sha, scratch, chunk);
        pos += (uint64_t)chunk;
        remaining -= (uint64_t)chunk;
    }
    obfy_sha256_final(&sha, actual_sha256);
    if (!obfy_ct_equal(actual_sha256, ref->bundle_sha256, OBFY_HASH_SIZE))
    {
        obfy_secure_zero(actual_sha256, sizeof(actual_sha256));
        goto cleanup;
    }
    obfy_secure_zero(actual_sha256, sizeof(actual_sha256));

    pos = bundle_offset;
    if (!posix_read_range(&self_fd, pos, &ahdr, sizeof(ahdr)))
        goto cleanup;
    pos += (uint64_t)sizeof(ahdr);

    if (!obfy_bundle_archive_magic_valid(ahdr.magic) ||
        ahdr.version != OBFY_BUNDLE_ARCHIVE_VERSION ||
        ahdr.flags != 0u ||
        ahdr.file_count == 0u ||
        ahdr.file_count > 65536u)
    {
        goto cleanup;
    }

    if (!read_urandom(rnd_bytes, sizeof(rnd_bytes)))
        goto cleanup;
    rnd_val = (uint32_t)rnd_bytes[0] |
              ((uint32_t)rnd_bytes[1] << 8) |
              ((uint32_t)rnd_bytes[2] << 16) |
              ((uint32_t)rnd_bytes[3] << 24);

    written = snprintf(
        tmp_dir,
        OBFY_PATH_CAP,
        "%s.tmp.%lu.%08x",
        cache_dir,
        (unsigned long)getpid(),
        (unsigned int)rnd_val);
    if (written <= 0 || (size_t)written >= OBFY_PATH_CAP)
        goto cleanup;

    if (mkdir(tmp_dir, 0700) != 0)
        goto cleanup;
    tmp_created = 1;

    remaining = ref->bundle_length - (uint64_t)sizeof(ahdr);
    for (i = 0u; i < ahdr.file_count; i++)
    {
        ObfyBundleEntryHeader ehdr;
        char rel_utf8[OBFY_BUNDLE_MAX_PATH + 1u];
        mode_t file_mode;

        if (remaining < (uint64_t)sizeof(ehdr) ||
            !posix_read_range(&self_fd, pos, &ehdr, sizeof(ehdr)))
        {
            goto cleanup;
        }
        pos += (uint64_t)sizeof(ehdr);
        remaining -= (uint64_t)sizeof(ehdr);

        if (ehdr.path_len == 0u ||
            ehdr.path_len > OBFY_BUNDLE_MAX_PATH ||
            (ehdr.method != OBFY_BUNDLE_METHOD_STORED && ehdr.method != OBFY_BUNDLE_METHOD_DEFLATE) ||
            ehdr.uncompressed_size > 256u * 1024u * 1024u ||
            (uint64_t)ehdr.path_len > remaining ||
            (uint64_t)ehdr.compressed_size > remaining - (uint64_t)ehdr.path_len)
        {
            goto cleanup;
        }

        if (ehdr.method == OBFY_BUNDLE_METHOD_STORED && ehdr.compressed_size != ehdr.uncompressed_size)
            goto cleanup;

        if (!posix_read_range(&self_fd, pos, rel_utf8, (size_t)ehdr.path_len))
            goto cleanup;
        pos += (uint64_t)ehdr.path_len;
        remaining -= (uint64_t)ehdr.path_len;
        rel_utf8[ehdr.path_len] = '\0';

        if (!obfy_bundle_path_is_safe(rel_utf8, (size_t)ehdr.path_len))
            goto cleanup;

        if (!copy_trimmed_dir_a(file_path, OBFY_PATH_CAP, tmp_dir) ||
            !path_append_a(file_path, OBFY_PATH_CAP, rel_utf8) ||
            !ensure_parent_dirs_a(tmp_dir, file_path))
        {
            goto cleanup;
        }

        if (ehdr.compressed_size > 0u)
        {
            comp_buf = (uint8_t *)malloc((size_t)ehdr.compressed_size);
            if (comp_buf == NULL || !posix_read_range(&self_fd, pos, comp_buf, (size_t)ehdr.compressed_size))
                goto cleanup;
            pos += (uint64_t)ehdr.compressed_size;
            remaining -= (uint64_t)ehdr.compressed_size;
        }

        file_mode = (ehdr.mode & 1u) != 0u ? (mode_t)0755 : (mode_t)0644;
        if (ehdr.method == OBFY_BUNDLE_METHOD_DEFLATE)
        {
            if (ehdr.uncompressed_size > 0u)
            {
                uncomp_buf = (uint8_t *)malloc((size_t)ehdr.uncompressed_size);
                if (uncomp_buf == NULL)
                    goto cleanup;
            }
            if (!obfy_deflate_inflate(
                    comp_buf,
                    (size_t)ehdr.compressed_size,
                    uncomp_buf,
                    (size_t)ehdr.uncompressed_size))
            {
                goto cleanup;
            }
            if (!write_exact_file_a(file_path, uncomp_buf, (size_t)ehdr.uncompressed_size, file_mode))
                goto cleanup;
            free(uncomp_buf);
            uncomp_buf = NULL;
        }
        else
        {
            if (!write_exact_file_a(file_path, comp_buf, (size_t)ehdr.uncompressed_size, file_mode))
                goto cleanup;
        }

        free(comp_buf);
        comp_buf = NULL;
    }

    if (remaining != 0ULL)
        goto cleanup;

    if (!copy_trimmed_dir_a(ready_path, OBFY_PATH_CAP, tmp_dir) ||
        !path_append_a(ready_path, OBFY_PATH_CAP, ".ready") ||
        !write_exact_file_a(ready_path, (const uint8_t *)hex_full, 64u, 0644))
    {
        goto cleanup;
    }

    if (rename(tmp_dir, cache_dir) == 0)
    {
        tmp_created = 0;
    }
    else
    {
        /* Concurrent launch race: if another process finished populating cache_dir, reuse it. */
        if (!check_bundle_ready_a(cache_dir, hex_full))
            goto cleanup;
        delete_dir_recursive_a(tmp_dir);
        tmp_created = 0;
    }

    if (!check_bundle_ready_a(cache_dir, hex_full))
        goto cleanup;

    if (copy_trimmed_dir_a(out_cache_dir, out_cap, cache_dir))
        ok = 1;

cleanup:
    free(comp_buf);
    free(uncomp_buf);
    if (scratch != NULL)
    {
        obfy_secure_zero(scratch, OBFY_HASH_CHUNK_SIZE);
        free(scratch);
    }
    if (tmp_created)
        delete_dir_recursive_a(tmp_dir);
    free(cache_dir);
    free(tmp_dir);
    free(file_path);
    free(ready_path);
    return ok;
}

static int load_and_run(
    int argc,
    char **argv,
    uint8_t *plain,
    int32_t plain_len,
    const uint8_t expected_cfg_sha256[OBFY_HASH_SIZE],
    uint32_t flags,
    uint8_t host_digest[OBFY_HASH_SIZE],
    const char *bundle_root)
{
    char *hostfxr_path = NULL;
    char *host_path = NULL;
    char *app_base = NULL;
    char *cfg = NULL;
    char *dotnet_root = NULL;
    size_t path_size = OBFY_PATH_CAP;
    void *hostfxr = NULL;
    hostfxr_initialize_for_runtime_config_fn init_fn = NULL;
    hostfxr_get_runtime_delegate_fn get_delegate_fn = NULL;
    hostfxr_close_fn close_fn = NULL;
    hostfxr_set_runtime_property_value_fn set_prop_fn = NULL;
    struct hostfxr_initialize_parameters params;
    int cfg_lock_fd = -1;
    uint8_t actual_cfg_sha256[OBFY_HASH_SIZE];
    struct stat st;
    hostfxr_handle ctx = NULL;
    load_assembly_bytes_fn load_bytes = NULL;
    get_function_pointer_fn get_fn = NULL;
    uint8_t bs_key[OBFY_KEY_SIZE];
    uint8_t *bs_plain = NULL;
    size_t k;
    int bs_ok;
    int load_rc;
    obfy_set_args_fn set_args = NULL;
    obfy_run_fn run = NULL;
    uint8_t *pe_ptr = plain;
    int32_t pe_len = plain_len;
    int32_t rc;
    int32_t result;
    int exit_code = 1;

    static const uint8_t enc_type_name[50] = {
        0x0Eu, 0x1Au, 0xC9u, 0x9Fu, 0x33u, 0x06u, 0xFEu, 0xACu, 0x8Du, 0x59u,
        0x0Au, 0xFBu, 0xFBu, 0x5Cu, 0x22u, 0x19u, 0xDAu, 0x8Du, 0x7Bu, 0x14u,
        0xE2u, 0xABu, 0x8Fu, 0x41u, 0x1Du, 0xD2u, 0xB6u, 0x7Eu, 0x69u, 0x5Cu,
        0xFCu, 0x88u, 0x47u, 0x21u, 0xA1u, 0x96u, 0x9Cu, 0x57u, 0x00u, 0xC7u,
        0xBDu, 0x52u, 0x28u, 0x11u, 0xC1u, 0x9Fu, 0x57u, 0x28u, 0xF0u, 0xB8u
    };
    static const uint8_t enc_set_args_name[17] = {
        0x15u, 0xEBu, 0xDEu, 0x9Eu, 0x46u, 0x24u, 0x17u, 0xC8u, 0xB7u,
        0x65u, 0x63u, 0x3Au, 0xFAu, 0xFCu, 0x9Eu, 0x7Cu, 0x39u
    };
    static const uint8_t enc_method_name[13] = {
        0xDCu, 0xCEu, 0xA3u, 0xA7u, 0xA7u, 0x71u, 0x4Au, 0x29u, 0x3Eu, 0x10u,
        0xDFu, 0xD3u, 0xD1u
    };
    static const uint8_t enc_set_native_vm_name[21] = {
        0xE8u, 0xAEu, 0x97u, 0x6Fu, 0x6Bu, 0x01u, 0xE6u, 0xC1u, 0xAAu, 0x90u,
        0x4Au, 0x5Bu, 0x17u, 0xC6u, 0xCCu, 0xA6u, 0x9Eu, 0x6Au, 0x24u, 0x30u,
        0xE6u
    };
    char type_name[51];
    char set_args_name[18];
    char method_name[14];
    char set_native_vm_name[22];

    sanitize_environment(flags);

    if ((flags & OBFY_FLAG_NATIVE_VM) != 0u)
    {
        uint8_t *after_vm = NULL;
        uint32_t after_vm_len = 0u;
        if (pe_len <= 0 || !obfy_vm_parse_and_load(pe_ptr, (uint32_t)pe_len, flags, &after_vm, &after_vm_len))
        {
            invalid_payload();
            goto cleanup;
        }
        pe_ptr = after_vm;
        pe_len = (int32_t)after_vm_len;
    }

    if ((flags & OBFY_FLAG_JIT_HOOK) != 0u &&
        !parse_jit_table(pe_ptr, pe_len, &pe_ptr, &pe_len))
    {
        invalid_payload();
        goto cleanup;
    }

    hostfxr_path = (char *)calloc(OBFY_PATH_CAP, 1u);
    host_path = (char *)calloc(OBFY_PATH_CAP, 1u);
    app_base = (char *)calloc(OBFY_PATH_CAP, 1u);
    cfg = (char *)calloc(OBFY_PATH_CAP, 1u);
    dotnet_root = (char *)calloc(OBFY_PATH_CAP, 1u);
    if (!hostfxr_path || !host_path || !app_base || !cfg || !dotnet_root)
    {
        host_failed("Packed host failed: out of memory.");
        goto cleanup;
    }

    if (!get_self_path(host_path, OBFY_PATH_CAP) ||
        !exe_directory(host_path, app_base, OBFY_PATH_CAP) ||
        !runtimeconfig_path(host_path, cfg, OBFY_PATH_CAP))
    {
        host_failed("Packed host failed: could not resolve sibling .runtimeconfig.json.");
        goto cleanup;
    }

    if (stat(cfg, &st) != 0 || !S_ISREG(st.st_mode))
    {
        host_failed("Packed host failed: sibling .runtimeconfig.json is missing. Copy it next to the binary.");
        goto cleanup;
    }

    if ((flags & OBFY_FLAG_VERIFY_RUNTIMECONFIG) != 0u)
    {
        if (!compute_file_sha256_fd(cfg, actual_cfg_sha256, &cfg_lock_fd))
        {
            host_failed("Packed host failed: could not verify sibling .runtimeconfig.json.");
            goto cleanup;
        }
        if (!obfy_ct_equal(actual_cfg_sha256, expected_cfg_sha256, OBFY_HASH_SIZE))
        {
            obfy_secure_zero(actual_cfg_sha256, sizeof(actual_cfg_sha256));
            host_failed("Packed host failed: sibling .runtimeconfig.json integrity check failed.");
            goto cleanup;
        }
        obfy_secure_zero(actual_cfg_sha256, sizeof(actual_cfg_sha256));
    }

    if ((flags & OBFY_FLAG_SINGLE_FILE_BUNDLE) != 0u)
    {
        static const uint8_t enc_dotnet_root_env[11] = {
            0x03u, 0x2Du, 0x29u, 0xD6u, 0xF6u, 0x9Au, 0xB6u, 0x56u, 0x50u, 0x75u, 0x01u
        };
        char dotnet_root_env[12];
        if (bundle_root == NULL ||
            bundle_root[0] == '\0' ||
            !resolve_hostfxr_in_root_a(bundle_root, hostfxr_path, OBFY_PATH_CAP, dotnet_root, OBFY_PATH_CAP))
        {
            host_failed("Packed host failed: bundled runtime not found.");
            goto cleanup;
        }
        obfy_decode_astr(dotnet_root_env, enc_dotnet_root_env, sizeof(enc_dotnet_root_env), 0x47u, 0x1Bu);
        (void)setenv(dotnet_root_env, dotnet_root, 1);
        obfy_secure_zero(dotnet_root_env, sizeof(dotnet_root_env));
    }
    else if ((flags & OBFY_FLAG_SELF_CONTAINED) != 0u)
    {
        if (!resolve_self_contained_hostfxr(app_base, hostfxr_path, OBFY_PATH_CAP, dotnet_root, OBFY_PATH_CAP))
        {
            host_failed("Packed host failed: bundled runtime not found.");
            goto cleanup;
        }
    }
    else if (get_hostfxr_path(hostfxr_path, &path_size, NULL) != 0)
    {
        host_failed("Packed host failed: runtime not found.");
        goto cleanup;
    }

    hostfxr = dlopen(hostfxr_path, RTLD_LAZY | RTLD_LOCAL);
    if (hostfxr == NULL)
    {
        host_failed("Packed host failed: runtime not found.");
        goto cleanup;
    }

    if (!load_symbol(hostfxr, "hostfxr_initialize_for_runtime_config", &init_fn) ||
        !load_symbol(hostfxr, "hostfxr_get_runtime_delegate", &get_delegate_fn) ||
        !load_symbol(hostfxr, "hostfxr_close", &close_fn) ||
        !load_symbol(hostfxr, "hostfxr_set_runtime_property_value", &set_prop_fn))
    {
        host_failed("Packed host failed: runtime not found.");
        goto cleanup;
    }

    params.size = sizeof(params);
    params.host_path = host_path;
    params.dotnet_root = (flags & OBFY_FLAG_SELF_CONTAINED) != 0u ? dotnet_root : NULL;

    rc = init_fn(cfg, &params, &ctx);
    if (cfg_lock_fd >= 0)
    {
        close(cfg_lock_fd);
        cfg_lock_fd = -1;
    }
    if (rc < 0 || ctx == NULL)
    {
        host_failed_rc(
            "Packed host failed: could not initialize runtime (hostfxr rc=%d). Install Microsoft.NETCore.App.",
            rc);
        goto cleanup;
    }

    if (set_prop_fn(ctx, "APP_CONTEXT_BASE_DIRECTORY", app_base) != 0)
    {
        host_failed("Packed host failed: could not set APP_CONTEXT_BASE_DIRECTORY.");
        goto cleanup;
    }

    free_path_buffers(&hostfxr_path, &host_path, &app_base, &cfg, &dotnet_root);

    if (get_delegate_fn(ctx, hdt_load_assembly_bytes, (void **)&load_bytes) != 0 ||
        get_delegate_fn(ctx, hdt_get_function_pointer, (void **)&get_fn) != 0 ||
        load_bytes == NULL || get_fn == NULL)
    {
        host_failed("Packed host failed: could not obtain hostfxr delegates.");
        goto cleanup;
    }

    for (k = 0u; k < OBFY_KEY_SIZE; k++)
    {
        bs_key[k] = (uint8_t)(OBFY_BS_SHARE_A[k] ^
                              OBFY_BS_SHARE_B[k] ^
                              OBFY_BS_NONCE[k % OBFY_NONCE_SIZE] ^
                              (uint8_t)((k * 53u + 0xA7u) & 0xFFu));
    }

    bs_plain = (uint8_t *)malloc((size_t)OBFY_BS_CIPHER_LEN);
    if (bs_plain == NULL)
    {
        obfy_secure_zero(bs_key, sizeof(bs_key));
        host_failed("Packed host failed: out of memory.");
        goto cleanup;
    }

    bs_ok = obfy_aes256_gcm_decrypt(
        bs_key,
        OBFY_BS_NONCE,
        OBFY_BS_NONCE,
        OBFY_NONCE_SIZE,
        OBFY_BS_TAG,
        OBFY_BS_CIPHER,
        (size_t)OBFY_BS_CIPHER_LEN,
        bs_plain);
    obfy_secure_zero(bs_key, sizeof(bs_key));
    if (!bs_ok)
    {
        host_failed("Packed host failed: bootstrap missing.");
        goto cleanup;
    }

    load_rc = load_bytes(bs_plain, (size_t)OBFY_BS_CIPHER_LEN, NULL, 0, NULL, NULL);
    obfy_secure_zero(bs_plain, (size_t)OBFY_BS_CIPHER_LEN);
    free(bs_plain);
    bs_plain = NULL;
    if (load_rc != 0)
    {
        host_failed("Packed host failed: bootstrap missing.");
        goto cleanup;
    }

    obfy_decode_astr(type_name, enc_type_name, sizeof(enc_type_name), 0x41u, 0x37u);
    obfy_decode_astr(set_args_name, enc_set_args_name, sizeof(enc_set_args_name), 0x5Au, 0x2Fu);
    rc = get_fn(
        type_name,
        set_args_name,
        UNMANAGEDCALLERSONLY_METHOD,
        NULL,
        NULL,
        (void **)&set_args);
    obfy_secure_zero(set_args_name, sizeof(set_args_name));
    if (rc != 0 || set_args == NULL)
    {
        obfy_secure_zero(type_name, sizeof(type_name));
        host_failed("Packed host failed: bootstrap missing.");
        goto cleanup;
    }

    obfy_decode_astr(method_name, enc_method_name, sizeof(enc_method_name), 0x93u, 0x19u);
    rc = get_fn(
        type_name,
        method_name,
        UNMANAGEDCALLERSONLY_METHOD,
        NULL,
        NULL,
        (void **)&run);
    obfy_secure_zero(method_name, sizeof(method_name));
    if (rc != 0 || run == NULL)
    {
        obfy_secure_zero(type_name, sizeof(type_name));
        host_failed("Packed host failed: bootstrap missing.");
        goto cleanup;
    }

    if ((flags & OBFY_FLAG_JIT_HOOK) != 0u &&
        g_jit_entry_count > 0u &&
        !install_jit_hook(get_fn, type_name, flags))
    {
        obfy_secure_zero(type_name, sizeof(type_name));
        host_failed("Packed host failed: could not initialize runtime.");
        goto cleanup;
    }
    if ((flags & OBFY_FLAG_NATIVE_VM) != 0u && obfy_vm_is_loaded())
    {
        obfy_set_native_vm_fn set_vm_fn = NULL;
        obfy_vm_exec_fn vm_exec_fn = obfy_vm_execute;
        void *vm_exec_ptr = NULL;
        obfy_decode_astr(set_native_vm_name, enc_set_native_vm_name, sizeof(enc_set_native_vm_name), 0xA7u, 0x25u);
        rc = get_fn(
            type_name,
            set_native_vm_name,
            UNMANAGEDCALLERSONLY_METHOD,
            NULL,
            NULL,
            (void **)&set_vm_fn);
        obfy_secure_zero(set_native_vm_name, sizeof(set_native_vm_name));
        if (rc != 0 || set_vm_fn == NULL)
        {
            obfy_secure_zero(type_name, sizeof(type_name));
            host_failed("Packed host failed: bootstrap missing.");
            goto cleanup;
        }
        memcpy(&vm_exec_ptr, &vm_exec_fn, sizeof(vm_exec_ptr));
        set_vm_fn(vm_exec_ptr);
    }
    obfy_secure_zero(type_name, sizeof(type_name));

    set_args(argc, argv);
    result = (int32_t)run(pe_ptr, (int)pe_len, host_digest, (int)OBFY_HASH_SIZE);
    obfy_secure_zero(plain, (size_t)plain_len);
    exit_code = (int)result;

cleanup:
    obfy_vm_unload();
    cleanup_jit_hook();
    if (bs_plain != NULL)
    {
        obfy_secure_zero(bs_plain, (size_t)OBFY_BS_CIPHER_LEN);
        free(bs_plain);
    }
    if (cfg_lock_fd >= 0)
        close(cfg_lock_fd);
    free_path_buffers(&hostfxr_path, &host_path, &app_base, &cfg, &dotnet_root);
    if (ctx != NULL && close_fn != NULL)
        close_fn(ctx);
    if (ctx == NULL && hostfxr != NULL)
        dlclose(hostfxr);
    return exit_code;
}

int main(int argc, char **argv)
{
    char *exe_path = NULL;
    int fd = -1;
    struct stat st;
    uint64_t size;
    uint64_t overlay_offset;
    ObfyOverlayHeader hdr;
    uint32_t payload_len = 0u;
    uint32_t saved_flags = 0u;
    uint8_t key[OBFY_KEY_SIZE];
    uint8_t nonce[OBFY_NONCE_SIZE];
    uint8_t tag[OBFY_TAG_SIZE];
    uint8_t aad[OBFY_MAX_AAD_SIZE];
    size_t aad_len = OBFY_AAD_SIZE;
    uint32_t extra_hdr_size = 0u;
    uint8_t binding_hash[OBFY_HASH_SIZE];
    uint8_t expected_cfg_sha256[OBFY_HASH_SIZE];
    size_t i;
    uint8_t *cipher = NULL;
    uint8_t *plain = NULL;
    int decrypted;
    int binding_ok = 0;
    int rc;

    exe_path = (char *)calloc(OBFY_PATH_CAP, 1u);
    if (exe_path == NULL)
        return invalid_payload();

    if (!get_self_path(exe_path, OBFY_PATH_CAP))
    {
        free(exe_path);
        return invalid_payload();
    }

    fd = open(exe_path, O_RDONLY | O_CLOEXEC);
    free(exe_path);
    exe_path = NULL;
    if (fd < 0)
        return invalid_payload();

    if (fstat(fd, &st) != 0 || !S_ISREG(st.st_mode) || st.st_size < 0)
    {
        close(fd);
        return invalid_payload();
    }
    size = (uint64_t)st.st_size;

    overlay_offset = ObfyOverlayOffset;
    if (obfy_overlay_is_unpatched(overlay_offset) ||
        overlay_offset > (uint64_t)INT64_MAX ||
        overlay_offset > size ||
        size - overlay_offset < OBFY_HEADER_SIZE)
    {
        close(fd);
        return invalid_payload();
    }

    if (!posix_read_range(&fd, overlay_offset, &hdr, sizeof(hdr)))
    {
        obfy_secure_zero(&hdr, sizeof(hdr));
        close(fd);
        return invalid_payload();
    }

    if (!obfy_validate_overlay_header(&hdr, size, overlay_offset))
    {
        obfy_secure_zero(&hdr, sizeof(hdr));
        close(fd);
        return invalid_payload();
    }

    saved_flags = hdr.flags;
    if ((saved_flags & OBFY_FLAG_ANTI_DEBUG) != 0u && !run_native_anti_debug())
    {
        obfy_secure_zero(&hdr, sizeof(hdr));
        close(fd);
        return invalid_payload();
    }

    if ((saved_flags & OBFY_FLAG_POLY_KDF) != 0u)
    {
        extra_hdr_size = OBFY_POLY_KDF_SIZE;
        aad_len = OBFY_AAD_SIZE + OBFY_POLY_KDF_SIZE;
        if (!posix_read_range(&fd, overlay_offset + OBFY_HEADER_SIZE, aad + OBFY_AAD_SIZE, OBFY_POLY_KDF_SIZE))
        {
            obfy_secure_zero(aad, sizeof(aad));
            obfy_secure_zero(&hdr, sizeof(hdr));
            close(fd);
            return invalid_payload();
        }
    }

    payload_len = hdr.payload_length;
    cipher = (uint8_t *)malloc((size_t)payload_len);
    if (cipher == NULL)
    {
        obfy_secure_zero(aad, sizeof(aad));
        obfy_secure_zero(&hdr, sizeof(hdr));
        close(fd);
        return invalid_payload();
    }

    if (!posix_read_range(&fd, overlay_offset + OBFY_HEADER_SIZE + (uint64_t)extra_hdr_size, cipher, (size_t)payload_len))
    {
        obfy_secure_zero(aad, sizeof(aad));
        obfy_secure_zero(cipher, (size_t)payload_len);
        free(cipher);
        obfy_secure_zero(&hdr, sizeof(hdr));
        close(fd);
        return invalid_payload();
    }

#if defined(__linux__)
    binding_ok = obfy_compute_elf64_binding_hash(posix_read_range, &fd, overlay_offset, binding_hash);
#elif defined(__APPLE__)
    binding_ok = obfy_compute_macho64_binding_hash(posix_read_range, &fd, overlay_offset, binding_hash);
#endif
    if ((saved_flags & OBFY_FLAG_SINGLE_FILE_BUNDLE) == 0u)
    {
        close(fd);
        fd = -1;
    }

    if (!binding_ok)
    {
        if (fd >= 0)
            close(fd);
        obfy_secure_zero(aad, sizeof(aad));
        obfy_secure_zero(binding_hash, sizeof(binding_hash));
        obfy_secure_zero(cipher, (size_t)payload_len);
        free(cipher);
        obfy_secure_zero(&hdr, sizeof(hdr));
        return invalid_payload();
    }

    memcpy(aad, &hdr, OBFY_AAD_SIZE);
    memcpy(nonce, hdr.nonce, OBFY_NONCE_SIZE);
    memcpy(tag, hdr.tag, OBFY_TAG_SIZE);
    memcpy(expected_cfg_sha256, hdr.runtimeconfig_sha256, OBFY_HASH_SIZE);
    if ((saved_flags & OBFY_FLAG_POLY_KDF) != 0u)
    {
        obfy_derive_key_poly(
            hdr.key_share_a,
            hdr.key_share_b,
            nonce,
            binding_hash,
            aad + OBFY_AAD_SIZE,
            key);
    }
    else
    {
        for (i = 0u; i < OBFY_KEY_SIZE; i++)
        {
            key[i] = (uint8_t)(hdr.key_share_a[i] ^
                               hdr.key_share_b[i] ^
                               nonce[i % OBFY_NONCE_SIZE] ^
                               binding_hash[i]);
        }
    }
    obfy_secure_zero(&hdr, sizeof(hdr));

    plain = (uint8_t *)malloc((size_t)payload_len);
    if (plain == NULL)
    {
        if (fd >= 0)
            close(fd);
        obfy_secure_zero(key, sizeof(key));
        obfy_secure_zero(nonce, sizeof(nonce));
        obfy_secure_zero(tag, sizeof(tag));
        obfy_secure_zero(aad, sizeof(aad));
        obfy_secure_zero(binding_hash, sizeof(binding_hash));
        obfy_secure_zero(expected_cfg_sha256, sizeof(expected_cfg_sha256));
        obfy_secure_zero(cipher, (size_t)payload_len);
        free(cipher);
        return invalid_payload();
    }

    decrypted = obfy_aes256_gcm_decrypt(
        key,
        nonce,
        aad,
        aad_len,
        tag,
        cipher,
        (size_t)payload_len,
        plain);
    obfy_secure_zero(key, sizeof(key));
    obfy_secure_zero(nonce, sizeof(nonce));
    obfy_secure_zero(tag, sizeof(tag));
    obfy_secure_zero(aad, sizeof(aad));
    obfy_secure_zero(cipher, (size_t)payload_len);
    free(cipher);
    cipher = NULL;

    if (!decrypted)
    {
        if (fd >= 0)
            close(fd);
        obfy_secure_zero(plain, (size_t)payload_len);
        free(plain);
        obfy_secure_zero(binding_hash, sizeof(binding_hash));
        obfy_secure_zero(expected_cfg_sha256, sizeof(expected_cfg_sha256));
        return invalid_payload();
    }

    {
        uint8_t *payload_ptr = plain;
        uint32_t payload_rem = payload_len;
        char *bundle_root = NULL;

        if ((saved_flags & OBFY_FLAG_SINGLE_FILE_BUNDLE) != 0u)
        {
            ObfyBundleRefHeader bundle_ref;
            uint64_t bundle_offset = overlay_offset + OBFY_HEADER_SIZE + (uint64_t)extra_hdr_size + (uint64_t)payload_len;
            int bundle_ok = 0;

            if (obfy_parse_bundle_ref(plain, payload_len, &bundle_ref, &payload_ptr, &payload_rem) &&
                bundle_offset <= size &&
                bundle_ref.bundle_length <= size - bundle_offset)
            {
                bundle_root = (char *)calloc(OBFY_PATH_CAP, 1u);
                if (bundle_root != NULL &&
                    extract_single_file_bundle_a(fd, bundle_offset, &bundle_ref, bundle_root, OBFY_PATH_CAP))
                {
                    bundle_ok = 1;
                }
            }

            obfy_secure_zero(&bundle_ref, sizeof(bundle_ref));
            if (fd >= 0)
            {
                close(fd);
                fd = -1;
            }

            if (!bundle_ok)
            {
                free(bundle_root);
                obfy_secure_zero(binding_hash, sizeof(binding_hash));
                obfy_secure_zero(expected_cfg_sha256, sizeof(expected_cfg_sha256));
                obfy_secure_zero(plain, (size_t)payload_len);
                free(plain);
                return invalid_payload();
            }
        }

        rc = load_and_run(
            argc,
            argv,
            payload_ptr,
            (int32_t)payload_rem,
            expected_cfg_sha256,
            saved_flags,
            binding_hash,
            bundle_root);
        free(bundle_root);
    }

    obfy_secure_zero(binding_hash, sizeof(binding_hash));
    obfy_secure_zero(expected_cfg_sha256, sizeof(expected_cfg_sha256));
    obfy_secure_zero(plain, (size_t)payload_len);
    free(plain);
    return rc;
}
