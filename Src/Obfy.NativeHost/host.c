#define WIN32_LEAN_AND_MEAN
#ifndef NETHOST_USE_AS_STATIC
#define NETHOST_USE_AS_STATIC
#endif
#include <windows.h>
#include <wincon.h>
#include <bcrypt.h>
#include <stdio.h>
#include <stddef.h>
#include <stdint.h>
#include <stdlib.h>
#include <string.h>
#include <wchar.h>
#include <nethost.h>
#include <coreclr_delegates.h>
#include <hostfxr.h>
#include "host_core.h"
#include "vm_core.h"
#include "host.generated.h"

#ifndef NT_SUCCESS
#define NT_SUCCESS(Status) (((NTSTATUS)(Status)) >= 0)
#endif

#define OBFY_PATH_CCH 32768

/* ASCII "OBPYOVL1" as little-endian uint64. Must appear once in the image. */
volatile uint64_t ObfyOverlayOffset = OBFY_SENTINEL;

typedef void (CORECLR_DELEGATE_CALLTYPE *obfy_set_native_vm_fn)(
    void *exec_fn_ptr);

typedef int (CORECLR_DELEGATE_CALLTYPE *obfy_run_fn)(
    void *payload,
    int payload_len,
    void *host_digest,
    int host_digest_len);
#if defined(_M_X64) || defined(_M_ARM64)
typedef struct ObfyCorInfoMethodInfoPrefix
{
    void *ftn;           /* +0x00 */
    void *scope;         /* +0x08 */
    uint8_t *ILCode;     /* +0x10 */
    uint32_t ILCodeSize; /* +0x18 */
} ObfyCorInfoMethodInfoPrefix;

