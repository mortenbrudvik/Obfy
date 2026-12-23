#if defined(__linux__) && !defined(_GNU_SOURCE)
#define _GNU_SOURCE
#endif
#if defined(__APPLE__) && !defined(_DARWIN_C_SOURCE)
#define _DARWIN_C_SOURCE
#endif

#ifndef NETHOST_USE_AS_STATIC
#define NETHOST_USE_AS_STATIC
#endif

#include <dlfcn.h>
#include <errno.h>
#include <fcntl.h>
#include <limits.h>
#include <stddef.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/stat.h>
#include <sys/types.h>
#include <unistd.h>

#if defined(__linux__)
#include <sys/prctl.h>
#elif defined(__APPLE__)
#include <mach-o/dyld.h>
#include <sys/ptrace.h>
#include <sys/sysctl.h>
#endif

#include <nethost.h>
#include <coreclr_delegates.h>
#include <hostfxr.h>

#include "host_core.h"
#include "host.generated.h"

#ifndef O_CLOEXEC
#define O_CLOEXEC 0
#endif

#define OBFY_PATH_CAP 4096u

/* Placed in writable data (.data / __DATA,__data) so patching never mutates .text/.rodata or __TEXT. */
volatile uint64_t ObfyOverlayOffset = OBFY_SENTINEL;

typedef void (CORECLR_DELEGATE_CALLTYPE *obfy_set_args_fn)(
    int argc,
    char **argv);

typedef int (CORECLR_DELEGATE_CALLTYPE *obfy_run_fn)(
    void *payload,
    int payload_len,
    void *host_digest,
    int host_digest_len);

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

    if ((flags & OBFY_FLAG_ANTI_DEBUG) != 0u)
    {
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
}

static void free_path_buffers(char **hostfxr_path, char **host_path, char **app_base, char **cfg)
{
    free(*hostfxr_path);
    *hostfxr_path = NULL;
    free(*host_path);
    *host_path = NULL;
    free(*app_base);
    *app_base = NULL;
    free(*cfg);
    *cfg = NULL;
}

static int load_symbol(void *lib, const char *name, void *out_fn_ptr)
{
    void *sym = dlsym(lib, name);
    if (sym == NULL)
        return 0;
    memcpy(out_fn_ptr, &sym, sizeof(sym));
    return 1;
}

static int load_and_run(
    int argc,
    char **argv,
    uint8_t *plain,
    int32_t plain_len,
    const uint8_t expected_cfg_sha256[OBFY_HASH_SIZE],
    uint32_t flags,
    uint8_t host_digest[OBFY_HASH_SIZE])
{
    char *hostfxr_path = NULL;
    char *host_path = NULL;
    char *app_base = NULL;
    char *cfg = NULL;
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
    char type_name[51];
    char set_args_name[18];
    char method_name[14];

    sanitize_environment(flags);

    if ((flags & OBFY_FLAG_JIT_HOOK) != 0u)
    {
        invalid_payload();
        goto cleanup;
    }

    hostfxr_path = (char *)calloc(OBFY_PATH_CAP, 1u);
    host_path = (char *)calloc(OBFY_PATH_CAP, 1u);
    app_base = (char *)calloc(OBFY_PATH_CAP, 1u);
    cfg = (char *)calloc(OBFY_PATH_CAP, 1u);
    if (!hostfxr_path || !host_path || !app_base || !cfg)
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

    if (get_hostfxr_path(hostfxr_path, &path_size, NULL) != 0)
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
    params.dotnet_root = NULL;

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

    free_path_buffers(&hostfxr_path, &host_path, &app_base, &cfg);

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
    obfy_secure_zero(type_name, sizeof(type_name));
    if (rc != 0 || run == NULL)
    {
        host_failed("Packed host failed: bootstrap missing.");
        goto cleanup;
    }

    set_args(argc, argv);
    result = (int32_t)run(plain, (int)plain_len, host_digest, (int)OBFY_HASH_SIZE);
    obfy_secure_zero(plain, (size_t)plain_len);
    exit_code = (int)result;

cleanup:
    if (bs_plain != NULL)
    {
        obfy_secure_zero(bs_plain, (size_t)OBFY_BS_CIPHER_LEN);
        free(bs_plain);
    }
    if (cfg_lock_fd >= 0)
        close(cfg_lock_fd);
    free_path_buffers(&hostfxr_path, &host_path, &app_base, &cfg);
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
    uint8_t aad[OBFY_AAD_SIZE];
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

    if (!obfy_validate_overlay_header(&hdr, size, overlay_offset) ||
        (hdr.flags & OBFY_FLAG_JIT_HOOK) != 0u)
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

    payload_len = hdr.payload_length;
    cipher = (uint8_t *)malloc((size_t)payload_len);
    if (cipher == NULL)
    {
        obfy_secure_zero(&hdr, sizeof(hdr));
        close(fd);
        return invalid_payload();
    }

    if (!posix_read_range(&fd, overlay_offset + OBFY_HEADER_SIZE, cipher, (size_t)payload_len))
    {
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
    close(fd);
    fd = -1;

    if (!binding_ok)
    {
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
    for (i = 0u; i < OBFY_KEY_SIZE; i++)
    {
        key[i] = (uint8_t)(hdr.key_share_a[i] ^
                           hdr.key_share_b[i] ^
                           nonce[i % OBFY_NONCE_SIZE] ^
                           binding_hash[i]);
    }
    obfy_secure_zero(&hdr, sizeof(hdr));

    plain = (uint8_t *)malloc((size_t)payload_len);
    if (plain == NULL)
    {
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
        OBFY_AAD_SIZE,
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
        obfy_secure_zero(plain, (size_t)payload_len);
        free(plain);
        obfy_secure_zero(binding_hash, sizeof(binding_hash));
        obfy_secure_zero(expected_cfg_sha256, sizeof(expected_cfg_sha256));
        return invalid_payload();
    }

    rc = load_and_run(argc, argv, plain, (int32_t)payload_len, expected_cfg_sha256, saved_flags, binding_hash);
    obfy_secure_zero(binding_hash, sizeof(binding_hash));
    obfy_secure_zero(expected_cfg_sha256, sizeof(expected_cfg_sha256));
    obfy_secure_zero(plain, (size_t)payload_len);
    free(plain);
    return rc;
}