typedef int32_t (__stdcall *obfy_warmup_fn)(void);
typedef void *(__cdecl *obfy_get_jit_fn)(void);
typedef int32_t (__stdcall *obfy_compile_method_fn)(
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
static uint32_t g_host_flags = 0u;
static volatile LONG g_jit_compile_hits = 0;
static int g_hook_installed = 0;
#endif
typedef NTSTATUS (NTAPI *obfy_nt_query_info_process_fn)(
    HANDLE ProcessHandle,
    ULONG ProcessInformationClass,
    PVOID ProcessInformation,
    ULONG ProcessInformationLength,
    PULONG ReturnLength);
typedef NTSTATUS (NTAPI *obfy_nt_set_info_thread_fn)(
    HANDLE ThreadHandle,
    ULONG ThreadInformationClass,
    PVOID ThreadInformation,
    ULONG ThreadInformationLength);

static int stderr_is_captured(void)
{
    HANDLE h = GetStdHandle(STD_ERROR_HANDLE);
    DWORD mode;
    DWORD type;

    if (h == NULL || h == INVALID_HANDLE_VALUE)
        return 0;
    if (GetConsoleMode(h, &mode))
        return 0;
    type = GetFileType(h);
    return type == FILE_TYPE_PIPE || type == FILE_TYPE_DISK;
}

static void emit_error(const char *message)
{
    fprintf(stderr, "%s\n", message);
    fflush(stderr);
    /* GUI apps have no console. Do not MessageBox when stderr is redirected (tests, pipes). */
    if (!stderr_is_captured() && GetConsoleWindow() == NULL)
    {
        static const uint16_t enc_caption[11] = {
            0x2447u, 0x2535u, 0x26F2u, 0x27A5u, 0x296Eu, 0x2A2Cu, 0x2BA5u, 0x2CAAu,
            0x2D90u, 0x2F4Fu, 0x300Du
        };
        wchar_t caption[12];
        wchar_t wmsg[1024];
        obfy_decode_wstr(caption, enc_caption, 11u, 0x2417u, 0x013Du);
        if (MultiByteToWideChar(CP_UTF8, 0, message, -1, wmsg, 1024) > 0)
            MessageBoxW(NULL, wmsg, caption, MB_OK | MB_ICONERROR);
        obfy_secure_zero(caption, sizeof(caption));
    }
}

static int host_failed_enc(const uint8_t *enc, size_t len, uint8_t mask, uint8_t step)
{
    char buf[128];
    if (len >= sizeof(buf))
        return 1;
    obfy_decode_astr(buf, enc, len, mask, step);
    emit_error(buf);
    obfy_secure_zero(buf, sizeof(buf));
    return 1;
}

static int host_failed_rc_enc(const uint8_t *enc, size_t len, uint8_t mask, uint8_t step, int32_t rc)
{
    char fmt[128];
    char buf[512];
    if (len >= sizeof(fmt))
        return 1;
    obfy_decode_astr(fmt, enc, len, mask, step);
    snprintf(buf, sizeof(buf), fmt, (int)rc);
    obfy_secure_zero(fmt, sizeof(fmt));
    emit_error(buf);
    obfy_secure_zero(buf, sizeof(buf));
    return 1;
}

static int invalid_payload(void)
{
    static const uint8_t enc_invalid_payload[29] = {
        0x6Au, 0x32u, 0x0Fu, 0xEEu, 0xFBu, 0xD3u, 0xF0u, 0x81u, 0x6Du, 0x68u, 0x40u, 0x77u,
        0x46u, 0x16u, 0xF6u, 0xC7u, 0xABu, 0x8Fu, 0x95u, 0x71u, 0x0Eu, 0x37u, 0x01u, 0x00u,
        0xFEu, 0xC4u, 0xA5u, 0xB9u, 0xD8u
    };
    return host_failed_enc(enc_invalid_payload, sizeof(enc_invalid_payload), 0x3Au, 0x19u);
}

#if defined(_M_X64) || defined(_M_ARM64)
static void cleanup_jit_hook(void)
{
    if (g_hook_installed != 0)
        return;

    if (g_jit_entries != NULL)
    {
        DWORD old_prot = 0;
        if (VirtualProtect(g_jit_entries, g_jit_alloc_bytes, PAGE_READWRITE, &old_prot))
            SecureZeroMemory(g_jit_entries, g_jit_alloc_bytes);
        (void)VirtualFree(g_jit_entries, 0, MEM_RELEASE);
        g_jit_entries = NULL;
    }
    g_jit_alloc_bytes = 0u;
    g_jit_entry_count = 0u;
    g_min_il_size = 0u;
    g_max_il_size = 0u;
    g_jit_vtable = NULL;
    g_host_flags = 0u;
    SecureZeroMemory(g_masked_key, sizeof(g_masked_key));
    SecureZeroMemory(g_key_pad, sizeof(g_key_pad));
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
        SecureZeroMemory(&hdr, sizeof(hdr));
        return 0;
    }

    if (hdr.entry_count > 0x00FFFFFFu ||
        (uint64_t)hdr.entry_count > ((uint64_t)plain_len - sizeof(ObfyJitTableHeader)) / sizeof(ObfyJitMethodEntry))
    {
        SecureZeroMemory(&hdr, sizeof(hdr));
        return 0;
    }

    table_bytes = (uint64_t)sizeof(ObfyJitTableHeader) + (uint64_t)hdr.entry_count * (uint64_t)sizeof(ObfyJitMethodEntry);
    pe_len = hdr.pe_length;
    if (pe_len == 0u || (uint64_t)pe_len != (uint64_t)plain_len - table_bytes || pe_len > (uint32_t)INT32_MAX)
    {
        SecureZeroMemory(&hdr, sizeof(hdr));
        return 0;
    }

    if (hdr.entry_count > 0u)
    {
        size_t alloc_bytes = (size_t)hdr.entry_count * sizeof(ObfyJitMethodEntry);
        DWORD old_prot = 0;
        ObfyJitMethodEntry *entries = (ObfyJitMethodEntry *)VirtualAlloc(
            NULL,
            alloc_bytes,
            MEM_COMMIT | MEM_RESERVE,
            PAGE_READWRITE);
        if (entries == NULL)
        {
            SecureZeroMemory(&hdr, sizeof(hdr));
            return 0;
        }

        memcpy(entries, plain + sizeof(ObfyJitTableHeader), alloc_bytes);
        for (i = 0u; i < hdr.entry_count; i++)
        {
            if (entries[i].il_size == 0u || entries[i].flags != 0u)
            {
                SecureZeroMemory(entries, alloc_bytes);
                (void)VirtualFree(entries, 0, MEM_RELEASE);
                SecureZeroMemory(&hdr, sizeof(hdr));
                return 0;
            }
            if (i > 0u && entries[i].il_size < entries[i - 1u].il_size)
                sorted = 0;
        }
        if (!sorted)
            qsort(entries, (size_t)hdr.entry_count, sizeof(ObfyJitMethodEntry), obfy_jit_compare_entries);

        if (!VirtualProtect(entries, alloc_bytes, PAGE_READONLY, &old_prot))
        {
            SecureZeroMemory(entries, alloc_bytes);
            (void)VirtualFree(entries, 0, MEM_RELEASE);
            SecureZeroMemory(&hdr, sizeof(hdr));
            return 0;
        }

        if (!BCRYPT_SUCCESS(BCryptGenRandom(NULL, g_key_pad, OBFY_KEY_SIZE, BCRYPT_USE_SYSTEM_PREFERRED_RNG)))
        {
            if (VirtualProtect(entries, alloc_bytes, PAGE_READWRITE, &old_prot))
                SecureZeroMemory(entries, alloc_bytes);
            (void)VirtualFree(entries, 0, MEM_RELEASE);
            SecureZeroMemory(&hdr, sizeof(hdr));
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

    SecureZeroMemory(&hdr, sizeof(hdr));
    SecureZeroMemory(plain, (size_t)table_bytes);
    *out_pe = plain + table_bytes;
    *out_pe_len = (int32_t)pe_len;
    return 1;
}

static int32_t __stdcall obfy_hook_compile_method(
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

    if (info == NULL || info->ILCode == NULL || info->ILCodeSize == 0u || g_jit_entry_count == 0u ||
        info->ILCodeSize < g_min_il_size || info->ILCodeSize > g_max_il_size)
    {
        return g_orig_compile_method(this_ptr, comp, info, flags, native_entry, native_size_of_code);
    }

    memset(key, 0, sizeof(key));
    __try
    {
        const ObfyJitMethodEntry *matched;
        il_size = info->ILCodeSize;
        matched = obfy_jit_find_entry(g_jit_entries, g_jit_entry_count, info->ILCode, il_size);

        if (matched != NULL)
        {
            uint32_t j;
            LONG hit = InterlockedIncrement(&g_jit_compile_hits);
            if ((g_host_flags & OBFY_FLAG_ANTI_DEBUG) != 0u && (hit == 1 || (hit & 15) == 0))
            {
                if (IsDebuggerPresent() || g_jit_vtable == NULL || g_jit_vtable[0] != (void *)obfy_hook_compile_method)
                    ExitProcess(1u);
            }
            if (il_size <= sizeof(stack_buf))
            {
                plain_buf = stack_buf;
            }
            else
            {
                heap_buf = (uint8_t *)HeapAlloc(GetProcessHeap(), 0, (size_t)il_size);
                plain_buf = heap_buf;
            }

            if (plain_buf != NULL)
            {
                for (j = 0u; j < OBFY_KEY_SIZE; j++)
                    key[j] = (uint8_t)(g_masked_key[j] ^ g_key_pad[j]);

                for (j = 0u; j < il_size; j++)
                    plain_buf[j] = (uint8_t)(info->ILCode[j] ^ obfy_key_stream_byte(key, j, matched->nonce_lo, matched->nonce_hi));

                SecureZeroMemory(key, sizeof(key));
                orig_il = info->ILCode;
                info->ILCode = plain_buf;
                rc = g_orig_compile_method(this_ptr, comp, info, flags, native_entry, native_size_of_code);
            }
            else
            {
                rc = OBFY_CORJIT_OUTOFMEM;
            }
        }
        else
        {
            rc = g_orig_compile_method(this_ptr, comp, info, flags, native_entry, native_size_of_code);
        }
    }
    __finally
    {
        SecureZeroMemory(key, sizeof(key));
        if (orig_il != NULL)
            info->ILCode = orig_il;
        if (plain_buf != NULL)
            SecureZeroMemory(plain_buf, (size_t)il_size);
        if (heap_buf != NULL)
            HeapFree(GetProcessHeap(), 0, heap_buf);
    }

    return rc;
}

static int get_module_text_bounds(HMODULE mod, uintptr_t *out_start, uintptr_t *out_end)
{
    const uint8_t *base = (const uint8_t *)mod;
    const IMAGE_DOS_HEADER *dos;
    const IMAGE_NT_HEADERS64 *nt;
    const IMAGE_SECTION_HEADER *sec;
    uint16_t i;

    if (mod == NULL || out_start == NULL || out_end == NULL)
        return 0;

    dos = (const IMAGE_DOS_HEADER *)base;
    if (dos->e_magic != IMAGE_DOS_SIGNATURE || dos->e_lfanew < (LONG)sizeof(IMAGE_DOS_HEADER))
        return 0;

    nt = (const IMAGE_NT_HEADERS64 *)(base + dos->e_lfanew);
    if (nt->Signature != IMAGE_NT_SIGNATURE ||
        nt->OptionalHeader.Magic != IMAGE_NT_OPTIONAL_HDR64_MAGIC ||
        nt->FileHeader.NumberOfSections == 0 ||
        nt->FileHeader.NumberOfSections > 96u)
    {
        return 0;
    }

    sec = IMAGE_FIRST_SECTION(nt);
    for (i = 0; i < nt->FileHeader.NumberOfSections; i++)
    {
        if (memcmp(sec[i].Name, ".text\0\0\0", 8) == 0)
        {
            uint32_t vsize = sec[i].Misc.VirtualSize;
            uint32_t size = vsize != 0u ? vsize : sec[i].SizeOfRawData;
            uintptr_t start;
            uintptr_t end;
            if (size == 0u ||
                sec[i].VirtualAddress >= nt->OptionalHeader.SizeOfImage ||
                size > nt->OptionalHeader.SizeOfImage - sec[i].VirtualAddress)
            {
                return 0;
            }
            start = (uintptr_t)(base + sec[i].VirtualAddress);
            end = start + (uintptr_t)size;
            if (end <= start)
                return 0;
            *out_start = start;
            *out_end = end;
            return 1;
        }
    }

    return 0;
}

static int is_suspicious_prologue(const uint8_t *p, size_t avail)
{
    if (p == NULL || avail == 0u)
        return 1;
#if defined(_M_ARM64) || defined(__aarch64__)
    if (avail < 4u)
        return 1;
    {
        uint32_t insn = (uint32_t)p[0] |
                        ((uint32_t)p[1] << 8) |
                        ((uint32_t)p[2] << 16) |
                        ((uint32_t)p[3] << 24);
        /* ARM64 BRK #imm16 software breakpoint */
        if ((insn & 0xFFE0001Fu) == 0xD4200000u)
            return 1;
        /* ARM64 unconditional B imm26 detour */
        if ((insn & 0xFC000000u) == 0x14000000u)
            return 1;
        /* ARM64 LDR Xt, #imm19 + BR Xt inline detour */
        if (avail >= 8u)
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
    if (avail >= 2u && p[0] == 0xFFu && p[1] == 0x25u)
        return 1;
    if (avail >= 12u && p[0] == 0x48u && p[1] == 0xB8u && p[10] == 0xFFu && p[11] == 0xE0u)
        return 1;
    return 0;
#endif
}

static int install_jit_hook(get_function_pointer_fn get_fn, const wchar_t *type_name, uint32_t host_flags)
{
    static const uint16_t enc_warmup_name[16] = {
        0x6168u, 0x62D8u, 0x642Bu, 0x6599u, 0x6723u, 0x6967u, 0x6AFAu, 0x6C47u,
        0x6DDAu, 0x6F36u, 0x70B2u, 0x7219u, 0x7479u, 0x75F3u, 0x7744u, 0x78B4u
    };
    static const uint16_t enc_clrjit_dll[10] = {
        0x3316u, 0x34ACu, 0x3679u, 0x373Cu, 0x38C8u, 0x3998u, 0x3B19u, 0x3CE6u,
        0x3DA1u, 0x3F74u
    };
    static const uint8_t enc_get_jit[6] = {
        0xC0u, 0xB5u, 0x8Du, 0x68u, 0x22u, 0x00u
    };
    wchar_t warmup_name[17];
    wchar_t clrjit_name[11];
    char get_jit_name[7];
    obfy_warmup_fn warmup = NULL;
    HMODULE clrjit = NULL;
    obfy_get_jit_fn get_jit = NULL;
    void *jit = NULL;
    void **vtable = NULL;
    obfy_compile_method_fn orig = NULL;
    uintptr_t text_start = 0u;
    uintptr_t text_end = 0u;
    DWORD old_prot = 0;
    DWORD dummy_prot = 0;
    int32_t rc;

    g_host_flags = host_flags;

    obfy_decode_wstr(warmup_name, enc_warmup_name, 16u, 0x6127u, 0x0193u);
    rc = get_fn(type_name, warmup_name, UNMANAGEDCALLERSONLY_METHOD, NULL, NULL, (void **)&warmup);
    obfy_secure_zero(warmup_name, sizeof(warmup_name));
    if (rc != 0 || warmup == NULL)
        return 0;

    (void)warmup();

    obfy_decode_wstr(clrjit_name, enc_clrjit_dll, 10u, 0x3375u, 0x014Bu);
    clrjit = GetModuleHandleW(clrjit_name);
    obfy_secure_zero(clrjit_name, sizeof(clrjit_name));
    if (clrjit == NULL)
        return 0;

    if (!get_module_text_bounds(clrjit, &text_start, &text_end))
        return 0;

    obfy_decode_astr(get_jit_name, enc_get_jit, 6u, 0xA7u, 0x29u);
    get_jit = (obfy_get_jit_fn)GetProcAddress(clrjit, get_jit_name);
    obfy_secure_zero(get_jit_name, sizeof(get_jit_name));
    if (get_jit == NULL)
        return 0;

    if ((g_host_flags & OBFY_FLAG_ANTI_DEBUG) != 0u &&
        (uintptr_t)get_jit >= text_start &&
        (uintptr_t)get_jit < text_end &&
        is_suspicious_prologue((const uint8_t *)get_jit, (size_t)(text_end - (uintptr_t)get_jit)))
    {
        return 0;
    }

    jit = get_jit();
    if (jit == NULL)
        return 0;

    vtable = *(void ***)jit;
    if (vtable == NULL)
        return 0;

    if (!VirtualProtect(&vtable[0], sizeof(void *), PAGE_READWRITE, &old_prot))
        return 0;

    orig = (obfy_compile_method_fn)vtable[0];
    if (orig == NULL ||
        orig == obfy_hook_compile_method ||
        (uintptr_t)orig < text_start ||
        (uintptr_t)orig >= text_end)
    {
        (void)VirtualProtect(&vtable[0], sizeof(void *), old_prot, &dummy_prot);
        return 0;
    }

    if ((g_host_flags & OBFY_FLAG_ANTI_DEBUG) != 0u &&
        is_suspicious_prologue((const uint8_t *)orig, (size_t)(text_end - (uintptr_t)orig)))
    {
        (void)VirtualProtect(&vtable[0], sizeof(void *), old_prot, &dummy_prot);
        return 0;
    }

    g_jit_vtable = vtable;
    g_orig_compile_method = orig;
    MemoryBarrier();
    g_hook_installed = 1;
    (void)InterlockedExchangePointer((PVOID volatile *)&vtable[0], (PVOID)obfy_hook_compile_method);
    MemoryBarrier();
    (void)FlushInstructionCache(GetCurrentProcess(), &vtable[0], sizeof(void *));

    if (!VirtualProtect(&vtable[0], sizeof(void *), old_prot, &dummy_prot))
        return 0;

    return 1;
}
#endif /* defined(_M_X64) || defined(_M_ARM64) */

static int read_exact(HANDLE file, void *buf, uint32_t len)
{
    uint8_t *p = (uint8_t *)buf;
    uint32_t total = 0;
    while (total < len)
    {
        DWORD chunk = 0;
        if (!ReadFile(file, p + total, len - total, &chunk, NULL) || chunk == 0)
            return 0;
        total += (uint32_t)chunk;
    }
    return 1;
}

static int sha256_hash_file_range(
    ObfySha256Ctx *sha,
    HANDLE file,
    uint64_t offset,
    uint64_t len,
    uint8_t *scratch,
    uint32_t scratch_size)
{
    LARGE_INTEGER seek_pos;
    uint64_t remaining = len;

    if (offset > (uint64_t)INT64_MAX)
        return 0;
    seek_pos.QuadPart = (LONGLONG)offset;
    if (!SetFilePointerEx(file, seek_pos, NULL, FILE_BEGIN))
        return 0;

    while (remaining > 0)
    {
        uint32_t chunk = remaining > (uint64_t)scratch_size ? scratch_size : (uint32_t)remaining;
        if (!read_exact(file, scratch, chunk))
            return 0;
        obfy_sha256_update(sha, scratch, (size_t)chunk);
        remaining -= (uint64_t)chunk;
    }
    return 1;
}

static int compute_host_binding_hash(HANDLE file, uint64_t file_size, uint8_t out_hash[OBFY_HASH_SIZE])
{
    typedef struct ObfyPeRange
    {
        uint64_t offset;
        uint64_t size;
    } ObfyPeRange;

    IMAGE_DOS_HEADER dos;
    uint32_t nt_sig = 0;
    IMAGE_FILE_HEADER file_hdr;
    LARGE_INTEGER pos;
    uint64_t sec_table_off;
    uint16_t i;
    size_t r;
    ObfyPeRange ranges[4];
    size_t range_count = 0u;
    int found_text = 0;
    int found_rdata = 0;
    int found_pdata = 0;
    int found_rsrc = 0;
    ObfySha256Ctx sha;
    uint8_t *scratch = NULL;
    int ok = 0;

    if (file_size < sizeof(dos))
        return 0;

    pos.QuadPart = 0;
    if (!SetFilePointerEx(file, pos, NULL, FILE_BEGIN) || !read_exact(file, &dos, (uint32_t)sizeof(dos)))
        return 0;

    if (dos.e_magic != IMAGE_DOS_SIGNATURE ||
        dos.e_lfanew < (LONG)sizeof(dos) ||
        (uint64_t)dos.e_lfanew > file_size - 24ULL)
    {
        return 0;
    }

    pos.QuadPart = (LONGLONG)dos.e_lfanew;
    if (!SetFilePointerEx(file, pos, NULL, FILE_BEGIN) ||
        !read_exact(file, &nt_sig, (uint32_t)sizeof(nt_sig)) ||
        !read_exact(file, &file_hdr, (uint32_t)sizeof(file_hdr)))
    {
        return 0;
    }

    if (nt_sig != IMAGE_NT_SIGNATURE ||
        file_hdr.NumberOfSections == 0 ||
        file_hdr.NumberOfSections > 96u)
    {
        return 0;
    }

    sec_table_off = (uint64_t)dos.e_lfanew + 24ULL + (uint64_t)file_hdr.SizeOfOptionalHeader;
    if (sec_table_off > file_size ||
        (uint64_t)file_hdr.NumberOfSections * sizeof(IMAGE_SECTION_HEADER) > file_size - sec_table_off)
    {
        return 0;
    }

    pos.QuadPart = (LONGLONG)sec_table_off;
    if (!SetFilePointerEx(file, pos, NULL, FILE_BEGIN))
        return 0;

    for (i = 0; i < file_hdr.NumberOfSections; i++)
    {
        IMAGE_SECTION_HEADER sec;
        uint64_t ptr;
        uint64_t sz;
        if (!read_exact(file, &sec, (uint32_t)sizeof(sec)))
            return 0;

        ptr = (uint64_t)sec.PointerToRawData;
        sz = (uint64_t)sec.SizeOfRawData;

        if (!found_text && memcmp(sec.Name, ".text\0\0\0", 8) == 0)
        {
            if (sz == 0ULL || ptr > file_size || sz > file_size - ptr)
                return 0;
            found_text = 1;
            ranges[range_count].offset = ptr;
            ranges[range_count].size = sz;
            range_count++;
        }
        else if (!found_rdata && memcmp(sec.Name, ".rdata\0\0", 8) == 0)
        {
            found_rdata = 1;
            if (sz > 0ULL)
            {
                if (ptr > file_size || sz > file_size - ptr)
                    return 0;
                ranges[range_count].offset = ptr;
                ranges[range_count].size = sz;
                range_count++;
            }
        }
        else if (!found_pdata && memcmp(sec.Name, ".pdata\0\0", 8) == 0)
        {
            found_pdata = 1;
            if (sz > 0ULL)
            {
                if (ptr > file_size || sz > file_size - ptr)
                    return 0;
                ranges[range_count].offset = ptr;
                ranges[range_count].size = sz;
                range_count++;
            }
        }
        else if (!found_rsrc && memcmp(sec.Name, ".rsrc\0\0\0", 8) == 0)
        {
            if (sz == 0ULL || ptr > file_size || sz > file_size - ptr)
                return 0;
            found_rsrc = 1;
            ranges[range_count].offset = ptr;
            ranges[range_count].size = sz;
            range_count++;
        }
    }

    if (!found_text || !found_rsrc)
        return 0;

    scratch = (uint8_t *)HeapAlloc(GetProcessHeap(), 0, OBFY_HASH_CHUNK_SIZE);
    if (!scratch)
        return 0;

    obfy_sha256_init(&sha);
    for (r = 0u; r < range_count; r++)
    {
        if (!sha256_hash_file_range(&sha, file, ranges[r].offset, ranges[r].size, scratch, OBFY_HASH_CHUNK_SIZE))
            goto cleanup;
    }

    obfy_sha256_final(&sha, out_hash);
    ok = 1;

cleanup:
    obfy_secure_zero(&sha, sizeof(sha));
    obfy_secure_zero(scratch, OBFY_HASH_CHUNK_SIZE);
    HeapFree(GetProcessHeap(), 0, scratch);
    return ok;
}

static int compute_file_sha256(
    const wchar_t *path,
    uint8_t out_hash[OBFY_HASH_SIZE],
    HANDLE *keep_handle_out)
{
    HANDLE file;
    LARGE_INTEGER li;
    uint64_t file_size;
    ObfySha256Ctx sha;
    uint8_t *scratch = NULL;
    int ok = 0;

    if (keep_handle_out)
        *keep_handle_out = INVALID_HANDLE_VALUE;

    file = CreateFileW(
        path,
        GENERIC_READ,
        FILE_SHARE_READ,
        NULL,
        OPEN_EXISTING,
        FILE_ATTRIBUTE_NORMAL,
        NULL);
    if (file == INVALID_HANDLE_VALUE)
        return 0;

    if (GetFileType(file) != FILE_TYPE_DISK ||
        !GetFileSizeEx(file, &li) ||
        li.QuadPart <= 0 ||
        (uint64_t)li.QuadPart > 1024ULL * 1024ULL)
    {
        CloseHandle(file);
        return 0;
    }
    file_size = (uint64_t)li.QuadPart;

    scratch = (uint8_t *)HeapAlloc(GetProcessHeap(), 0, OBFY_HASH_CHUNK_SIZE);
    if (!scratch)
    {
        CloseHandle(file);
        return 0;
    }

    obfy_sha256_init(&sha);
    if (!sha256_hash_file_range(&sha, file, 0ULL, file_size, scratch, OBFY_HASH_CHUNK_SIZE))
        goto cleanup;

    obfy_sha256_final(&sha, out_hash);
    ok = 1;

cleanup:
    obfy_secure_zero(&sha, sizeof(sha));
    obfy_secure_zero(scratch, OBFY_HASH_CHUNK_SIZE);
    HeapFree(GetProcessHeap(), 0, scratch);
    if (ok && keep_handle_out)
        *keep_handle_out = file;
    else
        CloseHandle(file);
    return ok;
}

static int run_native_anti_debug(void)
{
    static const uint16_t enc_ntdll[9] = {
        0x314Du, 0x32F2u, 0x338Du, 0x3520u, 0x36C3u, 0x383Cu, 0x3911u, 0x3AB4u,
        0x3C57u
    };
    static const uint8_t enc_nt_query[25] = {
        0x2Cu, 0xF5u, 0xF1u, 0xCAu, 0xBBu, 0x8Fu, 0x65u, 0x72u, 0x34u, 0x1Fu, 0xF7u, 0xC5u,
        0xBBu, 0x94u, 0x60u, 0x5Au, 0x3Du, 0x1Fu, 0xC0u, 0xDDu, 0xA1u, 0x8Eu, 0x69u, 0x58u,
        0x39u
    };
    static const uint8_t enc_nt_set_thread[22] = {
        0x3Au, 0xE3u, 0xE9u, 0xB8u, 0x74u, 0x6Au, 0x28u, 0x0Fu, 0xE3u, 0xDDu, 0xBFu, 0x94u,
        0x6Cu, 0x52u, 0x31u, 0xEFu, 0xF0u, 0xAFu, 0x98u, 0x68u, 0x51u, 0x37u
    };
    wchar_t ntdll_name[10];
    char nt_query_name[26];
    char nt_set_name[23];
    BOOL remote_debugged = FALSE;
    HMODULE ntdll;

    if (IsDebuggerPresent())
        return 0;

    if (CheckRemoteDebuggerPresent(GetCurrentProcess(), &remote_debugged) && remote_debugged)
        return 0;

    obfy_decode_wstr(ntdll_name, enc_ntdll, 9u, 0x3123u, 0x0163u);
    ntdll = GetModuleHandleW(ntdll_name);
    obfy_secure_zero(ntdll_name, sizeof(ntdll_name));
    if (ntdll != NULL)
    {
        obfy_nt_query_info_process_fn nt_query;
        obfy_nt_set_info_thread_fn nt_set_thread;

        obfy_decode_astr(nt_query_name, enc_nt_query, sizeof(enc_nt_query), 0x62u, 0x1Fu);
        nt_query = (obfy_nt_query_info_process_fn)GetProcAddress(ntdll, nt_query_name);
        obfy_secure_zero(nt_query_name, sizeof(nt_query_name));

        obfy_decode_astr(nt_set_name, enc_nt_set_thread, sizeof(enc_nt_set_thread), 0x74u, 0x23u);
        nt_set_thread = (obfy_nt_set_info_thread_fn)GetProcAddress(ntdll, nt_set_name);
        obfy_secure_zero(nt_set_name, sizeof(nt_set_name));

        if (nt_query != NULL)
        {
            ULONG_PTR debug_port = 0;
            HANDLE dbg_obj = NULL;
            ULONG dbg_flags = 1u;
            ULONG ret_len = 0;
            /* ProcessDebugPort = 7 */
            if (NT_SUCCESS(nt_query(GetCurrentProcess(), 7u, &debug_port, (ULONG)sizeof(debug_port), &ret_len)) &&
                debug_port != 0)
            {
                return 0;
            }
            /* ProcessDebugObjectHandle = 30 */
            if (NT_SUCCESS(nt_query(GetCurrentProcess(), 30u, &dbg_obj, (ULONG)sizeof(dbg_obj), &ret_len)) &&
                dbg_obj != NULL)
            {
                CloseHandle(dbg_obj);
                return 0;
            }
            /* ProcessDebugFlags = 31 */
            if (NT_SUCCESS(nt_query(GetCurrentProcess(), 31u, &dbg_flags, (ULONG)sizeof(dbg_flags), &ret_len)) &&
                dbg_flags == 0u)
            {
                return 0;
            }
        }

        if (nt_set_thread != NULL)
        {
            /* ThreadHideFromDebugger = 0x11 */
            (void)nt_set_thread(GetCurrentThread(), 0x11u, NULL, 0u);
        }
    }

    (void)SetErrorMode(SEM_FAILCRITICALERRORS | SEM_NOGPFAULTERRORBOX);
    return 1;
}

static int decrypt_aes256_gcm(
    const uint8_t *key,
    const uint8_t *nonce,
    const uint8_t *aad,
    uint32_t aad_len,
    const uint8_t *tag,
    const uint8_t *cipher,
    uint32_t cipher_len,
    uint8_t **plain,
    uint32_t *plain_len)
{
    uint8_t *buf = (uint8_t *)HeapAlloc(GetProcessHeap(), 0, cipher_len);
    if (!buf)
        return 0;

    if (!obfy_aes256_gcm_decrypt(key, nonce, aad, (size_t)aad_len, tag, cipher, (size_t)cipher_len, buf))
    {
        obfy_secure_zero(buf, cipher_len);
        HeapFree(GetProcessHeap(), 0, buf);
        return 0;
    }

    *plain = buf;
    *plain_len = cipher_len;
    return 1;
}

static int runtimeconfig_path(wchar_t *buf, size_t buf_cch)
{
    DWORD n;
    wchar_t *dot;
    wchar_t *slash;
    size_t len;
    static const wchar_t suffix[] = L".runtimeconfig.json";

    n = GetModuleFileNameW(NULL, buf, (DWORD)buf_cch);
    if (n == 0 || n >= buf_cch)
        return 0;

    slash = wcsrchr(buf, L'\\');
    dot = wcsrchr(buf, L'.');
    if (dot && (!slash || dot > slash))
        *dot = L'\0';

    len = wcslen(buf);
    if (len + (sizeof(suffix) / sizeof(suffix[0])) > buf_cch)
        return 0;

    if (wcscat_s(buf, buf_cch, suffix) != 0)
        return 0;
    return 1;
}

/* Directory of this EXE, including trailing backslash (AppContext.BaseDirectory form). */
static int exe_directory(wchar_t *buf, size_t buf_cch)
{
    DWORD n;
    wchar_t *slash;

    n = GetModuleFileNameW(NULL, buf, (DWORD)buf_cch);
    if (n == 0 || n >= buf_cch)
        return 0;

    slash = wcsrchr(buf, L'\\');
    if (!slash)
        return 0;
    slash[1] = L'\0';
    return 1;
}

static void free_path_buffers(
    char_t **hostfxr_path,
    wchar_t **host_path,
    wchar_t **app_base,
    wchar_t **cfg,
    wchar_t **dotnet_root)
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

static int parse_u32_part_w(const wchar_t **pp, uint32_t *out)
{
    const wchar_t *p = *pp;
    uint32_t val = 0u;
    int digits = 0;

    while (*p >= L'0' && *p <= L'9')
    {
        uint32_t d = (uint32_t)(*p - L'0');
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

static int parse_fxr_version_w(const wchar_t *name, ObfyFxrVersion *out)
{
    const wchar_t *p = name;
    ObfyFxrVersion v;

    if (!name || !out)
        return 0;
    if (!parse_u32_part_w(&p, &v.major) || *p != L'.')
        return 0;
    p++;
    if (!parse_u32_part_w(&p, &v.minor) || *p != L'.')
        return 0;
    p++;
    if (!parse_u32_part_w(&p, &v.patch))
        return 0;

    if (*p == L'\0')
    {
        v.is_stable = 1;
    }
    else if (*p == L'-' && p[1] != L'\0')
    {
        v.is_stable = 0;
    }
    else
    {
        return 0;
    }

    *out = v;
    return 1;
}

static int is_fxr_version_newer(const ObfyFxrVersion *candidate, const ObfyFxrVersion *best)
{
    if (candidate->major != best->major)
        return candidate->major > best->major;
    if (candidate->minor != best->minor)
        return candidate->minor > best->minor;
    if (candidate->patch != best->patch)
        return candidate->patch > best->patch;
    return candidate->is_stable > best->is_stable;
}

static int copy_trimmed_dir_w(wchar_t *dst, size_t cap, const wchar_t *src)
{
    size_t len;
    if (!dst || !src || cap == 0u)
        return 0;
    len = wcslen(src);
    while (len > 1u && src[len - 1u] == L'\\')
    {
        /* Keep drive root like C:\ intact. */
        if (len == 3u && src[1] == L':')
            break;
        len--;
    }
    if (len + 1u > cap)
        return 0;
    wmemcpy(dst, src, len);
    dst[len] = L'\0';
    return 1;
}

static int path_append_w(wchar_t *dst, size_t cap, const wchar_t *seg)
{
    size_t len;
    size_t slen;
    size_t need_slash;

    if (!dst || !seg || cap == 0u)
        return 0;
    len = wcslen(dst);
    slen = wcslen(seg);
    need_slash = (len > 0u && dst[len - 1u] != L'\\') ? 1u : 0u;
    if (len > cap || cap - len <= need_slash || cap - len - need_slash <= slen)
        return 0;

    if (need_slash)
        dst[len++] = L'\\';
    wmemcpy(dst + len, seg, slen);
    dst[len + slen] = L'\0';
    return 1;
}

static int is_regular_file_w(const wchar_t *path)
{
    DWORD attrs = GetFileAttributesW(path);
    return attrs != INVALID_FILE_ATTRIBUTES && (attrs & FILE_ATTRIBUTE_DIRECTORY) == 0u;
}

static int find_highest_fxr_w(
    const wchar_t *root_dir,
    const wchar_t *host_seg,
    const wchar_t *fxr_seg,
    const wchar_t *lib_name,
    wchar_t *hostfxr_path,
    size_t hostfxr_cap)
{
    wchar_t *fxr_dir = NULL;
    wchar_t *pattern = NULL;
    wchar_t *candidate = NULL;
    WIN32_FIND_DATAW fd;
    HANDLE find = INVALID_HANDLE_VALUE;
    ObfyFxrVersion best = { 0u, 0u, 0u, 0 };
    int found = 0;

    fxr_dir = (wchar_t *)calloc(OBFY_PATH_CCH, sizeof(wchar_t));
    pattern = (wchar_t *)calloc(OBFY_PATH_CCH, sizeof(wchar_t));
    candidate = (wchar_t *)calloc(OBFY_PATH_CCH, sizeof(wchar_t));
    if (!fxr_dir || !pattern || !candidate)
        goto done;

    if (!copy_trimmed_dir_w(fxr_dir, OBFY_PATH_CCH, root_dir) ||
        !path_append_w(fxr_dir, OBFY_PATH_CCH, host_seg) ||
        !path_append_w(fxr_dir, OBFY_PATH_CCH, fxr_seg))
    {
        goto done;
    }

    if (wcscpy_s(pattern, OBFY_PATH_CCH, fxr_dir) != 0 ||
        !path_append_w(pattern, OBFY_PATH_CCH, L"*"))
    {
        goto done;
    }

    find = FindFirstFileW(pattern, &fd);
    if (find == INVALID_HANDLE_VALUE)
        goto done;

    do
    {
        ObfyFxrVersion ver;
        if ((fd.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) == 0u)
            continue;
        if (!parse_fxr_version_w(fd.cFileName, &ver))
            continue;
        if (found && !is_fxr_version_newer(&ver, &best))
            continue;

        if (wcscpy_s(candidate, OBFY_PATH_CCH, fxr_dir) != 0 ||
            !path_append_w(candidate, OBFY_PATH_CCH, fd.cFileName) ||
            !path_append_w(candidate, OBFY_PATH_CCH, lib_name))
        {
            continue;
        }

        if (!is_regular_file_w(candidate))
            continue;

        if (wcscpy_s(hostfxr_path, hostfxr_cap, candidate) == 0)
        {
            best = ver;
            found = 1;
        }
    } while (FindNextFileW(find, &fd));

done:
    if (find != INVALID_HANDLE_VALUE)
        FindClose(find);
    free(fxr_dir);
    free(pattern);
    free(candidate);
    return found;
}

static int resolve_self_contained_hostfxr(
    const wchar_t *exe_dir,
    wchar_t *hostfxr_path,
    size_t hostfxr_cap,
    wchar_t *dotnet_root,
    size_t root_cap)
{
    static const uint16_t enc_lib_name[11] = {
        0x2829u, 0x2917u, 0x2ADCu, 0x2B92u, 0x2D7Bu, 0x2E2Cu, 0x2FF9u, 0x30ECu, 0x319Du, 0x335Cu, 0x340Bu
    };
    static const uint16_t enc_runtime_seg[7] = {
        0x3921u, 0x3AE9u, 0x3B8Bu, 0x3D5Au, 0x3E1Eu, 0x3FADu, 0x416Cu
    };
    static const uint16_t enc_host_seg[4] = {
        0x4A0Du, 0x4BA9u, 0x4D54u, 0x4EFCu
    };
    static const uint16_t enc_fxr_seg[3] = {
        0x5B11u, 0x5C8Au, 0x5E1Fu
    };
    wchar_t lib_name[12];
    wchar_t runtime_seg[8];
    wchar_t host_seg[5];
    wchar_t fxr_seg[4];
    wchar_t *runtime_dir = NULL;
    int ok = 0;

    obfy_decode_wstr(lib_name, enc_lib_name, 11u, 0x2841u, 0x0137u);
    obfy_decode_wstr(runtime_seg, enc_runtime_seg, 7u, 0x3953u, 0x0149u);
    obfy_decode_wstr(host_seg, enc_host_seg, 4u, 0x4A65u, 0x0161u);
    obfy_decode_wstr(fxr_seg, enc_fxr_seg, 3u, 0x5B77u, 0x017Bu);

    runtime_dir = (wchar_t *)calloc(OBFY_PATH_CCH, sizeof(wchar_t));
    if (!runtime_dir)
        goto done;

    if (!copy_trimmed_dir_w(runtime_dir, OBFY_PATH_CCH, exe_dir) ||
        !path_append_w(runtime_dir, OBFY_PATH_CCH, runtime_seg))
    {
        goto done;
    }

    /* 1. <exe_dir>\runtime\host\fxr\<highest-version>\hostfxr.dll (standard dotnet_root in runtime subdir) */
    if (find_highest_fxr_w(runtime_dir, host_seg, fxr_seg, lib_name, hostfxr_path, hostfxr_cap) &&
        wcscpy_s(dotnet_root, root_cap, runtime_dir) == 0)
    {
        ok = 1;
        goto done;
    }

    /* 2. <exe_dir>\host\fxr\<highest-version>\hostfxr.dll (standard dotnet_root directly under exe_dir) */
    if (find_highest_fxr_w(exe_dir, host_seg, fxr_seg, lib_name, hostfxr_path, hostfxr_cap) &&
        copy_trimmed_dir_w(dotnet_root, root_cap, exe_dir))
    {
        ok = 1;
        goto done;
    }

    /* 3. <exe_dir>\runtime\hostfxr.dll (flat inside runtime subdir) */
    if (wcscpy_s(hostfxr_path, hostfxr_cap, runtime_dir) == 0 &&
        path_append_w(hostfxr_path, hostfxr_cap, lib_name) &&
        is_regular_file_w(hostfxr_path) &&
        wcscpy_s(dotnet_root, root_cap, runtime_dir) == 0)
    {
        ok = 1;
        goto done;
    }

    /* 4. <exe_dir>\hostfxr.dll (flat directly beside exe) */
    if (copy_trimmed_dir_w(dotnet_root, root_cap, exe_dir) &&
        wcscpy_s(hostfxr_path, hostfxr_cap, dotnet_root) == 0 &&
        path_append_w(hostfxr_path, hostfxr_cap, lib_name) &&
        is_regular_file_w(hostfxr_path))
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
        hostfxr_path[0] = L'\0';
        dotnet_root[0] = L'\0';
    }
    return ok;
}

static int resolve_hostfxr_in_root_w(
    const wchar_t *root_dir,
    wchar_t *hostfxr_path,
    size_t hostfxr_cap,
    wchar_t *dotnet_root,
    size_t root_cap)
{
    static const uint16_t enc_lib_name[11] = {
        0x2829u, 0x2917u, 0x2ADCu, 0x2B92u, 0x2D7Bu, 0x2E2Cu, 0x2FF9u, 0x30ECu, 0x319Du, 0x335Cu, 0x340Bu
    };
    static const uint16_t enc_host_seg[4] = {
        0x4A0Du, 0x4BA9u, 0x4D54u, 0x4EFCu
    };
    static const uint16_t enc_fxr_seg[3] = {
        0x5B11u, 0x5C8Au, 0x5E1Fu
    };
    wchar_t lib_name[12];
    wchar_t host_seg[5];
    wchar_t fxr_seg[4];
    int ok = 0;

    if (!root_dir || root_dir[0] == L'\0')
        return 0;

    obfy_decode_wstr(lib_name, enc_lib_name, 11u, 0x2841u, 0x0137u);
    obfy_decode_wstr(host_seg, enc_host_seg, 4u, 0x4A65u, 0x0161u);
    obfy_decode_wstr(fxr_seg, enc_fxr_seg, 3u, 0x5B77u, 0x017Bu);

    if (find_highest_fxr_w(root_dir, host_seg, fxr_seg, lib_name, hostfxr_path, hostfxr_cap) &&
        copy_trimmed_dir_w(dotnet_root, root_cap, root_dir))
    {
        ok = 1;
        goto done;
    }

    if (copy_trimmed_dir_w(dotnet_root, root_cap, root_dir) &&
        wcscpy_s(hostfxr_path, hostfxr_cap, dotnet_root) == 0 &&
        path_append_w(hostfxr_path, hostfxr_cap, lib_name) &&
        is_regular_file_w(hostfxr_path))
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
        hostfxr_path[0] = L'\0';
        dotnet_root[0] = L'\0';
    }
    return ok;
}

static int ensure_dir_exists_w(const wchar_t *path)
{
    if (CreateDirectoryW(path, NULL))
        return 1;
    if (GetLastError() == ERROR_ALREADY_EXISTS)
    {
        DWORD attrs = GetFileAttributesW(path);
        return attrs != INVALID_FILE_ATTRIBUTES && (attrs & FILE_ATTRIBUTE_DIRECTORY) != 0u;
    }
    return 0;
}

static int ensure_parent_dirs_w(const wchar_t *root_dir, const wchar_t *full_file_path)
{
    size_t root_len = wcslen(root_dir);
    size_t full_len = wcslen(full_file_path);
    wchar_t *buf;
    size_t i;
    int ok = 1;

    if (full_len <= root_len)
        return 0;

    buf = (wchar_t *)malloc((full_len + 1u) * sizeof(wchar_t));
    if (!buf)
        return 0;
    memcpy(buf, full_file_path, (full_len + 1u) * sizeof(wchar_t));

    for (i = root_len + 1u; i < full_len; i++)
    {
        if (buf[i] == L'\\')
        {
            buf[i] = L'\0';
            if (!ensure_dir_exists_w(buf))
            {
                ok = 0;
                break;
            }
            buf[i] = L'\\';
        }
    }

    free(buf);
    return ok;
}

static void delete_dir_recursive_w(const wchar_t *dir)
{
    wchar_t *pattern;
    wchar_t *child;
    WIN32_FIND_DATAW fd;
    HANDLE find;

    if (!dir || dir[0] == L'\0')
        return;

    pattern = (wchar_t *)calloc(OBFY_PATH_CCH, sizeof(wchar_t));
    child = (wchar_t *)calloc(OBFY_PATH_CCH, sizeof(wchar_t));
    if (!pattern || !child)
    {
        free(pattern);
        free(child);
        return;
    }

    if (copy_trimmed_dir_w(pattern, OBFY_PATH_CCH, dir) &&
        path_append_w(pattern, OBFY_PATH_CCH, L"*"))
    {
        find = FindFirstFileW(pattern, &fd);
        if (find != INVALID_HANDLE_VALUE)
        {
            do
            {
                if (wcscmp(fd.cFileName, L".") == 0 || wcscmp(fd.cFileName, L"..") == 0)
                    continue;
                if (copy_trimmed_dir_w(child, OBFY_PATH_CCH, dir) &&
                    path_append_w(child, OBFY_PATH_CCH, fd.cFileName))
                {
                    if ((fd.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) != 0u)
                    {
                        delete_dir_recursive_w(child);
                    }
                    else
                    {
                        SetFileAttributesW(child, FILE_ATTRIBUTE_NORMAL);
                        DeleteFileW(child);
                    }
                }
            } while (FindNextFileW(find, &fd));
            FindClose(find);
        }
    }

    free(pattern);
    free(child);
    RemoveDirectoryW(dir);
}

static int write_exact_file_w(const wchar_t *path, const uint8_t *data, size_t len)
{
    HANDLE f = CreateFileW(
        path,
        GENERIC_WRITE,
        0,
        NULL,
        CREATE_NEW,
        FILE_ATTRIBUTE_NORMAL,
        NULL);
    size_t written_total = 0u;
    int ok = 1;

    if (f == INVALID_HANDLE_VALUE)
        return 0;

    while (written_total < len)
    {
        size_t rem = len - written_total;
        DWORD chunk = rem > (size_t)0x40000000u ? (DWORD)0x40000000u : (DWORD)rem;
        DWORD written = 0;
        if (!WriteFile(f, data + written_total, chunk, &written, NULL) || written == 0)
        {
            ok = 0;
            break;
        }
        written_total += (size_t)written;
    }

    if (!CloseHandle(f))
        ok = 0;
    return ok;
}

static int check_bundle_ready_w(const wchar_t *cache_dir, const char expected_hex[65])
{
    wchar_t *ready_path = NULL;
    wchar_t *probe_fxr = NULL;
    wchar_t *probe_root = NULL;
    HANDLE f = INVALID_HANDLE_VALUE;
    LARGE_INTEGER li;
    uint8_t buf[64];
    int ok = 0;

    ready_path = (wchar_t *)calloc(OBFY_PATH_CCH, sizeof(wchar_t));
    probe_fxr = (wchar_t *)calloc(OBFY_PATH_CCH, sizeof(wchar_t));
    probe_root = (wchar_t *)calloc(OBFY_PATH_CCH, sizeof(wchar_t));
    if (!ready_path || !probe_fxr || !probe_root)
        goto done;

    if (!copy_trimmed_dir_w(ready_path, OBFY_PATH_CCH, cache_dir) ||
        !path_append_w(ready_path, OBFY_PATH_CCH, L".ready"))
    {
        goto done;
    }

    f = CreateFileW(
        ready_path,
        GENERIC_READ,
        FILE_SHARE_READ,
        NULL,
        OPEN_EXISTING,
        FILE_ATTRIBUTE_NORMAL,
        NULL);
    if (f == INVALID_HANDLE_VALUE)
        goto done;

    if (GetFileType(f) != FILE_TYPE_DISK ||
        !GetFileSizeEx(f, &li) ||
        li.QuadPart != 64 ||
        !read_exact(f, buf, 64u))
    {
        goto done;
    }

    if (!obfy_ct_equal(buf, (const uint8_t *)expected_hex, 64u))
        goto done;

    if (!resolve_hostfxr_in_root_w(cache_dir, probe_fxr, OBFY_PATH_CCH, probe_root, OBFY_PATH_CCH))
        goto done;

    ok = 1;

done:
    if (f != INVALID_HANDLE_VALUE)
        CloseHandle(f);
    free(ready_path);
    free(probe_fxr);
    free(probe_root);
    return ok;
}

static int resolve_bundle_cache_dir_w(const char hex16[17], wchar_t *out_dir, size_t out_cap)
{
    wchar_t *base = NULL;
    wchar_t whex[17];
    DWORD n;
    size_t i;
    int ok = 0;

    base = (wchar_t *)calloc(OBFY_PATH_CCH, sizeof(wchar_t));
    if (!base)
        return 0;

    n = GetEnvironmentVariableW(L"LOCALAPPDATA", base, OBFY_PATH_CCH);
    if (n == 0 || n >= OBFY_PATH_CCH)
    {
        n = GetTempPathW(OBFY_PATH_CCH, base);
        if (n == 0 || n >= OBFY_PATH_CCH)
            goto done;
    }

    if (!copy_trimmed_dir_w(out_dir, out_cap, base) ||
        !path_append_w(out_dir, out_cap, L".dotnet-rt") ||
        !ensure_dir_exists_w(out_dir) ||
        !path_append_w(out_dir, out_cap, L"rt") ||
        !ensure_dir_exists_w(out_dir))
    {
        goto done;
    }

    for (i = 0u; i < 16u; i++)
        whex[i] = (wchar_t)(unsigned char)hex16[i];
    whex[16] = L'\0';

    if (!path_append_w(out_dir, out_cap, whex))
        goto done;

    ok = 1;

done:
    free(base);
    if (!ok)
        out_dir[0] = L'\0';
    return ok;
}

static int extract_single_file_bundle_w(
    HANDLE self_file,
    uint64_t bundle_offset,
    const ObfyBundleRefHeader *ref,
    wchar_t *out_cache_dir,
    size_t out_cap)
{
    char hex_full[OBFY_HASH_SIZE * 2u + 1u];
    char hex16[17];
    wchar_t *cache_dir = NULL;
    wchar_t *tmp_dir = NULL;
    wchar_t *file_path = NULL;
    wchar_t *ready_path = NULL;
    uint8_t *scratch = NULL;
    uint8_t *comp_buf = NULL;
    uint8_t *uncomp_buf = NULL;
    ObfySha256Ctx sha;
    uint8_t actual_sha256[OBFY_HASH_SIZE];
    ObfyBundleArchiveHeader ahdr;
    LARGE_INTEGER seek_pos;
    uint64_t remaining;
    uint32_t i;
    int tmp_created = 0;
    int ok = 0;

    obfy_hex_encode_lower(ref->bundle_sha256, OBFY_HASH_SIZE, hex_full);
    memcpy(hex16, hex_full, 16u);
    hex16[16] = '\0';

    cache_dir = (wchar_t *)calloc(OBFY_PATH_CCH, sizeof(wchar_t));
    tmp_dir = (wchar_t *)calloc(OBFY_PATH_CCH, sizeof(wchar_t));
    file_path = (wchar_t *)calloc(OBFY_PATH_CCH, sizeof(wchar_t));
    ready_path = (wchar_t *)calloc(OBFY_PATH_CCH, sizeof(wchar_t));
    if (!cache_dir || !tmp_dir || !file_path || !ready_path)
        goto cleanup;

    if (!resolve_bundle_cache_dir_w(hex16, cache_dir, OBFY_PATH_CCH))
        goto cleanup;

    /* Fast path: cache directory already extracted and verified. */
    if (check_bundle_ready_w(cache_dir, hex_full))
    {
        if (wcscpy_s(out_cache_dir, out_cap, cache_dir) == 0)
            ok = 1;
        goto cleanup;
    }

    /* Stream-verify SHA-256 of the entire trailing bundle before touching the filesystem. */
    scratch = (uint8_t *)HeapAlloc(GetProcessHeap(), 0, OBFY_HASH_CHUNK_SIZE);
    if (!scratch)
        goto cleanup;

    obfy_sha256_init(&sha);
    if (!sha256_hash_file_range(&sha, self_file, bundle_offset, ref->bundle_length, scratch, OBFY_HASH_CHUNK_SIZE))
    {
        obfy_secure_zero(&sha, sizeof(sha));
        goto cleanup;
    }
    obfy_sha256_final(&sha, actual_sha256);
    if (!obfy_ct_equal(actual_sha256, ref->bundle_sha256, OBFY_HASH_SIZE))
    {
        obfy_secure_zero(actual_sha256, sizeof(actual_sha256));
        goto cleanup;
    }
    obfy_secure_zero(actual_sha256, sizeof(actual_sha256));

    if (bundle_offset > (uint64_t)INT64_MAX)
        goto cleanup;
    seek_pos.QuadPart = (LONGLONG)bundle_offset;
    if (!SetFilePointerEx(self_file, seek_pos, NULL, FILE_BEGIN) ||
        !read_exact(self_file, &ahdr, (uint32_t)sizeof(ahdr)))
    {
        goto cleanup;
    }

    if (!obfy_bundle_archive_magic_valid(ahdr.magic) ||
        ahdr.version != OBFY_BUNDLE_ARCHIVE_VERSION ||
        ahdr.flags != 0u ||
        ahdr.file_count == 0u ||
        ahdr.file_count > 65536u)
    {
        goto cleanup;
    }

    if (_snwprintf_s(
            tmp_dir,
            OBFY_PATH_CCH,
            _TRUNCATE,
            L"%ls.tmp.%lu.%llu",
            cache_dir,
            (unsigned long)GetCurrentProcessId(),
            (unsigned long long)GetTickCount64()) < 0)
    {
        goto cleanup;
    }

    if (!CreateDirectoryW(tmp_dir, NULL))
        goto cleanup;
    tmp_created = 1;

    remaining = ref->bundle_length - (uint64_t)sizeof(ahdr);
    for (i = 0u; i < ahdr.file_count; i++)
    {
        ObfyBundleEntryHeader ehdr;
        char rel_utf8[OBFY_BUNDLE_MAX_PATH + 1u];
        wchar_t rel_w[OBFY_BUNDLE_MAX_PATH + 1u];
        int wlen;
        int k;

        if (remaining < (uint64_t)sizeof(ehdr) ||
            !read_exact(self_file, &ehdr, (uint32_t)sizeof(ehdr)))
        {
            goto cleanup;
        }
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

        if (!read_exact(self_file, rel_utf8, (uint32_t)ehdr.path_len))
            goto cleanup;
        remaining -= (uint64_t)ehdr.path_len;
        rel_utf8[ehdr.path_len] = '\0';

        if (!obfy_bundle_path_is_safe(rel_utf8, (size_t)ehdr.path_len))
            goto cleanup;

        wlen = MultiByteToWideChar(
            CP_UTF8,
            MB_ERR_INVALID_CHARS,
            rel_utf8,
            (int)ehdr.path_len,
            rel_w,
            (int)OBFY_BUNDLE_MAX_PATH);
        if (wlen <= 0 || wlen > (int)OBFY_BUNDLE_MAX_PATH)
            goto cleanup;
        rel_w[wlen] = L'\0';
        for (k = 0; k < wlen; k++)
        {
            if (rel_w[k] == L'/')
                rel_w[k] = L'\\';
        }

        if (!copy_trimmed_dir_w(file_path, OBFY_PATH_CCH, tmp_dir) ||
            !path_append_w(file_path, OBFY_PATH_CCH, rel_w) ||
            !ensure_parent_dirs_w(tmp_dir, file_path))
        {
            goto cleanup;
        }

        if (ehdr.compressed_size > 0u)
        {
            comp_buf = (uint8_t *)HeapAlloc(GetProcessHeap(), 0, (size_t)ehdr.compressed_size);
            if (!comp_buf || !read_exact(self_file, comp_buf, ehdr.compressed_size))
                goto cleanup;
            remaining -= (uint64_t)ehdr.compressed_size;
        }

        if (ehdr.method == OBFY_BUNDLE_METHOD_DEFLATE)
        {
            if (ehdr.uncompressed_size > 0u)
            {
                uncomp_buf = (uint8_t *)HeapAlloc(GetProcessHeap(), 0, (size_t)ehdr.uncompressed_size);
                if (!uncomp_buf)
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
            if (!write_exact_file_w(file_path, uncomp_buf, (size_t)ehdr.uncompressed_size))
                goto cleanup;
            if (uncomp_buf)
            {
                HeapFree(GetProcessHeap(), 0, uncomp_buf);
                uncomp_buf = NULL;
            }
        }
        else
        {
            if (!write_exact_file_w(file_path, comp_buf, (size_t)ehdr.uncompressed_size))
                goto cleanup;
        }

        if (comp_buf)
        {
            HeapFree(GetProcessHeap(), 0, comp_buf);
            comp_buf = NULL;
        }
    }

    if (remaining != 0ULL)
        goto cleanup;

    if (!copy_trimmed_dir_w(ready_path, OBFY_PATH_CCH, tmp_dir) ||
        !path_append_w(ready_path, OBFY_PATH_CCH, L".ready") ||
        !write_exact_file_w(ready_path, (const uint8_t *)hex_full, 64u))
    {
        goto cleanup;
    }

    if (MoveFileW(tmp_dir, cache_dir))
    {
        tmp_created = 0;
    }
    else
    {
        /* Concurrent launch race: if another process finished populating cache_dir, reuse it. */
        if (!check_bundle_ready_w(cache_dir, hex_full))
            goto cleanup;
        delete_dir_recursive_w(tmp_dir);
        tmp_created = 0;
    }

    if (!check_bundle_ready_w(cache_dir, hex_full))
        goto cleanup;

    if (wcscpy_s(out_cache_dir, out_cap, cache_dir) == 0)
        ok = 1;

cleanup:
    if (comp_buf)
        HeapFree(GetProcessHeap(), 0, comp_buf);
    if (uncomp_buf)
        HeapFree(GetProcessHeap(), 0, uncomp_buf);
    if (scratch)
    {
        obfy_secure_zero(scratch, OBFY_HASH_CHUNK_SIZE);
        HeapFree(GetProcessHeap(), 0, scratch);
    }
    if (tmp_created)
        delete_dir_recursive_w(tmp_dir);
    free(cache_dir);
    free(tmp_dir);
    free(file_path);
    free(ready_path);
    return ok;
}

static void clear_env_w(const uint16_t *enc, size_t count, uint16_t mask, uint16_t step)
{
    wchar_t name[32];
    if (count >= sizeof(name) / sizeof(name[0]))
        return;
    obfy_decode_wstr(name, enc, count, mask, step);
    SetEnvironmentVariableW(name, NULL);
    obfy_secure_zero(name, sizeof(name));
}

static void set_env_zero_w(const uint16_t *enc, size_t count, uint16_t mask, uint16_t step)
{
    wchar_t name[32];
    if (count >= sizeof(name) / sizeof(name[0]))
        return;
    obfy_decode_wstr(name, enc, count, mask, step);
    SetEnvironmentVariableW(name, L"0");
    obfy_secure_zero(name, sizeof(name));
}

static void sanitize_environment(uint32_t flags)
{
    static const uint16_t enc_env_startup_hooks[20] = {
        0x416Du, 0x423Bu, 0x43EBu, 0x4544u, 0x4610u, 0x47F4u, 0x48B4u, 0x4A65u,
        0x4BD5u, 0x4C8Du, 0x4E45u, 0x4F36u, 0x50F8u, 0x51A8u, 0x531Cu, 0x54C6u,
        0x5596u, 0x576Bu, 0x5824u, 0x59E9u
    };
    static const uint16_t enc_env_additional_deps[22] = {
        0x527Fu, 0x53D7u, 0x54A1u, 0x561Cu, 0x57EAu, 0x5958u, 0x5A36u, 0x5B87u,
        0x5D67u, 0x5EC4u, 0x5F94u, 0x616Eu, 0x62DEu, 0x63BBu, 0x651Fu, 0x66EFu,
        0x6847u, 0x6937u, 0x6A81u, 0x6C67u, 0x6D2Fu, 0x6E8Fu
    };

    clear_env_w(enc_env_startup_hooks, 20u, 0x4129u, 0x014Bu);
    clear_env_w(enc_env_additional_deps, 22u, 0x523Bu, 0x015Du);
    if ((flags & (OBFY_FLAG_ANTI_DEBUG | OBFY_FLAG_JIT_HOOK)) != 0u)
    {
        static const uint16_t enc_env_coreclr_enable_prof[24] = {
            0x630Eu, 0x64F1u, 0x667Du, 0x67E5u, 0x6952u, 0x6ACEu, 0x6BA1u, 0x6D3Bu,
            0x6E90u, 0x7008u, 0x71F6u, 0x736Au, 0x74D5u, 0x764Fu, 0x7724u, 0x78BCu,
            0x7A0Fu, 0x7B81u, 0x7D79u, 0x7EF9u, 0x806Du, 0x81DBu, 0x834Du, 0x8433u
        };
        static const uint16_t enc_env_cor_enable_prof[20] = {
            0x741Cu, 0x75ADu, 0x7737u, 0x78B7u, 0x7A2Eu, 0x7BA0u, 0x7D30u, 0x7EB6u,
            0x803Bu, 0x81BFu, 0x8322u, 0x8550u, 0x86D1u, 0x8849u, 0x89CFu, 0x8B45u,
            0x8CC3u, 0x8E5Bu, 0x8FDBu, 0x915Fu
        };
        static const uint16_t enc_env_coreclr_prof[16] = {
            0x8532u, 0x8747u, 0x88CDu, 0x8A73u, 0x8B8Eu, 0x8D28u, 0x8EA9u, 0x90CDu,
            0x9279u, 0x9392u, 0x9518u, 0x96A8u, 0x98CCu, 0x9A50u, 0x9BF6u, 0x9D18u
        };
        static const uint16_t enc_env_coreclr_prof_path[21] = {
            0x96C0u, 0x9863u, 0x9987u, 0x9B3Bu, 0x9D64u, 0x9E9Cu, 0xA02Bu, 0xA27Du,
            0xA39Bu, 0xA526u, 0xA752u, 0xA880u, 0xAA26u, 0xAC54u, 0xAD84u, 0xAF38u,
            0xB14Cu, 0xB2ECu, 0xB424u, 0xB65Au, 0xB7FFu
        };
        static const uint16_t enc_env_coreclr_prof_path_32[24] = {
            0xA7D6u, 0xA91Fu, 0xAB59u, 0xAC83u, 0xAEC2u, 0xB070u, 0xB1A5u, 0xB3EDu,
            0xB53Du, 0xB77Au, 0xB8ACu, 0xBAD8u, 0xBC10u, 0xBE58u, 0xBF8Au, 0xC1D8u,
            0xC31Au, 0xC550u, 0xC6FAu, 0xC822u, 0xCA79u, 0xCBB3u, 0xCD94u, 0xCF50u
        };
        static const uint16_t enc_env_coreclr_prof_path_64[24] = {
            0xB8E4u, 0xBA3Bu, 0xBC13u, 0xBE4Bu, 0xBF98u, 0xC1E4u, 0xC327u, 0xC51Du,
            0xC75Fu, 0xC88Eu, 0xCAE6u, 0xCC30u, 0xCE0Au, 0xD05Cu, 0xD198u, 0xD3F8u,
            0xD528u, 0xD714u, 0xD950u, 0xDA8Au, 0xDCE3u, 0xDE27u, 0xE073u, 0xE226u
        };
        static const uint16_t enc_env_cor_prof[12] = {
            0xC9FAu, 0xCBD7u, 0xCD25u, 0xCF09u, 0xD165u, 0xD346u, 0xD4BCu, 0xD694u,
            0xD8F8u, 0xDADCu, 0xDC2Au, 0xDE1Cu
        };
        static const uint16_t enc_env_cor_prof_path[17] = {
            0xDA88u, 0xDCF3u, 0xDEFFu, 0xE0C1u, 0xE2DFu, 0xE4D2u, 0xE63Eu, 0xE824u,
            0xEA1Au, 0xEC08u, 0xEE70u, 0xF074u, 0xF248u, 0xF458u, 0xF5B8u, 0xF7BEu,
            0xF993u
        };
        static const uint16_t enc_env_cor_prof_path_32[20] = {
            0xEB9Eu, 0xEDAFu, 0xEFB1u, 0xF1B9u, 0xF3B9u, 0xF5BEu, 0xF7A0u, 0xF9B4u,
            0xFBBCu, 0xFDB4u, 0xFFBEu, 0x01ACu, 0x045Eu, 0x0654u, 0x0846u, 0x0A5Eu,
            0x0C45u, 0x0E4Fu, 0x1020u, 0x1224u
        };
        static const uint16_t enc_env_cor_prof_path_64[20] = {
            0x1CB2u, 0x1F49u, 0x2149u, 0x236Fu, 0x2515u, 0x2708u, 0x2920u, 0x2BC2u,
            0x2DD0u, 0x2FE2u, 0x3186u, 0x338Au, 0x35B2u, 0x3852u, 0x3A56u, 0x3C78u,
            0x3E09u, 0x4009u, 0x425Du, 0x44B4u
        };
        static const uint16_t enc_env_complus_enable_prof[22] = {
            0x2D40u, 0x2F65u, 0x311Cu, 0x3328u, 0x35F3u, 0x37B3u, 0x399Eu, 0x3C4Bu,
            0x3E7Eu, 0x400Cu, 0x42E8u, 0x44D2u, 0x46BBu, 0x489Bu, 0x4B75u, 0x4D3Eu,
            0x4F1Cu, 0x51FCu, 0x53A8u, 0x5584u, 0x586Au, 0x5A44u
        };
        static const uint16_t enc_env_dotnet_diag_ports[22] = {
            0x3E51u, 0x4001u, 0x42D3u, 0x448Eu, 0x46BCu, 0x4966u, 0x4B34u, 0x4DE0u,
            0x4FB4u, 0x5277u, 0x5428u, 0x56E6u, 0x58AEu, 0x5A89u, 0x5D47u, 0x5F05u,
            0x61C6u, 0x638Eu, 0x6678u, 0x6822u, 0x6AFDu, 0x6CB1u
        };
        static const uint16_t enc_env_complus_diag_ports[23] = {
            0x4F64u, 0x513Du, 0x53F0u, 0x5658u, 0x583Fu, 0x5AEBu, 0x5C9Au, 0x5F6Bu,
            0x613Bu, 0x63A3u, 0x6674u, 0x6807u, 0x6AC5u, 0x6C99u, 0x6F32u, 0x71F8u,
            0x73BEu, 0x7641u, 0x783Du, 0x7AD7u, 0x7D71u, 0x7F3Au, 0x81EAu
        };
        static const uint16_t enc_env_dotnet_enable_diag[24] = {
            0x507Du, 0x52D9u, 0x54A7u, 0x571Eu, 0x59E8u, 0x5C5Eu, 0x5E38u, 0x6081u,
            0x634Fu, 0x651Fu, 0x67B9u, 0x6A54u, 0x6CF0u, 0x6EB6u, 0x7126u, 0x73CDu,
            0x766Eu, 0x7808u, 0x7AACu, 0x7D53u, 0x7F09u, 0x81B3u, 0x8454u, 0x86E7u
        };
        static const uint16_t enc_env_complus_enable_diag[25] = {
            0x6108u, 0x63F5u, 0x6664u, 0x68C8u, 0x6B6Bu, 0x6D03u, 0x6F96u, 0x720Bu,
            0x7486u, 0x775Cu, 0x79C0u, 0x7C72u, 0x7E13u, 0x808Bu, 0x8319u, 0x85A5u,
            0x885Au, 0x8ACDu, 0x8D77u, 0x8FE7u, 0x9184u, 0x9412u, 0x96BCu, 0x9927u,
            0x9BC0u
        };

        clear_env_w(enc_env_coreclr_enable_prof, 24u, 0x634Du, 0x0171u);
        clear_env_w(enc_env_cor_enable_prof, 20u, 0x745Fu, 0x0183u);
        clear_env_w(enc_env_coreclr_prof, 16u, 0x8571u, 0x0197u);
        clear_env_w(enc_env_coreclr_prof_path, 21u, 0x9683u, 0x01A9u);
        clear_env_w(enc_env_coreclr_prof_path_32, 24u, 0xA795u, 0x01BBu);
        clear_env_w(enc_env_coreclr_prof_path_64, 24u, 0xB8A7u, 0x01CDu);
        clear_env_w(enc_env_cor_prof, 12u, 0xC9B9u, 0x01DFu);
        clear_env_w(enc_env_cor_prof_path, 17u, 0xDACBu, 0x01F1u);
        clear_env_w(enc_env_cor_prof_path_32, 20u, 0xEBDDu, 0x0203u);
        clear_env_w(enc_env_cor_prof_path_64, 20u, 0x1CF1u, 0x0215u);
        clear_env_w(enc_env_complus_enable_prof, 22u, 0x2D03u, 0x0227u);
        clear_env_w(enc_env_dotnet_diag_ports, 22u, 0x3E15u, 0x0239u);
        clear_env_w(enc_env_complus_diag_ports, 23u, 0x4F27u, 0x024Bu);
        set_env_zero_w(enc_env_dotnet_enable_diag, 24u, 0x5039u, 0x025Du);
        set_env_zero_w(enc_env_complus_enable_diag, 25u, 0x614Bu, 0x026Fu);
    }
    if ((flags & OBFY_FLAG_JIT_HOOK) != 0u)
    {
        static const uint16_t enc_dotnet_jitname[14] = {
            0x455Du, 0x4691u, 0x48F7u, 0x4A26u, 0x4C68u, 0x4DA6u, 0x4FE8u, 0x5136u,
            0x5328u, 0x5572u, 0x5685u, 0x58F1u, 0x5A38u, 0x5C7Fu
        };
        static const uint16_t enc_complus_jitname[15] = {
            0x27F0u, 0x298Bu, 0x2B98u, 0x2DB6u, 0x2F9Bu, 0x327Du, 0x346Au, 0x3675u,
            0x3871u, 0x3A25u, 0x3C29u, 0x3E20u, 0x401Eu, 0x42FDu, 0x44C4u
        };
        static const uint16_t enc_dotnet_altjit[13] = {
            0x5875u, 0x59D1u, 0x5B5Fu, 0x5C36u, 0x5DA0u, 0x5F06u, 0x60E0u, 0x626Du,
            0x63F5u, 0x6572u, 0x6639u, 0x6789u, 0x6939u
        };
        static const uint16_t enc_complus_altjit[14] = {
            0x6A0Cu, 0x6C49u, 0x6DF0u, 0x6F24u, 0x7147u, 0x7297u, 0x74EAu, 0x760Fu,
            0x7846u, 0x79D2u, 0x7B01u, 0x7D66u, 0x7E8Au, 0x80EEu
        };
        static const uint16_t enc_dotnet_altjitname[17] = {
            0x71A7u, 0x7323u, 0x74A1u, 0x7630u, 0x7842u, 0x79C4u, 0x7B46u, 0x7CE3u,
            0x7E47u, 0x7FC0u, 0x8177u, 0x82AFu, 0x843Bu, 0x8596u, 0x8700u, 0x8887u,
            0x8A16u
        };
        static const uint16_t enc_complus_altjitname[18] = {
            0x82D6u, 0x84C7u, 0x8636u, 0x883Eu, 0x8A0Du, 0x8C21u, 0x8E34u, 0x9065u,
            0x926Cu, 0x944Cu, 0x9667u, 0x984Cu, 0x9990u, 0x9B98u, 0x9D91u, 0x9FB3u,
            0xA1A8u, 0xA3DDu
        };
        wchar_t name[20];
        obfy_decode_wstr(name, enc_dotnet_jitname, 14u, 0x4519u, 0x01C5u);
        SetEnvironmentVariableW(name, NULL);
        obfy_decode_wstr(name, enc_complus_jitname, 15u, 0x27B3u, 0x0211u);
        SetEnvironmentVariableW(name, NULL);
        obfy_decode_wstr(name, enc_dotnet_altjit, 13u, 0x5831u, 0x016Du);
        SetEnvironmentVariableW(name, NULL);
        obfy_decode_wstr(name, enc_complus_altjit, 14u, 0x6A4Fu, 0x01B7u);
        SetEnvironmentVariableW(name, NULL);
        obfy_decode_wstr(name, enc_dotnet_altjitname, 17u, 0x71E3u, 0x0189u);
        SetEnvironmentVariableW(name, NULL);
        obfy_decode_wstr(name, enc_complus_altjitname, 18u, 0x8295u, 0x01F3u);
        SetEnvironmentVariableW(name, NULL);
        obfy_secure_zero(name, sizeof(name));
    }
    if ((flags & OBFY_FLAG_SELF_CONTAINED) != 0u)
    {
        static const uint16_t enc_dotnet_root[11] = {
            0x3A53u, 0x3B0Du, 0x3C39u, 0x3DD6u, 0x3E86u, 0x3FBAu, 0x4146u, 0x4216u, 0x4320u, 0x44D5u, 0x4591u
        };
        static const uint16_t enc_dotnet_root_x64[15] = {
            0x4B6Du, 0x4CC9u, 0x4DB7u, 0x4F0Eu, 0x50D8u, 0x51AEu, 0x5308u, 0x54E6u,
            0x565Eu, 0x5721u, 0x589Fu, 0x5A77u, 0x5BDDu, 0x5CD4u, 0x5E0Bu
        };
        static const uint16_t enc_dotnet_root_arm64[17] = {
            0x5C7Fu, 0x5DE1u, 0x5F75u, 0x60DAu, 0x6242u, 0x632Eu, 0x64B2u, 0x6632u,
            0x679Cu, 0x6909u, 0x6AEDu, 0x6C73u, 0x6DDEu, 0x6F40u, 0x70C8u, 0x71CEu,
            0x735Fu
        };
        static const uint16_t enc_dotnet_root_x86[16] = {
            0x6D09u, 0x6E91u, 0x703Bu, 0x724Eu, 0x73D4u, 0x7576u, 0x76ECu, 0x7816u,
            0x799Au, 0x7B29u, 0x7CA3u, 0x7EA0u, 0x8061u, 0x8192u, 0x830Du, 0x84E5u
        };
        static const uint16_t enc_multilevel_lookup[24] = {
            0x7E1Bu, 0x805Du, 0x8191u, 0x8336u, 0x856Eu, 0x868Au, 0x88CEu, 0x8A09u,
            0x8BA2u, 0x8DE6u, 0x8F09u, 0x9159u, 0x928Fu, 0x9433u, 0x967Fu, 0x9799u,
            0x99C3u, 0x9B1Du, 0x9CB9u, 0x9EE7u, 0xA014u, 0xA245u, 0xA394u, 0xA524u
        };
        wchar_t name[28];
        obfy_decode_wstr(name, enc_dotnet_root, 11u, 0x3A17u, 0x012Bu);
        SetEnvironmentVariableW(name, NULL);
        obfy_decode_wstr(name, enc_dotnet_root_x64, 15u, 0x4B29u, 0x015Du);
        SetEnvironmentVariableW(name, NULL);
        obfy_decode_wstr(name, enc_dotnet_root_arm64, 17u, 0x5C3Bu, 0x0173u);
        SetEnvironmentVariableW(name, NULL);
        obfy_decode_wstr(name, enc_dotnet_root_x86, 16u, 0x6D4Du, 0x0191u);
        SetEnvironmentVariableW(name, NULL);
        obfy_decode_wstr(name, enc_multilevel_lookup, 24u, 0x7E5Fu, 0x01B3u);
        SetEnvironmentVariableW(name, L"0");
        obfy_secure_zero(name, sizeof(name));
    }
}

static int load_and_run(
    uint8_t *plain,
    int32_t plain_len,
    const uint8_t expected_cfg_sha256[OBFY_HASH_SIZE],
    uint32_t flags,
    uint8_t host_digest[OBFY_HASH_SIZE],
    const wchar_t *bundle_root)
{
    char_t *hostfxr_path = NULL;
    size_t path_size = OBFY_PATH_CCH;
    HMODULE hostfxr = NULL;
    hostfxr_initialize_for_runtime_config_fn init_fn;
    hostfxr_get_runtime_delegate_fn get_delegate_fn;
    hostfxr_close_fn close_fn = NULL;
    hostfxr_set_runtime_property_value_fn set_prop_fn;
    struct hostfxr_initialize_parameters params;
    wchar_t *host_path = NULL;
    wchar_t *app_base = NULL;
    wchar_t *cfg = NULL;
    wchar_t *dotnet_root = NULL;
    HANDLE cfg_lock_handle = INVALID_HANDLE_VALUE;
    uint8_t actual_cfg_sha256[OBFY_HASH_SIZE];
    size_t k;
    DWORD n;
    hostfxr_handle ctx = NULL;
    load_assembly_bytes_fn load_bytes = NULL;
    get_function_pointer_fn get_fn = NULL;
    HMODULE self;
    HRSRC res;
    HGLOBAL glob;
    DWORD res_size;
    const void *res_ptr;
    const uint8_t *bs_blob = NULL;
    const uint8_t *bs_nonce = NULL;
    const uint8_t *bs_tag = NULL;
    const uint8_t *bs_cipher = NULL;
    uint32_t bs_cipher_len = 0u;
    uint8_t bs_key[OBFY_KEY_SIZE];
    uint8_t *bs_plain = NULL;
    uint32_t bs_plain_len = 0u;
    int bs_decrypted = 0;
    int load_rc = 0;
    obfy_run_fn run = NULL;
    uint8_t *pe_ptr = plain;
    int32_t pe_len = plain_len;
    int32_t rc;
    int32_t result;
    int exit_code = 1;

    static const uint16_t enc_bootstrap[9] = {
        0x5A7Eu, 0x5B16u, 0x5C39u, 0x5DC7u, 0x5EE3u, 0x5F99u, 0x60B8u, 0x6246u, 0x6374u
    };
    static const uint16_t enc_type_name[50] = {
        0x7C0Eu, 0x7E1Au, 0x80C9u, 0x829Fu, 0x8533u, 0x8706u, 0x89FEu, 0x8BACu, 0x8D8Du, 0x9059u,
        0x920Au, 0x94FBu, 0x96FBu, 0x995Cu, 0x9B22u, 0x9D19u, 0x9FDAu, 0xA18Du, 0xA47Bu, 0xA614u,
        0xA8E2u, 0xAAABu, 0xAC8Fu, 0xAF41u, 0xB11Du, 0xB3D2u, 0xB5B6u, 0xB87Eu, 0xBA69u, 0xBC5Cu,
        0xBEFCu, 0xC088u, 0xC347u, 0xC521u, 0xC7A1u, 0xC996u, 0xCB9Cu, 0xCE57u, 0xD000u, 0xD2C7u,
        0xD4BDu, 0xD752u, 0xD928u, 0xDB11u, 0xDDC1u, 0xDF9Fu, 0xE257u, 0xE428u, 0xE6F0u, 0xE8B8u
    };
    static const uint16_t enc_method_name[13] = {
        0x4EDCu, 0x506Eu, 0x51E3u, 0x5287u, 0x5427u, 0x5591u, 0x570Au, 0x5889u, 0x5A3Eu, 0x5BB0u,
        0x5D1Fu, 0x5EB3u, 0x6051u
    };
    static const uint16_t enc_set_native_vm_name[21] = {
        0x5B6Eu, 0x5CD6u, 0x5E21u, 0x5FA3u, 0x613Du, 0x6361u, 0x64F0u, 0x664Du, 0x67DCu, 0x6928u,
        0x6A8Cu, 0x6C17u, 0x6E71u, 0x6FD6u, 0x714Au, 0x72CAu, 0x7438u, 0x7592u, 0x7712u, 0x795Cu,
        0x7AF0u
    };
    wchar_t bootstrap_name[10];
    wchar_t type_name[51];
    wchar_t method_name[14];
    wchar_t set_native_vm_name[22];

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

#if defined(_M_X64) || defined(_M_ARM64)
    if ((flags & OBFY_FLAG_JIT_HOOK) != 0u &&
        !parse_jit_table(pe_ptr, (uint32_t)pe_len, &pe_ptr, &pe_len))
    {
        invalid_payload();
        goto cleanup;
    }
#else
    if ((flags & OBFY_FLAG_JIT_HOOK) != 0u)
    {
        invalid_payload();
        goto cleanup;
    }
#endif

    static const uint8_t enc_err_oom[34] = {
        0x1Cu, 0x0Eu, 0xF1u, 0xDEu, 0xBDu, 0x9Fu, 0x3Eu, 0x29u, 0x0Bu, 0xF4u, 0xDEu, 0xEDu,
        0x96u, 0x72u, 0x5Fu, 0x35u, 0x19u, 0xFBu, 0xF8u, 0xC5u, 0x67u, 0x5Eu, 0x3Au, 0x51u,
        0xFBu, 0xD1u, 0xFAu, 0x90u, 0x45u, 0x2Eu, 0x09u, 0xFBu, 0xD5u, 0xE1u
    };
    static const uint8_t enc_err_cfg_resolve[66] = {
        0x0Eu, 0x18u, 0xF7u, 0xC4u, 0xAFu, 0x81u, 0x20u, 0x73u, 0x59u, 0x22u, 0x18u, 0xA7u,
        0xC4u, 0xDCu, 0xB1u, 0x9Fu, 0x6Bu, 0x4Du, 0x7Eu, 0x7Fu, 0x19u, 0xFAu, 0xC5u, 0xA7u,
        0x82u, 0x21u, 0x72u, 0x58u, 0x26u, 0x4Du, 0xFAu, 0xC6u, 0xCDu, 0xB6u, 0x98u, 0x79u,
        0x4Fu, 0x65u, 0x13u, 0x12u, 0xF4u, 0xDDu, 0xA5u, 0x89u, 0x65u, 0x3Du, 0x16u, 0x21u,
        0x1Bu, 0xE7u, 0xD0u, 0xD6u, 0xB7u, 0x90u, 0x73u, 0x44u, 0x28u, 0x07u, 0x15u, 0xF0u,
        0x9Cu, 0xA7u, 0x9Bu, 0x6Cu, 0x70u, 0x17u
    };
    static const uint8_t enc_err_cfg_missing[84] = {
        0x21u, 0xF7u, 0xD8u, 0x8Bu, 0x60u, 0x4Eu, 0x6Fu, 0x1Cu, 0xF6u, 0xCDu, 0x97u, 0x28u,
        0x4Bu, 0x33u, 0x1Eu, 0xF0u, 0xA4u, 0x82u, 0x31u, 0x10u, 0x26u, 0x13u, 0xFDu, 0xA8u,
        0x80u, 0x60u, 0x54u, 0x78u, 0x53u, 0xD0u, 0xB2u, 0x82u, 0x65u, 0x5Fu, 0x36u, 0xE5u,
        0xC6u, 0xA5u, 0x81u, 0x72u, 0x50u, 0x39u, 0xADu, 0xC2u, 0xBEu, 0x9Du, 0x79u, 0x1Cu,
        0x08u, 0xF5u, 0x8Bu, 0xBDu, 0x9Cu, 0x69u, 0x4Cu, 0x0Du, 0xE7u, 0xC9u, 0xFDu, 0xD8u,
        0x5Eu, 0x2Du, 0x17u, 0xF5u, 0x91u, 0xBFu, 0x8Fu, 0x00u, 0x2Bu, 0x0Fu, 0xF7u, 0xC0u,
        0xF9u, 0x8Au, 0x4Cu, 0x68u, 0x19u, 0xFAu, 0xD2u, 0xFCu, 0x44u, 0x7Eu, 0x0Eu, 0x5Eu
    };
    static const uint8_t enc_err_cfg_verify[65] = {
        0xD3u, 0xFBu, 0xD2u, 0xA3u, 0xBAu, 0x92u, 0x2Du, 0x4Cu, 0x54u, 0x21u, 0x1Du, 0xA0u,
        0xF1u, 0xCFu, 0xACu, 0xB0u, 0x96u, 0x6Eu, 0x1Bu, 0x18u, 0x2Cu, 0x09u, 0x08u, 0xF8u,
        0xCFu, 0xE2u, 0xB7u, 0x9Fu, 0x73u, 0x3Eu, 0x43u, 0x29u, 0x11u, 0x13u, 0xF7u, 0xD1u,
        0x9Fu, 0xA5u, 0x84u, 0x66u, 0x77u, 0x5Bu, 0x27u, 0x07u, 0x57u, 0xA0u, 0xD7u, 0xC9u,
        0xBDu, 0x9Eu, 0x68u, 0x75u, 0x4Au, 0x25u, 0x32u, 0x1Au, 0xEDu, 0xCBu, 0xDEu, 0xFEu,
        0x8Du, 0x8Du, 0x7Au, 0x42u, 0x6Du
    };
    static const uint8_t enc_err_cfg_integrity[71] = {
        0xC5u, 0xDFu, 0x84u, 0x7Bu, 0x5Cu, 0x06u, 0xABu, 0xDCu, 0xB2u, 0x75u, 0x5Bu, 0x78u,
        0xE7u, 0xCBu, 0xBAu, 0x90u, 0x40u, 0x2Au, 0x4Du, 0x80u, 0xBAu, 0x9Bu, 0x79u, 0x28u,
        0x04u, 0xF8u, 0xD8u, 0xC8u, 0x3Fu, 0x48u, 0x16u, 0xE2u, 0xC1u, 0xB7u, 0x6Au, 0x55u,
        0x3Au, 0xEDu, 0xC5u, 0xB2u, 0x94u, 0x41u, 0x61u, 0x12u, 0xD2u, 0xA5u, 0x9Du, 0x3Cu,
        0x2Cu, 0x00u, 0xE3u, 0xA5u, 0x8Eu, 0x60u, 0x52u, 0x10u, 0xF4u, 0x96u, 0xBCu, 0x60u,
        0x54u, 0x39u, 0xE8u, 0x8Cu, 0xB3u, 0x9Fu, 0x4Eu, 0x3Cu, 0x1Cu, 0xC6u, 0xE5u
    };
    static const uint8_t enc_err_runtime_missing[38] = {
        0xF7u, 0xA5u, 0x82u, 0x95u, 0x7Eu, 0x5Cu, 0x75u, 0x1Au, 0xE0u, 0xDFu, 0xBDu, 0xC6u,
        0x65u, 0x41u, 0x54u, 0x36u, 0x12u, 0xF0u, 0x8Bu, 0xEEu, 0x99u, 0x7Du, 0x4Bu, 0x36u,
        0x36u, 0x11u, 0xFCu, 0x96u, 0xBDu, 0x9Fu, 0x79u, 0x0Au, 0x21u, 0x0Bu, 0xF4u, 0xF0u,
        0xDFu, 0xF6u
    };
    static const uint8_t enc_err_bundled_missing[46] = {
        0xE9u, 0x85u, 0x6Cu, 0x51u, 0x00u, 0xF4u, 0x9Bu, 0x8Eu, 0x7Eu, 0x4Fu, 0x13u, 0xB2u,
        0xDBu, 0x89u, 0x7Au, 0x52u, 0x0Cu, 0xF0u, 0x85u, 0xCAu, 0x77u, 0x35u, 0x05u, 0xF2u,
        0xADu, 0x89u, 0x73u, 0x62u, 0x1Fu, 0xEDu, 0xADu, 0x9Au, 0x70u, 0x29u, 0x0Au, 0xBAu,
        0xABu, 0x9Fu, 0x6Fu, 0x66u, 0x17u, 0xF3u, 0xB2u, 0x9Cu, 0x79u, 0x66u
    };
    static const uint8_t enc_err_init_rc[96] = {
        0x9Bu, 0x8Bu, 0x6Au, 0x43u, 0x22u, 0x02u, 0xA5u, 0xCCu, 0xACu, 0x91u, 0x75u, 0x00u,
        0x59u, 0x3Fu, 0x14u, 0xF0u, 0xDEu, 0xBEu, 0xC3u, 0x38u, 0x54u, 0x39u, 0x00u, 0xF8u,
        0xD7u, 0xF2u, 0x9Fu, 0x7Fu, 0x5Bu, 0x6Eu, 0x04u, 0xE2u, 0xC2u, 0xBEu, 0x80u, 0x69u,
        0x4Bu, 0x2Fu, 0x1Fu, 0xE1u, 0x83u, 0xB0u, 0x94u, 0x6Eu, 0x6Bu, 0x57u, 0x30u, 0x19u,
        0xBBu, 0x92u, 0xB1u, 0x97u, 0x64u, 0x42u, 0x33u, 0x0Cu, 0xE1u, 0x92u, 0xA3u, 0x93u,
        0x32u, 0x0Bu, 0x29u, 0x45u, 0xA5u, 0x8Au, 0x80u, 0x86u, 0x74u, 0x52u, 0x24u, 0x08u,
        0xEFu, 0x82u, 0x8Cu, 0x89u, 0x9Cu, 0x6Cu, 0x52u, 0x2Fu, 0x14u, 0xFCu, 0xCDu, 0xF6u,
        0xB9u, 0x53u, 0x61u, 0x17u, 0x1Cu, 0xE0u, 0xD4u, 0xFEu, 0xAEu, 0x7Eu, 0x5Du, 0x62u
    };
    static const uint8_t enc_err_app_base[61] = {
        0x8Du, 0x9Fu, 0x7Cu, 0x2Bu, 0x04u, 0xE6u, 0x83u, 0xACu, 0x8Au, 0x75u, 0x53u, 0x68u,
        0x0Fu, 0xEBu, 0xC2u, 0xA0u, 0x88u, 0x6Au, 0x15u, 0x70u, 0x12u, 0xFDu, 0xC6u, 0xB8u,
        0x91u, 0x36u, 0x59u, 0x37u, 0x0Du, 0xBAu, 0xC8u, 0xB9u, 0x89u, 0x3Eu, 0x7Eu, 0x30u,
        0xD1u, 0xFDu, 0x80u, 0xABu, 0x4Bu, 0x72u, 0x02u, 0x30u, 0xDDu, 0xF5u, 0x89u, 0xADu,
        0x5Eu, 0x6Bu, 0x10u, 0x34u, 0xD8u, 0xE0u, 0x96u, 0xB7u, 0x41u, 0x79u, 0x05u, 0x21u,
        0xB7u
    };
    static const uint8_t enc_err_delegates[55] = {
        0xBFu, 0x65u, 0x7Au, 0x45u, 0x26u, 0x3Cu, 0x4Du, 0xEAu, 0xF8u, 0xDFu, 0xB5u, 0xF6u,
        0x8Du, 0x61u, 0x7Cu, 0x46u, 0x5Au, 0x30u, 0x53u, 0x5Eu, 0xF0u, 0xC7u, 0xC8u, 0xBEu,
        0x83u, 0xDCu, 0x7Fu, 0x49u, 0x4Fu, 0x70u, 0x0Au, 0x18u, 0xFBu, 0xC5u, 0xD0u, 0xA0u,
        0xC3u, 0x90u, 0x62u, 0x51u, 0x43u, 0x2Au, 0x19u, 0x04u, 0xABu, 0xC4u, 0xD0u, 0xA6u,
        0xBAu, 0x93u, 0x68u, 0x6Au, 0x56u, 0x3Bu, 0x73u
    };
    static const uint8_t enc_err_bootstrap_missing[38] = {
        0x43u, 0x21u, 0x0Eu, 0xF1u, 0xA2u, 0x90u, 0x01u, 0x26u, 0x14u, 0xDBu, 0xA1u, 0x22u,
        0x49u, 0x3Du, 0xE0u, 0xDAu, 0x86u, 0x74u, 0x07u, 0x4Au, 0xF5u, 0xABu, 0x9Eu, 0x6Au,
        0x38u, 0x0Cu, 0xD7u, 0xB3u, 0x8Fu, 0x0Cu, 0x34u, 0xEFu, 0xC0u, 0x93u, 0x64u, 0x54u,
        0x00u, 0xBAu
    };
    static const uint8_t enc_err_runtime_init[49] = {
        0x77u, 0x39u, 0xEAu, 0xD1u, 0x8Eu, 0x78u, 0x6Du, 0x16u, 0xC0u, 0x93u, 0x65u, 0x62u,
        0x15u, 0xC5u, 0xBCu, 0x6Au, 0x52u, 0x0Cu, 0xA3u, 0xEAu, 0x89u, 0x59u, 0x33u, 0xFAu,
        0xD6u, 0x9Du, 0x44u, 0x72u, 0xEAu, 0xDAu, 0x8Cu, 0x62u, 0x2Eu, 0x19u, 0xC5u, 0xB3u,
        0x71u, 0x5Du, 0x19u, 0xF7u, 0xA0u, 0x6Eu, 0x11u, 0x07u, 0xE1u, 0xB6u, 0x9Au, 0x54u,
        0x79u
    };

    hostfxr_path = (char_t *)calloc(OBFY_PATH_CCH, sizeof(char_t));
    host_path = (wchar_t *)calloc(OBFY_PATH_CCH, sizeof(wchar_t));
    app_base = (wchar_t *)calloc(OBFY_PATH_CCH, sizeof(wchar_t));
    cfg = (wchar_t *)calloc(OBFY_PATH_CCH, sizeof(wchar_t));
    dotnet_root = (wchar_t *)calloc(OBFY_PATH_CCH, sizeof(wchar_t));
    if (!hostfxr_path || !host_path || !app_base || !cfg || !dotnet_root)
    {
        host_failed_enc(enc_err_oom, sizeof(enc_err_oom), 0x4Cu, 0x23u);
        goto cleanup;
    }

    if (!runtimeconfig_path(cfg, OBFY_PATH_CCH))
    {
        host_failed_enc(enc_err_cfg_resolve, sizeof(enc_err_cfg_resolve), 0x5Eu, 0x1Bu);
        goto cleanup;
    }
    if (GetFileAttributesW(cfg) == INVALID_FILE_ATTRIBUTES)
    {
        host_failed_enc(enc_err_cfg_missing, sizeof(enc_err_cfg_missing), 0x71u, 0x25u);
        goto cleanup;
    }
    if ((flags & OBFY_FLAG_VERIFY_RUNTIMECONFIG) != 0u)
    {
        if (!compute_file_sha256(cfg, actual_cfg_sha256, &cfg_lock_handle))
        {
            host_failed_enc(enc_err_cfg_verify, sizeof(enc_err_cfg_verify), 0x83u, 0x17u);
            goto cleanup;
        }
        if (!obfy_ct_equal(actual_cfg_sha256, expected_cfg_sha256, OBFY_HASH_SIZE))
        {
            obfy_secure_zero(actual_cfg_sha256, sizeof(actual_cfg_sha256));
            host_failed_enc(enc_err_cfg_integrity, sizeof(enc_err_cfg_integrity), 0x95u, 0x29u);
            goto cleanup;
        }
        obfy_secure_zero(actual_cfg_sha256, sizeof(actual_cfg_sha256));
    }

    n = GetModuleFileNameW(NULL, host_path, OBFY_PATH_CCH);
    if (n == 0 || n >= OBFY_PATH_CCH)
    {
        host_failed_enc(enc_err_runtime_missing, sizeof(enc_err_runtime_missing), 0xA7u, 0x1Du);
        goto cleanup;
    }
    if (!exe_directory(app_base, OBFY_PATH_CCH))
    {
        host_failed_enc(enc_err_runtime_missing, sizeof(enc_err_runtime_missing), 0xA7u, 0x1Du);
        goto cleanup;
    }

    if ((flags & OBFY_FLAG_SINGLE_FILE_BUNDLE) != 0u)
    {
        static const uint16_t enc_dotnet_root_env[11] = {
            0x3A53u, 0x3B0Du, 0x3C39u, 0x3DD6u, 0x3E86u, 0x3FBAu, 0x4146u, 0x4216u, 0x4320u, 0x44D5u, 0x4591u
        };
        wchar_t dotnet_root_env[12];
        if (bundle_root == NULL ||
            bundle_root[0] == L'\0' ||
            !resolve_hostfxr_in_root_w(bundle_root, hostfxr_path, OBFY_PATH_CCH, dotnet_root, OBFY_PATH_CCH))
        {
            host_failed_enc(enc_err_bundled_missing, sizeof(enc_err_bundled_missing), 0xB9u, 0x2Bu);
            goto cleanup;
        }

        obfy_decode_wstr(dotnet_root_env, enc_dotnet_root_env, 11u, 0x3A17u, 0x012Bu);
        SetEnvironmentVariableW(dotnet_root_env, dotnet_root);
        obfy_secure_zero(dotnet_root_env, sizeof(dotnet_root_env));

        hostfxr = LoadLibraryExW(
            hostfxr_path,
            NULL,
            LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR | LOAD_LIBRARY_SEARCH_SYSTEM32);
        if (!hostfxr)
        {
            host_failed_enc(enc_err_bundled_missing, sizeof(enc_err_bundled_missing), 0xB9u, 0x2Bu);
            goto cleanup;
        }
    }
    else if ((flags & OBFY_FLAG_SELF_CONTAINED) != 0u)
    {
        if (!resolve_self_contained_hostfxr(app_base, hostfxr_path, OBFY_PATH_CCH, dotnet_root, OBFY_PATH_CCH))
        {
            host_failed_enc(enc_err_bundled_missing, sizeof(enc_err_bundled_missing), 0xB9u, 0x2Bu);
            goto cleanup;
        }

        hostfxr = LoadLibraryExW(
            hostfxr_path,
            NULL,
            LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR | LOAD_LIBRARY_SEARCH_SYSTEM32);
        if (!hostfxr)
        {
            host_failed_enc(enc_err_bundled_missing, sizeof(enc_err_bundled_missing), 0xB9u, 0x2Bu);
            goto cleanup;
        }
    }
    else
    {
        if (get_hostfxr_path(hostfxr_path, &path_size, NULL) != 0)
        {
            host_failed_enc(enc_err_runtime_missing, sizeof(enc_err_runtime_missing), 0xA7u, 0x1Du);
            goto cleanup;
        }

        hostfxr = LoadLibraryW(hostfxr_path);
        if (!hostfxr)
        {
            host_failed_enc(enc_err_runtime_missing, sizeof(enc_err_runtime_missing), 0xA7u, 0x1Du);
            goto cleanup;
        }
    }

    init_fn = (hostfxr_initialize_for_runtime_config_fn)GetProcAddress(
        hostfxr, "hostfxr_initialize_for_runtime_config");
    get_delegate_fn = (hostfxr_get_runtime_delegate_fn)GetProcAddress(
        hostfxr, "hostfxr_get_runtime_delegate");
    close_fn = (hostfxr_close_fn)GetProcAddress(hostfxr, "hostfxr_close");
    set_prop_fn = (hostfxr_set_runtime_property_value_fn)GetProcAddress(
        hostfxr, "hostfxr_set_runtime_property_value");
    if (!init_fn || !get_delegate_fn || !close_fn || !set_prop_fn)
    {
        host_failed_enc(enc_err_runtime_missing, sizeof(enc_err_runtime_missing), 0xA7u, 0x1Du);
        goto cleanup;
    }

    if ((flags & OBFY_FLAG_ANTI_DEBUG) != 0u)
    {
        uintptr_t fxr_start = 0u, fxr_end = 0u;
        if (get_module_text_bounds(hostfxr, &fxr_start, &fxr_end))
        {
            if (((uintptr_t)init_fn >= fxr_start && (uintptr_t)init_fn < fxr_end &&
                 is_suspicious_prologue((const uint8_t *)init_fn, (size_t)(fxr_end - (uintptr_t)init_fn))) ||
                ((uintptr_t)get_delegate_fn >= fxr_start && (uintptr_t)get_delegate_fn < fxr_end &&
                 is_suspicious_prologue((const uint8_t *)get_delegate_fn, (size_t)(fxr_end - (uintptr_t)get_delegate_fn))))
            {
                invalid_payload();
                goto cleanup;
            }
        }
    }

    params.size = sizeof(params);
    params.host_path = host_path;
    params.dotnet_root = (flags & OBFY_FLAG_SELF_CONTAINED) != 0u ? dotnet_root : NULL;

    rc = init_fn(cfg, &params, &ctx);
    if (cfg_lock_handle != INVALID_HANDLE_VALUE)
    {
        CloseHandle(cfg_lock_handle);
        cfg_lock_handle = INVALID_HANDLE_VALUE;
    }
    if (rc < 0 || ctx == NULL)
    {
        host_failed_rc_enc(enc_err_init_rc, sizeof(enc_err_init_rc), 0xCBu, 0x1Fu, rc);
        goto cleanup;
    }

    /* Component hosting does not set the app base to the EXE directory. */
    if (set_prop_fn(ctx, L"APP_CONTEXT_BASE_DIRECTORY", app_base) != 0)
    {
        host_failed_enc(enc_err_app_base, sizeof(enc_err_app_base), 0xDDu, 0x21u);
        goto cleanup;
    }

    /* Release path buffers before running the managed payload so it gets full stack/heap headroom. */
    free_path_buffers(&hostfxr_path, &host_path, &app_base, &cfg, &dotnet_root);

    if (get_delegate_fn(ctx, hdt_load_assembly_bytes, (void **)&load_bytes) != 0 ||
        get_delegate_fn(ctx, hdt_get_function_pointer, (void **)&get_fn) != 0 ||
        !load_bytes || !get_fn)
    {
        host_failed_enc(enc_err_delegates, sizeof(enc_err_delegates), 0xEFu, 0x15u);
        goto cleanup;
    }

    self = GetModuleHandleW(NULL);
    obfy_decode_wstr(bootstrap_name, enc_bootstrap, 9u, 0x5A3Cu, 0x011Du);
    res = FindResourceW(self, bootstrap_name, RT_RCDATA);
    obfy_secure_zero(bootstrap_name, sizeof(bootstrap_name));
    if (!res)
    {
        host_failed_enc(enc_err_bootstrap_missing, sizeof(enc_err_bootstrap_missing), 0x13u, 0x2Du);
        goto cleanup;
    }

    glob = LoadResource(self, res);
    res_size = SizeofResource(self, res);
    res_ptr = LockResource(glob);
    if (!glob || !res_ptr || res_size <= OBFY_BOOTSTRAP_HEADER_SIZE || res_size > (DWORD)INT32_MAX)
    {
        host_failed_enc(enc_err_bootstrap_missing, sizeof(enc_err_bootstrap_missing), 0x13u, 0x2Du);
        goto cleanup;
    }

    bs_blob = (const uint8_t *)res_ptr;
    bs_nonce = bs_blob;
    bs_tag = bs_blob + OBFY_NONCE_SIZE;
    bs_cipher = bs_blob + OBFY_BOOTSTRAP_HEADER_SIZE;
    bs_cipher_len = (uint32_t)res_size - OBFY_BOOTSTRAP_HEADER_SIZE;

    for (k = 0; k < OBFY_KEY_SIZE; k++)
    {
        bs_key[k] = (uint8_t)(OBFY_BS_SHARE_A[k] ^
                              OBFY_BS_SHARE_B[k] ^
                              bs_nonce[k % OBFY_NONCE_SIZE] ^
                              (uint8_t)((k * 53u + 0xA7u) & 0xFFu));
    }

    bs_decrypted = decrypt_aes256_gcm(
        bs_key,
        bs_nonce,
        bs_nonce,
        OBFY_NONCE_SIZE,
        bs_tag,
        bs_cipher,
        bs_cipher_len,
        &bs_plain,
        &bs_plain_len);
    SecureZeroMemory(bs_key, sizeof(bs_key));
    if (!bs_decrypted || bs_plain == NULL || bs_plain_len == 0u)
    {
        host_failed_enc(enc_err_bootstrap_missing, sizeof(enc_err_bootstrap_missing), 0x13u, 0x2Du);
        goto cleanup;
    }

    load_rc = load_bytes(bs_plain, (size_t)bs_plain_len, NULL, 0, NULL, NULL);
    SecureZeroMemory(bs_plain, (size_t)bs_plain_len);
    HeapFree(GetProcessHeap(), 0, bs_plain);
    bs_plain = NULL;
    bs_plain_len = 0u;
    if (load_rc != 0)
    {
        host_failed_enc(enc_err_bootstrap_missing, sizeof(enc_err_bootstrap_missing), 0x13u, 0x2Du);
        goto cleanup;
    }

    obfy_decode_wstr(type_name, enc_type_name, 50u, 0x7C41u, 0x0237u);
    obfy_decode_wstr(method_name, enc_method_name, 13u, 0x4E93u, 0x0179u);
    rc = get_fn(
        type_name,
        method_name,
        UNMANAGEDCALLERSONLY_METHOD,
        NULL,
        NULL,
        (void **)&run);
    obfy_secure_zero(method_name, sizeof(method_name));
    if (rc != 0 || !run)
    {
        obfy_secure_zero(type_name, sizeof(type_name));
        host_failed_enc(enc_err_bootstrap_missing, sizeof(enc_err_bootstrap_missing), 0x13u, 0x2Du);
        goto cleanup;
    }

#if defined(_M_X64) || defined(_M_ARM64)
    if ((flags & OBFY_FLAG_JIT_HOOK) != 0u && g_jit_entry_count > 0u && !install_jit_hook(get_fn, type_name, flags))
    {
        obfy_secure_zero(type_name, sizeof(type_name));
        host_failed_enc(enc_err_runtime_init, sizeof(enc_err_runtime_init), 0x27u, 0x31u);
        goto cleanup;
    }
#endif
    if ((flags & OBFY_FLAG_NATIVE_VM) != 0u && obfy_vm_is_loaded())
    {
        obfy_set_native_vm_fn set_vm_fn = NULL;
        obfy_decode_wstr(set_native_vm_name, enc_set_native_vm_name, 21u, 0x5B21u, 0x0193u);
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
            host_failed_enc(enc_err_bootstrap_missing, sizeof(enc_err_bootstrap_missing), 0x13u, 0x2Du);
            goto cleanup;
        }
        set_vm_fn((void *)obfy_vm_execute);
    }
    obfy_secure_zero(type_name, sizeof(type_name));

    result = (int32_t)run(pe_ptr, pe_len, host_digest, (int)OBFY_HASH_SIZE);
    obfy_secure_zero(plain, (size_t)plain_len);
    exit_code = (int)result;

cleanup:
    obfy_vm_unload();
#if defined(_M_X64) || defined(_M_ARM64)
    cleanup_jit_hook();
#endif
    if (bs_plain != NULL)
    {
        SecureZeroMemory(bs_plain, (size_t)bs_plain_len);
        HeapFree(GetProcessHeap(), 0, bs_plain);
        bs_plain = NULL;
        bs_plain_len = 0u;
    }
    if (cfg_lock_handle != INVALID_HANDLE_VALUE)
    {
        CloseHandle(cfg_lock_handle);
        cfg_lock_handle = INVALID_HANDLE_VALUE;
    }
    free_path_buffers(&hostfxr_path, &host_path, &app_base, &cfg, &dotnet_root);
    if (ctx != NULL && close_fn != NULL)
        close_fn(ctx);
    if (ctx == NULL && hostfxr != NULL)
        FreeLibrary(hostfxr);
    return exit_code;
}

int wmain(int argc, wchar_t **argv)
{
    wchar_t *exe_path = NULL;
    DWORD n;
    HANDLE file;
    LARGE_INTEGER li;
    uint64_t size;
    uint64_t overlay_offset;
    LARGE_INTEGER off;
    ObfyOverlayHeader hdr;
    uint32_t payload_len = 0;
    uint32_t saved_flags = 0;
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
    uint32_t plain_len = 0;
    int decrypted;
    int rc;

    /* Args are read in PackedBootstrap via GetCommandLineArgs, not wmain. */
    (void)argc;
    (void)argv;

    exe_path = (wchar_t *)calloc(OBFY_PATH_CCH, sizeof(wchar_t));
    if (!exe_path)
        return invalid_payload();

    n = GetModuleFileNameW(NULL, exe_path, OBFY_PATH_CCH);
    if (n == 0 || n >= OBFY_PATH_CCH)
    {
        free(exe_path);
        return invalid_payload();
    }

    file = CreateFileW(
        exe_path,
        GENERIC_READ,
        FILE_SHARE_READ,
        NULL,
        OPEN_EXISTING,
        FILE_ATTRIBUTE_NORMAL,
        NULL);
    free(exe_path);
    exe_path = NULL;
    if (file == INVALID_HANDLE_VALUE)
        return invalid_payload();

    if (!GetFileSizeEx(file, &li) || li.QuadPart < 0)
    {
        CloseHandle(file);
        return invalid_payload();
    }
    size = (uint64_t)li.QuadPart;

    overlay_offset = ObfyOverlayOffset;
    if (obfy_overlay_is_unpatched(overlay_offset) ||
        overlay_offset > (uint64_t)INT64_MAX ||
        overlay_offset > size ||
        size - overlay_offset < OBFY_HEADER_SIZE)
    {
        CloseHandle(file);
        return invalid_payload();
    }

    off.QuadPart = (LONGLONG)overlay_offset;
    if (!SetFilePointerEx(file, off, NULL, FILE_BEGIN))
    {
        CloseHandle(file);
        return invalid_payload();
    }

    if (!read_exact(file, &hdr, (uint32_t)sizeof(hdr)))
    {
        obfy_secure_zero(&hdr, sizeof(hdr));
        CloseHandle(file);
        return invalid_payload();
    }

    if (!obfy_validate_overlay_header(&hdr, size, overlay_offset))
    {
        obfy_secure_zero(&hdr, sizeof(hdr));
        CloseHandle(file);
        return invalid_payload();
    }

    saved_flags = hdr.flags;
#if !defined(_M_X64) && !defined(_M_ARM64)
    if ((saved_flags & OBFY_FLAG_JIT_HOOK) != 0u)
    {
        obfy_secure_zero(&hdr, sizeof(hdr));
        CloseHandle(file);
        return invalid_payload();
    }
#endif
    if ((saved_flags & OBFY_FLAG_ANTI_DEBUG) != 0u && !run_native_anti_debug())
    {
        SecureZeroMemory(&hdr, sizeof(hdr));
        CloseHandle(file);
        return invalid_payload();
    }

    if ((saved_flags & OBFY_FLAG_POLY_KDF) != 0u)
    {
        extra_hdr_size = OBFY_POLY_KDF_SIZE;
        aad_len = OBFY_AAD_SIZE + OBFY_POLY_KDF_SIZE;
        if (!read_exact(file, aad + OBFY_AAD_SIZE, OBFY_POLY_KDF_SIZE))
        {
            SecureZeroMemory(aad, sizeof(aad));
            SecureZeroMemory(&hdr, sizeof(hdr));
            CloseHandle(file);
            return invalid_payload();
        }
    }

    payload_len = hdr.payload_length;
    cipher = (uint8_t *)HeapAlloc(GetProcessHeap(), 0, payload_len);
    if (!cipher)
    {
        SecureZeroMemory(aad, sizeof(aad));
        SecureZeroMemory(&hdr, sizeof(hdr));
        CloseHandle(file);
        return invalid_payload();
    }

    if (!read_exact(file, cipher, payload_len))
    {
        SecureZeroMemory(aad, sizeof(aad));
        SecureZeroMemory(cipher, payload_len);
        HeapFree(GetProcessHeap(), 0, cipher);
        SecureZeroMemory(&hdr, sizeof(hdr));
        CloseHandle(file);
        return invalid_payload();
    }

    if (!compute_host_binding_hash(file, overlay_offset, binding_hash))
    {
        SecureZeroMemory(aad, sizeof(aad));
        SecureZeroMemory(binding_hash, sizeof(binding_hash));
        SecureZeroMemory(cipher, payload_len);
        HeapFree(GetProcessHeap(), 0, cipher);
        SecureZeroMemory(&hdr, sizeof(hdr));
        CloseHandle(file);
        return invalid_payload();
    }
    if ((saved_flags & OBFY_FLAG_SINGLE_FILE_BUNDLE) == 0u)
    {
        CloseHandle(file);
        file = INVALID_HANDLE_VALUE;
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
        for (i = 0; i < OBFY_KEY_SIZE; i++)
        {
            key[i] = (uint8_t)(hdr.key_share_a[i] ^
                               hdr.key_share_b[i] ^
                               nonce[i % OBFY_NONCE_SIZE] ^
                               binding_hash[i]);
        }
    }
    SecureZeroMemory(&hdr, sizeof(hdr));

    decrypted = decrypt_aes256_gcm(key, nonce, aad, (ULONG)aad_len, tag, cipher, payload_len, &plain, &plain_len);
    SecureZeroMemory(key, sizeof(key));
    SecureZeroMemory(nonce, sizeof(nonce));
    SecureZeroMemory(tag, sizeof(tag));
    SecureZeroMemory(aad, sizeof(aad));
    SecureZeroMemory(cipher, payload_len);
    HeapFree(GetProcessHeap(), 0, cipher);
    cipher = NULL;

    if (!decrypted ||
        plain == NULL ||
        plain_len == 0u ||
        plain_len > (uint32_t)INT32_MAX)
    {
        if (file != INVALID_HANDLE_VALUE)
            CloseHandle(file);
        if (plain)
        {
            SecureZeroMemory(plain, plain_len);
            HeapFree(GetProcessHeap(), 0, plain);
        }
        SecureZeroMemory(binding_hash, sizeof(binding_hash));
        SecureZeroMemory(expected_cfg_sha256, sizeof(expected_cfg_sha256));
        return invalid_payload();
    }

    {
        uint8_t *payload_ptr = plain;
        uint32_t payload_rem = plain_len;
        wchar_t *bundle_root = NULL;

        if ((saved_flags & OBFY_FLAG_SINGLE_FILE_BUNDLE) != 0u)
        {
            ObfyBundleRefHeader bundle_ref;
            uint64_t bundle_offset = overlay_offset + OBFY_HEADER_SIZE + (uint64_t)extra_hdr_size + (uint64_t)payload_len;
            int bundle_ok = 0;

            if (obfy_parse_bundle_ref(plain, plain_len, &bundle_ref, &payload_ptr, &payload_rem) &&
                bundle_offset <= size &&
                bundle_ref.bundle_length <= size - bundle_offset)
            {
                bundle_root = (wchar_t *)calloc(OBFY_PATH_CCH, sizeof(wchar_t));
                if (bundle_root != NULL &&
                    extract_single_file_bundle_w(file, bundle_offset, &bundle_ref, bundle_root, OBFY_PATH_CCH))
                {
                    bundle_ok = 1;
                }
            }

            SecureZeroMemory(&bundle_ref, sizeof(bundle_ref));
            CloseHandle(file);
            file = INVALID_HANDLE_VALUE;

            if (!bundle_ok)
            {
                free(bundle_root);
                SecureZeroMemory(binding_hash, sizeof(binding_hash));
                SecureZeroMemory(expected_cfg_sha256, sizeof(expected_cfg_sha256));
                SecureZeroMemory(plain, plain_len);
                HeapFree(GetProcessHeap(), 0, plain);
                return invalid_payload();
            }
        }

        rc = load_and_run(payload_ptr, (int32_t)payload_rem, expected_cfg_sha256, saved_flags, binding_hash, bundle_root);
        free(bundle_root);
    }
    SecureZeroMemory(binding_hash, sizeof(binding_hash));
    SecureZeroMemory(expected_cfg_sha256, sizeof(expected_cfg_sha256));
    SecureZeroMemory(plain, plain_len);
    HeapFree(GetProcessHeap(), 0, plain);
    return rc;
}
