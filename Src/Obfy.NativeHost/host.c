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
#include "host.generated.h"

#ifndef NT_SUCCESS
#define NT_SUCCESS(Status) (((NTSTATUS)(Status)) >= 0)
#endif

#define OBFY_HEADER_SIZE 148u
#define OBFY_OVERLAY_VERSION 3u
#define OBFY_FLAG_AES_GCM (1u << 0)
#define OBFY_FLAG_VERIFY_RUNTIMECONFIG (1u << 1)
#define OBFY_FLAG_ANTI_DEBUG (1u << 2)
#define OBFY_FLAG_JIT_HOOK (1u << 3)
#define OBFY_FLAG_REQUIRED (OBFY_FLAG_AES_GCM | OBFY_FLAG_VERIFY_RUNTIMECONFIG)
#define OBFY_FLAG_ALL_VALID (OBFY_FLAG_AES_GCM | OBFY_FLAG_VERIFY_RUNTIMECONFIG | OBFY_FLAG_ANTI_DEBUG | OBFY_FLAG_JIT_HOOK)
#define OBFY_JIT_TABLE_MAGIC 0x31544A4Fu /* "OJT1" LE */
#define OBFY_JIT_TABLE_VERSION 1u
#define OBFY_CORJIT_OUTOFMEM ((int32_t)0x8007000Eu)
#define OBFY_NONCE_SIZE 12u
#define OBFY_KEY_SIZE 32u
#define OBFY_HASH_SIZE 32u
#define OBFY_TAG_SIZE 16u
#define OBFY_BOOTSTRAP_HEADER_SIZE (OBFY_NONCE_SIZE + OBFY_TAG_SIZE)
#define OBFY_AAD_SIZE 132u
#define OBFY_PATH_CCH 32768
#define OBFY_HASH_CHUNK_SIZE 16384u

#pragma pack(push, 1)
typedef struct ObfyOverlayHeader
{
    uint8_t magic[4];
    uint32_t version;
    uint32_t header_size;
    uint32_t flags;
    uint32_t tfm_major;
    uint32_t payload_length;
    uint8_t nonce[OBFY_NONCE_SIZE];
    uint8_t key_share_a[OBFY_KEY_SIZE];
    uint8_t key_share_b[OBFY_KEY_SIZE];
    uint8_t runtimeconfig_sha256[OBFY_HASH_SIZE];
    uint8_t tag[OBFY_TAG_SIZE];
} ObfyOverlayHeader;
#pragma pack(pop)

static_assert(sizeof(ObfyOverlayHeader) == OBFY_HEADER_SIZE, "overlay header must be 148 bytes");
static_assert(offsetof(ObfyOverlayHeader, tag) == OBFY_AAD_SIZE, "AAD must cover header prefix before tag");

#pragma pack(push, 1)
typedef struct ObfyJitTableHeader
{
    uint32_t magic;
    uint32_t version;
    uint32_t entry_count;
    uint32_t pe_length;
    uint8_t master_key[OBFY_KEY_SIZE];
} ObfyJitTableHeader;

typedef struct ObfyJitMethodEntry
{
    uint32_t il_size;
    uint32_t flags;
    uint8_t cipher_hash[OBFY_HASH_SIZE];
    uint32_t nonce_lo;
    uint32_t nonce_hi;
} ObfyJitMethodEntry;
#pragma pack(pop)

static_assert(sizeof(ObfyJitTableHeader) == 48u, "OJT1 header must be 48 bytes");
static_assert(sizeof(ObfyJitMethodEntry) == 48u, "OJT1 entry must be 48 bytes");

typedef struct ObfyCorInfoMethodInfoPrefix
{
    void *ftn;           /* +0x00 */
    void *scope;         /* +0x08 */
    uint8_t *ILCode;     /* +0x10 */
    uint32_t ILCodeSize; /* +0x18 */
} ObfyCorInfoMethodInfoPrefix;

/* ASCII "OBPYOVL1" as little-endian uint64. Must appear once in the image. */
volatile uint64_t ObfyOverlayOffset = 0x314C564F5950424FULL;

typedef int (CORECLR_DELEGATE_CALLTYPE *obfy_run_fn)(
    void *payload,
    int payload_len,
    void *host_digest,
    int host_digest_len);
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
static uint32_t g_jit_entry_count = 0u;
static uint32_t g_min_il_size = 0u;
static uint32_t g_max_il_size = 0u;
static uint8_t g_masked_key[OBFY_KEY_SIZE];
static uint8_t g_key_pad[OBFY_KEY_SIZE];
static obfy_compile_method_fn g_orig_compile_method = NULL;
static int g_hook_installed = 0;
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
        wchar_t wmsg[1024];
        if (MultiByteToWideChar(CP_UTF8, 0, message, -1, wmsg, 1024) > 0)
            MessageBoxW(NULL, wmsg, L"Packed host", MB_OK | MB_ICONERROR);
    }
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

/* Reconstruct the unpatched sentinel without a second contiguous OBPYOVL1 immediate. */
static int overlay_is_unpatched(uint64_t offset)
{
    volatile uint32_t lo = 0x5950424Fu;
    volatile uint32_t hi = 0x314C564Fu;
    uint64_t sentinel = (uint64_t)lo | ((uint64_t)hi << 32);
    return offset == sentinel;
}

static void decode_wstr(wchar_t *dst, const uint16_t *enc, size_t count, uint16_t mask, uint16_t step)
{
    volatile uint16_t k = mask;
    size_t i;
    for (i = 0; i < count; i++)
        dst[i] = (wchar_t)(enc[i] ^ (uint16_t)(k + (uint16_t)(i * step)));
    dst[count] = L'\0';
}

static void decode_astr(char *dst, const uint8_t *enc, size_t count, uint8_t mask, uint8_t step)
{
    volatile uint8_t k = mask;
    size_t i;
    for (i = 0; i < count; i++)
        dst[i] = (char)(enc[i] ^ (uint8_t)(k + (uint8_t)(i * step)));
    dst[count] = '\0';
}

static uint32_t obfy_rotr32(uint32_t x, uint32_t n)
{
    return (x >> n) | (x << (32u - n));
}

static void obfy_sha256_compress(uint32_t state[8], const uint8_t block[64])
{
    static const uint32_t k[64] = {
        0x428A2F98u, 0x71374491u, 0xB5C0FBCFu, 0xE9B5DBA5u, 0x3956C25Bu, 0x59F111F1u, 0x923F82A4u, 0xAB1C5ED5u,
        0xD807AA98u, 0x12835B01u, 0x243185BEu, 0x550C7DC3u, 0x72BE5D74u, 0x80DEB1FEu, 0x9BDC06A7u, 0xC19BF174u,
        0xE49B69C1u, 0xEFBE4786u, 0x0FC19DC6u, 0x240CA1CCu, 0x2DE92C6Fu, 0x4A7484AAu, 0x5CB0A9DCu, 0x76F988DAu,
        0x983E5152u, 0xA831C66Du, 0xB00327C8u, 0xBF597FC7u, 0xC6E00BF3u, 0xD5A79147u, 0x06CA6351u, 0x14292967u,
        0x27B70A85u, 0x2E1B2138u, 0x4D2C6DFCu, 0x53380D13u, 0x650A7354u, 0x766A0ABBu, 0x81C2C92Eu, 0x92722C85u,
        0xA2BFE8A1u, 0xA81A664Bu, 0xC24B8B70u, 0xC76C51A3u, 0xD192E819u, 0xD6990624u, 0xF40E3585u, 0x106AA070u,
        0x19A4C116u, 0x1E376C08u, 0x2748774Cu, 0x34B0BCB5u, 0x391C0CB3u, 0x4ED8AA4Au, 0x5B9CCA4Fu, 0x682E6FF3u,
        0x748F82EEu, 0x78A5636Fu, 0x84C87814u, 0x8CC70208u, 0x90BEFFFAu, 0xA4506CEBu, 0xBEF9A3F7u, 0xC67178F2u
    };
    uint32_t w[64];
    uint32_t a, b, c, d, e, f, g, h;
    size_t i;

    for (i = 0; i < 16; i++)
    {
        w[i] = ((uint32_t)block[i * 4] << 24) |
               ((uint32_t)block[i * 4 + 1] << 16) |
               ((uint32_t)block[i * 4 + 2] << 8) |
               (uint32_t)block[i * 4 + 3];
    }
    for (i = 16; i < 64; i++)
    {
        uint32_t s0 = obfy_rotr32(w[i - 15], 7u) ^ obfy_rotr32(w[i - 15], 18u) ^ (w[i - 15] >> 3);
        uint32_t s1 = obfy_rotr32(w[i - 2], 17u) ^ obfy_rotr32(w[i - 2], 19u) ^ (w[i - 2] >> 10);
        w[i] = w[i - 16] + s0 + w[i - 7] + s1;
    }

    a = state[0]; b = state[1]; c = state[2]; d = state[3];
    e = state[4]; f = state[5]; g = state[6]; h = state[7];

    for (i = 0; i < 64; i++)
    {
        uint32_t S1 = obfy_rotr32(e, 6u) ^ obfy_rotr32(e, 11u) ^ obfy_rotr32(e, 25u);
        uint32_t ch = (e & f) ^ ((~e) & g);
        uint32_t temp1 = h + S1 + ch + k[i] + w[i];
        uint32_t S0 = obfy_rotr32(a, 2u) ^ obfy_rotr32(a, 13u) ^ obfy_rotr32(a, 22u);
        uint32_t maj = (a & b) ^ (a & c) ^ (b & c);
        uint32_t temp2 = S0 + maj;

        h = g; g = f; f = e; e = d + temp1;
        d = c; c = b; b = a; a = temp1 + temp2;
    }

    state[0] += a; state[1] += b; state[2] += c; state[3] += d;
    state[4] += e; state[5] += f; state[6] += g; state[7] += h;
    SecureZeroMemory(w, sizeof(w));
}

static void obfy_sha256(const uint8_t *data, size_t len, uint8_t out[OBFY_HASH_SIZE])
{
    uint32_t state[8] = {
        0x6A09E667u, 0xBB67AE85u, 0x3C6EF372u, 0xA54FF53Au,
        0x510E527Fu, 0x9B05688Cu, 0x1F83D9ABu, 0x5BE0CD19u
    };
    uint8_t tail[64];
    size_t off = 0;
    size_t rem;
    uint64_t bits = (uint64_t)len * 8ULL;
    size_t i;

    while (len - off >= 64u)
    {
        obfy_sha256_compress(state, data + off);
        off += 64u;
    }

    rem = len - off;
    memset(tail, 0, sizeof(tail));
    if (rem > 0u)
        memcpy(tail, data + off, rem);
    tail[rem] = 0x80u;
    if (rem >= 56u)
    {
        obfy_sha256_compress(state, tail);
        memset(tail, 0, sizeof(tail));
    }

    for (i = 0; i < 8u; i++)
        tail[56u + i] = (uint8_t)(bits >> (56u - (i * 8u)));
    obfy_sha256_compress(state, tail);

    for (i = 0; i < 8u; i++)
    {
        out[i * 4u]      = (uint8_t)(state[i] >> 24);
        out[i * 4u + 1u] = (uint8_t)(state[i] >> 16);
        out[i * 4u + 2u] = (uint8_t)(state[i] >> 8);
        out[i * 4u + 3u] = (uint8_t)state[i];
    }
    SecureZeroMemory(tail, sizeof(tail));
    SecureZeroMemory(state, sizeof(state));
}

static uint8_t obfy_key_stream_byte(
    const uint8_t master_key[OBFY_KEY_SIZE],
    uint32_t j,
    uint32_t nonce_lo,
    uint32_t nonce_hi)
{
    uint32_t s = nonce_lo ^ (j * 0x9E3779B9u) ^ (nonce_hi * 0x85EBCA6Bu);
    s ^= s >> 16;
    s *= 0x7FEB352Du;
    s ^= s >> 15;
    return (uint8_t)(master_key[(j + (nonce_lo & 31u)) & 31u] ^ (s & 0xFFu) ^ ((s >> 8) & 0xFFu));
}

static int compare_jit_entries(const void *lhs, const void *rhs)
{
    const ObfyJitMethodEntry *a = (const ObfyJitMethodEntry *)lhs;
    const ObfyJitMethodEntry *b = (const ObfyJitMethodEntry *)rhs;
    if (a->il_size < b->il_size) return -1;
    if (a->il_size > b->il_size) return 1;
    if (a->nonce_lo < b->nonce_lo) return -1;
    if (a->nonce_lo > b->nonce_lo) return 1;
    if (a->nonce_hi < b->nonce_hi) return -1;
    if (a->nonce_hi > b->nonce_hi) return 1;
    return 0;
}

static void cleanup_jit_hook(void)
{
    if (g_hook_installed != 0)
        return;

    if (g_jit_entries != NULL)
    {
        SecureZeroMemory(g_jit_entries, (size_t)g_jit_entry_count * sizeof(ObfyJitMethodEntry));
        HeapFree(GetProcessHeap(), 0, g_jit_entries);
        g_jit_entries = NULL;
    }
    g_jit_entry_count = 0u;
    g_min_il_size = 0u;
    g_max_il_size = 0u;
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
    if (hdr.magic != OBFY_JIT_TABLE_MAGIC || hdr.version != OBFY_JIT_TABLE_VERSION)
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
        ObfyJitMethodEntry *entries = (ObfyJitMethodEntry *)HeapAlloc(GetProcessHeap(), 0, alloc_bytes);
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
                HeapFree(GetProcessHeap(), 0, entries);
                SecureZeroMemory(&hdr, sizeof(hdr));
                return 0;
            }
            if (i > 0u && entries[i].il_size < entries[i - 1u].il_size)
                sorted = 0;
        }
        if (!sorted)
            qsort(entries, (size_t)hdr.entry_count, sizeof(ObfyJitMethodEntry), compare_jit_entries);

        if (!BCRYPT_SUCCESS(BCryptGenRandom(NULL, g_key_pad, OBFY_KEY_SIZE, BCRYPT_USE_SYSTEM_PREFERRED_RNG)))
        {
            SecureZeroMemory(entries, alloc_bytes);
            HeapFree(GetProcessHeap(), 0, entries);
            SecureZeroMemory(&hdr, sizeof(hdr));
            return 0;
        }

        for (i = 0u; i < OBFY_KEY_SIZE; i++)
            g_masked_key[i] = (uint8_t)(hdr.master_key[i] ^ g_key_pad[i]);

        g_jit_entries = entries;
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
        uint32_t lo = 0u;
        uint32_t hi = g_jit_entry_count;
        const ObfyJitMethodEntry *matched = NULL;
        il_size = info->ILCodeSize;

        while (lo < hi)
        {
            uint32_t mid = lo + ((hi - lo) >> 1);
            if (g_jit_entries[mid].il_size < il_size)
                lo = mid + 1u;
            else
                hi = mid;
        }

        if (lo < g_jit_entry_count && g_jit_entries[lo].il_size == il_size)
        {
            uint8_t digest[OBFY_HASH_SIZE];
            uint32_t idx;
            obfy_sha256(info->ILCode, (size_t)il_size, digest);
            for (idx = lo; idx < g_jit_entry_count && g_jit_entries[idx].il_size == il_size; idx++)
            {
                volatile uint8_t diff = 0u;
                size_t k;
                for (k = 0; k < OBFY_HASH_SIZE; k++)
                    diff = (uint8_t)(diff | (uint8_t)(g_jit_entries[idx].cipher_hash[k] ^ digest[k]));
                if (diff == 0u)
                {
                    matched = &g_jit_entries[idx];
                    break;
                }
            }
            SecureZeroMemory(digest, sizeof(digest));
        }

        if (matched != NULL)
        {
            uint32_t j;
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

static int install_jit_hook(get_function_pointer_fn get_fn, const wchar_t *type_name)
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
    DWORD old_prot = 0;
    DWORD dummy_prot = 0;
    int32_t rc;

    decode_wstr(warmup_name, enc_warmup_name, 16u, 0x6127u, 0x0193u);
    rc = get_fn(type_name, warmup_name, UNMANAGEDCALLERSONLY_METHOD, NULL, NULL, (void **)&warmup);
    SecureZeroMemory(warmup_name, sizeof(warmup_name));
    if (rc != 0 || warmup == NULL)
        return 0;

    (void)warmup();

    decode_wstr(clrjit_name, enc_clrjit_dll, 10u, 0x3375u, 0x014Bu);
    clrjit = GetModuleHandleW(clrjit_name);
    SecureZeroMemory(clrjit_name, sizeof(clrjit_name));
    if (clrjit == NULL)
        return 0;

    decode_astr(get_jit_name, enc_get_jit, 6u, 0xA7u, 0x29u);
    get_jit = (obfy_get_jit_fn)GetProcAddress(clrjit, get_jit_name);
    SecureZeroMemory(get_jit_name, sizeof(get_jit_name));
    if (get_jit == NULL)
        return 0;

    jit = get_jit();
    if (jit == NULL)
        return 0;

    vtable = *(void ***)jit;
    if (vtable == NULL)
        return 0;

    if (!VirtualProtect(&vtable[0], sizeof(void *), PAGE_READWRITE, &old_prot))
        return 0;

    orig = (obfy_compile_method_fn)vtable[0];
    if (orig == NULL || orig == obfy_hook_compile_method)
    {
        (void)VirtualProtect(&vtable[0], sizeof(void *), old_prot, &dummy_prot);
        return 0;
    }

    g_orig_compile_method = orig;
    MemoryBarrier();
    g_hook_installed = 1;
    (void)InterlockedExchangePointer((PVOID volatile *)&vtable[0], (PVOID)obfy_hook_compile_method);

    if (!VirtualProtect(&vtable[0], sizeof(void *), old_prot, &dummy_prot))
        return 0;

    return 1;
}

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
    BCRYPT_HASH_HANDLE hhash,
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
        if (!BCRYPT_SUCCESS(BCryptHashData(hhash, (PUCHAR)scratch, (ULONG)chunk, 0)))
            return 0;
        remaining -= (uint64_t)chunk;
    }
    return 1;
}

static int sha256_open_hash(
    BCRYPT_ALG_HANDLE *out_alg,
    BCRYPT_HASH_HANDLE *out_hash,
    PUCHAR *out_obj,
    DWORD *out_obj_len)
{
    BCRYPT_ALG_HANDLE alg = NULL;
    BCRYPT_HASH_HANDLE hhash = NULL;
    PUCHAR hash_obj = NULL;
    DWORD obj_len = 0;
    DWORD cb = 0;
    NTSTATUS st;

    *out_alg = NULL;
    *out_hash = NULL;
    *out_obj = NULL;
    *out_obj_len = 0;

    st = BCryptOpenAlgorithmProvider(&alg, BCRYPT_SHA256_ALGORITHM, NULL, 0);
    if (!BCRYPT_SUCCESS(st))
        return 0;

    st = BCryptGetProperty(alg, BCRYPT_OBJECT_LENGTH, (PUCHAR)&obj_len, sizeof(obj_len), &cb, 0);
    if (!BCRYPT_SUCCESS(st) || obj_len == 0)
        goto fail;

    hash_obj = (PUCHAR)HeapAlloc(GetProcessHeap(), HEAP_ZERO_MEMORY, obj_len);
    if (!hash_obj)
        goto fail;

    st = BCryptCreateHash(alg, &hhash, hash_obj, obj_len, NULL, 0, 0);
    if (!BCRYPT_SUCCESS(st))
        goto fail;

    *out_alg = alg;
    *out_hash = hhash;
    *out_obj = hash_obj;
    *out_obj_len = obj_len;
    return 1;

fail:
    if (hhash)
        BCryptDestroyHash(hhash);
    if (hash_obj)
    {
        SecureZeroMemory(hash_obj, obj_len);
        HeapFree(GetProcessHeap(), 0, hash_obj);
    }
    if (alg)
        BCryptCloseAlgorithmProvider(alg, 0);
    return 0;
}

static void sha256_close_hash(BCRYPT_ALG_HANDLE alg, BCRYPT_HASH_HANDLE hhash, PUCHAR hash_obj, DWORD obj_len)
{
    if (hhash)
        BCryptDestroyHash(hhash);
    if (hash_obj)
    {
        SecureZeroMemory(hash_obj, obj_len);
        HeapFree(GetProcessHeap(), 0, hash_obj);
    }
    if (alg)
        BCryptCloseAlgorithmProvider(alg, 0);
}

static int compute_host_binding_hash(HANDLE file, uint64_t file_size, uint8_t out_hash[OBFY_HASH_SIZE])
{
    IMAGE_DOS_HEADER dos;
    uint32_t nt_sig = 0;
    IMAGE_FILE_HEADER file_hdr;
    LARGE_INTEGER pos;
    uint64_t sec_table_off;
    uint16_t i;
    int found_text = 0;
    int found_rsrc = 0;
    uint64_t text_ptr = 0;
    uint64_t text_size = 0;
    uint64_t rsrc_ptr = 0;
    uint64_t rsrc_size = 0;
    BCRYPT_ALG_HANDLE alg = NULL;
    BCRYPT_HASH_HANDLE hhash = NULL;
    PUCHAR hash_obj = NULL;
    DWORD obj_len = 0;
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
        if (!read_exact(file, &sec, (uint32_t)sizeof(sec)))
            return 0;

        if (!found_text && memcmp(sec.Name, ".text\0\0\0", 8) == 0)
        {
            found_text = 1;
            text_ptr = (uint64_t)sec.PointerToRawData;
            text_size = (uint64_t)sec.SizeOfRawData;
        }
        else if (!found_rsrc && memcmp(sec.Name, ".rsrc\0\0\0", 8) == 0)
        {
            found_rsrc = 1;
            rsrc_ptr = (uint64_t)sec.PointerToRawData;
            rsrc_size = (uint64_t)sec.SizeOfRawData;
        }
    }

    if (!found_text || !found_rsrc ||
        text_size == 0ULL || rsrc_size == 0ULL ||
        text_ptr > file_size || text_size > file_size - text_ptr ||
        rsrc_ptr > file_size || rsrc_size > file_size - rsrc_ptr)
    {
        return 0;
    }

    scratch = (uint8_t *)HeapAlloc(GetProcessHeap(), 0, OBFY_HASH_CHUNK_SIZE);
    if (!scratch)
        return 0;

    if (!sha256_open_hash(&alg, &hhash, &hash_obj, &obj_len))
        goto cleanup;

    if (!sha256_hash_file_range(hhash, file, text_ptr, text_size, scratch, OBFY_HASH_CHUNK_SIZE))
        goto cleanup;
    if (!sha256_hash_file_range(hhash, file, rsrc_ptr, rsrc_size, scratch, OBFY_HASH_CHUNK_SIZE))
        goto cleanup;

    if (!BCRYPT_SUCCESS(BCryptFinishHash(hhash, out_hash, OBFY_HASH_SIZE, 0)))
        goto cleanup;

    ok = 1;

cleanup:
    sha256_close_hash(alg, hhash, hash_obj, obj_len);
    SecureZeroMemory(scratch, OBFY_HASH_CHUNK_SIZE);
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
    BCRYPT_ALG_HANDLE alg = NULL;
    BCRYPT_HASH_HANDLE hhash = NULL;
    PUCHAR hash_obj = NULL;
    DWORD obj_len = 0;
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

    if (!sha256_open_hash(&alg, &hhash, &hash_obj, &obj_len))
        goto cleanup;

    if (!sha256_hash_file_range(hhash, file, 0ULL, file_size, scratch, OBFY_HASH_CHUNK_SIZE))
        goto cleanup;

    if (!BCRYPT_SUCCESS(BCryptFinishHash(hhash, out_hash, OBFY_HASH_SIZE, 0)))
        goto cleanup;

    ok = 1;

cleanup:
    sha256_close_hash(alg, hhash, hash_obj, obj_len);
    SecureZeroMemory(scratch, OBFY_HASH_CHUNK_SIZE);
    HeapFree(GetProcessHeap(), 0, scratch);
    if (ok && keep_handle_out)
        *keep_handle_out = file;
    else
        CloseHandle(file);
    return ok;
}

static int run_native_anti_debug(void)
{
    BOOL remote_debugged = FALSE;
    HMODULE ntdll;

    if (IsDebuggerPresent())
        return 0;

    if (CheckRemoteDebuggerPresent(GetCurrentProcess(), &remote_debugged) && remote_debugged)
        return 0;

    ntdll = GetModuleHandleW(L"ntdll.dll");
    if (ntdll != NULL)
    {
        obfy_nt_query_info_process_fn nt_query =
            (obfy_nt_query_info_process_fn)GetProcAddress(ntdll, "NtQueryInformationProcess");
        obfy_nt_set_info_thread_fn nt_set_thread =
            (obfy_nt_set_info_thread_fn)GetProcAddress(ntdll, "NtSetInformationThread");

        if (nt_query != NULL)
        {
            ULONG_PTR debug_port = 0;
            ULONG ret_len = 0;
            /* ProcessDebugPort = 7 */
            if (NT_SUCCESS(nt_query(GetCurrentProcess(), 7u, &debug_port, (ULONG)sizeof(debug_port), &ret_len)) &&
                debug_port != 0)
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
    BCRYPT_ALG_HANDLE alg = NULL;
    BCRYPT_KEY_HANDLE hkey = NULL;
    PUCHAR key_obj = NULL;
    uint8_t *buf = NULL;
    NTSTATUS st;
    DWORD obj_len = 0;
    DWORD cb = 0;
    DWORD out_len = 0;
    BCRYPT_AUTHENTICATED_CIPHER_MODE_INFO auth_info;

    BCRYPT_INIT_AUTH_MODE_INFO(auth_info);
    st = BCryptOpenAlgorithmProvider(&alg, BCRYPT_AES_ALGORITHM, NULL, 0);
    if (!BCRYPT_SUCCESS(st))
        return 0;

    st = BCryptSetProperty(
        alg,
        BCRYPT_CHAINING_MODE,
        (PUCHAR)BCRYPT_CHAIN_MODE_GCM,
        sizeof(BCRYPT_CHAIN_MODE_GCM),
        0);
    if (!BCRYPT_SUCCESS(st))
        goto fail;

    st = BCryptGetProperty(alg, BCRYPT_OBJECT_LENGTH, (PUCHAR)&obj_len, sizeof(obj_len), &cb, 0);
    if (!BCRYPT_SUCCESS(st) || obj_len == 0)
        goto fail;

    key_obj = (PUCHAR)HeapAlloc(GetProcessHeap(), HEAP_ZERO_MEMORY, obj_len);
    if (!key_obj)
        goto fail;

    st = BCryptGenerateSymmetricKey(alg, &hkey, key_obj, obj_len, (PUCHAR)key, OBFY_KEY_SIZE, 0);
    if (!BCRYPT_SUCCESS(st))
        goto fail;

    buf = (uint8_t *)HeapAlloc(GetProcessHeap(), 0, cipher_len);
    if (!buf)
        goto fail;

    BCRYPT_INIT_AUTH_MODE_INFO(auth_info);
    auth_info.pbNonce = (PUCHAR)nonce;
    auth_info.cbNonce = OBFY_NONCE_SIZE;
    auth_info.pbAuthData = (PUCHAR)aad;
    auth_info.cbAuthData = aad_len;
    auth_info.pbTag = (PUCHAR)tag;
    auth_info.cbTag = OBFY_TAG_SIZE;

    st = BCryptDecrypt(
        hkey,
        (PUCHAR)cipher,
        cipher_len,
        &auth_info,
        NULL,
        0,
        buf,
        cipher_len,
        &out_len,
        0);
    SecureZeroMemory(&auth_info, sizeof(auth_info));
    if (!BCRYPT_SUCCESS(st) || out_len != cipher_len)
        goto fail;

    BCryptDestroyKey(hkey);
    BCryptCloseAlgorithmProvider(alg, 0);
    SecureZeroMemory(key_obj, obj_len);
    HeapFree(GetProcessHeap(), 0, key_obj);
    *plain = buf;
    *plain_len = out_len;
    return 1;

fail:
    SecureZeroMemory(&auth_info, sizeof(auth_info));
    if (buf)
    {
        SecureZeroMemory(buf, cipher_len);
        HeapFree(GetProcessHeap(), 0, buf);
    }
    if (hkey)
        BCryptDestroyKey(hkey);
    if (alg)
        BCryptCloseAlgorithmProvider(alg, 0);
    if (key_obj)
    {
        SecureZeroMemory(key_obj, obj_len);
        HeapFree(GetProcessHeap(), 0, key_obj);
    }
    return 0;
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
    wchar_t **cfg)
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

static void sanitize_environment(uint32_t flags)
{
    SetEnvironmentVariableW(L"DOTNET_STARTUP_HOOKS", NULL);
    SetEnvironmentVariableW(L"DOTNET_ADDITIONAL_DEPS", NULL);
    if ((flags & OBFY_FLAG_ANTI_DEBUG) != 0u)
    {
        static const wchar_t * const clear_vars[] = {
            L"CORECLR_ENABLE_PROFILING",
            L"COR_ENABLE_PROFILING",
            L"CORECLR_PROFILER",
            L"CORECLR_PROFILER_PATH",
            L"COR_PROFILER",
            L"COR_PROFILER_PATH",
            L"DOTNET_DiagnosticPorts",
            L"COMPlus_DiagnosticPorts"
        };
        size_t i;
        for (i = 0; i < sizeof(clear_vars) / sizeof(clear_vars[0]); i++)
            SetEnvironmentVariableW(clear_vars[i], NULL);
        SetEnvironmentVariableW(L"DOTNET_EnableDiagnostics", L"0");
        SetEnvironmentVariableW(L"COMPlus_EnableDiagnostics", L"0");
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
        decode_wstr(name, enc_dotnet_jitname, 14u, 0x4519u, 0x01C5u);
        SetEnvironmentVariableW(name, NULL);
        decode_wstr(name, enc_complus_jitname, 15u, 0x27B3u, 0x0211u);
        SetEnvironmentVariableW(name, NULL);
        decode_wstr(name, enc_dotnet_altjit, 13u, 0x5831u, 0x016Du);
        SetEnvironmentVariableW(name, NULL);
        decode_wstr(name, enc_complus_altjit, 14u, 0x6A4Fu, 0x01B7u);
        SetEnvironmentVariableW(name, NULL);
        decode_wstr(name, enc_dotnet_altjitname, 17u, 0x71E3u, 0x0189u);
        SetEnvironmentVariableW(name, NULL);
        decode_wstr(name, enc_complus_altjitname, 18u, 0x8295u, 0x01F3u);
        SetEnvironmentVariableW(name, NULL);
        SecureZeroMemory(name, sizeof(name));
    }
}

static int load_and_run(
    uint8_t *plain,
    int32_t plain_len,
    const uint8_t expected_cfg_sha256[OBFY_HASH_SIZE],
    uint32_t flags,
    uint8_t host_digest[OBFY_HASH_SIZE])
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
    HANDLE cfg_lock_handle = INVALID_HANDLE_VALUE;
    uint8_t actual_cfg_sha256[OBFY_HASH_SIZE];
    volatile uint8_t diff = 0;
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
    wchar_t bootstrap_name[10];
    wchar_t type_name[51];
    wchar_t method_name[14];

    sanitize_environment(flags);

    if ((flags & OBFY_FLAG_JIT_HOOK) != 0u &&
        !parse_jit_table(plain, (uint32_t)plain_len, &pe_ptr, &pe_len))
    {
        invalid_payload();
        goto cleanup;
    }

    hostfxr_path = (char_t *)calloc(OBFY_PATH_CCH, sizeof(char_t));
    host_path = (wchar_t *)calloc(OBFY_PATH_CCH, sizeof(wchar_t));
    app_base = (wchar_t *)calloc(OBFY_PATH_CCH, sizeof(wchar_t));
    cfg = (wchar_t *)calloc(OBFY_PATH_CCH, sizeof(wchar_t));
    if (!hostfxr_path || !host_path || !app_base || !cfg)
    {
        host_failed("Packed host failed: out of memory.");
        goto cleanup;
    }

    if (!runtimeconfig_path(cfg, OBFY_PATH_CCH))
    {
        host_failed("Packed host failed: could not resolve sibling .runtimeconfig.json.");
        goto cleanup;
    }
    if (GetFileAttributesW(cfg) == INVALID_FILE_ATTRIBUTES)
    {
        host_failed("Packed host failed: sibling .runtimeconfig.json is missing. Copy it next to the EXE.");
        goto cleanup;
    }
    if ((flags & OBFY_FLAG_VERIFY_RUNTIMECONFIG) != 0u)
    {
        if (!compute_file_sha256(cfg, actual_cfg_sha256, &cfg_lock_handle))
        {
            host_failed("Packed host failed: could not verify sibling .runtimeconfig.json.");
            goto cleanup;
        }
        diff = 0;
        for (k = 0; k < OBFY_HASH_SIZE; k++)
            diff = (uint8_t)(diff | (uint8_t)(actual_cfg_sha256[k] ^ expected_cfg_sha256[k]));
        SecureZeroMemory(actual_cfg_sha256, sizeof(actual_cfg_sha256));
        if (diff != 0u)
        {
            host_failed("Packed host failed: sibling .runtimeconfig.json integrity check failed.");
            goto cleanup;
        }
    }

    if (get_hostfxr_path(hostfxr_path, &path_size, NULL) != 0)
    {
        host_failed("Packed host failed: runtime not found.");
        goto cleanup;
    }

    hostfxr = LoadLibraryW(hostfxr_path);
    if (!hostfxr)
    {
        host_failed("Packed host failed: runtime not found.");
        goto cleanup;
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
        host_failed("Packed host failed: runtime not found.");
        goto cleanup;
    }

    n = GetModuleFileNameW(NULL, host_path, OBFY_PATH_CCH);
    if (n == 0 || n >= OBFY_PATH_CCH)
    {
        host_failed("Packed host failed: runtime not found.");
        goto cleanup;
    }
    if (!exe_directory(app_base, OBFY_PATH_CCH))
    {
        host_failed("Packed host failed: runtime not found.");
        goto cleanup;
    }

    params.size = sizeof(params);
    params.host_path = host_path;
    params.dotnet_root = NULL;

    rc = init_fn(cfg, &params, &ctx);
    if (cfg_lock_handle != INVALID_HANDLE_VALUE)
    {
        CloseHandle(cfg_lock_handle);
        cfg_lock_handle = INVALID_HANDLE_VALUE;
    }
    if (rc < 0 || ctx == NULL)
    {
        host_failed_rc(
            "Packed host failed: could not initialize runtime (hostfxr rc=%d). Install Microsoft.NETCore.App.",
            rc);
        goto cleanup;
    }

    /* Component hosting does not set the app base to the EXE directory. */
    if (set_prop_fn(ctx, L"APP_CONTEXT_BASE_DIRECTORY", app_base) != 0)
    {
        host_failed("Packed host failed: could not set APP_CONTEXT_BASE_DIRECTORY.");
        goto cleanup;
    }

    /* Release path buffers before running the managed payload so it gets full stack/heap headroom. */
    free_path_buffers(&hostfxr_path, &host_path, &app_base, &cfg);

    if (get_delegate_fn(ctx, hdt_load_assembly_bytes, (void **)&load_bytes) != 0 ||
        get_delegate_fn(ctx, hdt_get_function_pointer, (void **)&get_fn) != 0 ||
        !load_bytes || !get_fn)
    {
        host_failed("Packed host failed: could not obtain hostfxr delegates.");
        goto cleanup;
    }

    self = GetModuleHandleW(NULL);
    decode_wstr(bootstrap_name, enc_bootstrap, 9u, 0x5A3Cu, 0x011Du);
    res = FindResourceW(self, bootstrap_name, RT_RCDATA);
    SecureZeroMemory(bootstrap_name, sizeof(bootstrap_name));
    if (!res)
    {
        host_failed("Packed host failed: bootstrap missing.");
        goto cleanup;
    }

    glob = LoadResource(self, res);
    res_size = SizeofResource(self, res);
    res_ptr = LockResource(glob);
    if (!glob || !res_ptr || res_size <= OBFY_BOOTSTRAP_HEADER_SIZE || res_size > (DWORD)INT32_MAX)
    {
        host_failed("Packed host failed: bootstrap missing.");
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
        host_failed("Packed host failed: bootstrap missing.");
        goto cleanup;
    }

    load_rc = load_bytes(bs_plain, (size_t)bs_plain_len, NULL, 0, NULL, NULL);
    SecureZeroMemory(bs_plain, (size_t)bs_plain_len);
    HeapFree(GetProcessHeap(), 0, bs_plain);
    bs_plain = NULL;
    bs_plain_len = 0u;
    if (load_rc != 0)
    {
        host_failed("Packed host failed: bootstrap missing.");
        goto cleanup;
    }

    decode_wstr(type_name, enc_type_name, 50u, 0x7C41u, 0x0237u);
    decode_wstr(method_name, enc_method_name, 13u, 0x4E93u, 0x0179u);
    rc = get_fn(
        type_name,
        method_name,
        UNMANAGEDCALLERSONLY_METHOD,
        NULL,
        NULL,
        (void **)&run);
    SecureZeroMemory(method_name, sizeof(method_name));
    if (rc != 0 || !run)
    {
        SecureZeroMemory(type_name, sizeof(type_name));
        host_failed("Packed host failed: bootstrap missing.");
        goto cleanup;
    }

    if ((flags & OBFY_FLAG_JIT_HOOK) != 0u && g_jit_entry_count > 0u && !install_jit_hook(get_fn, type_name))
    {
        SecureZeroMemory(type_name, sizeof(type_name));
        host_failed("Packed host failed: runtime initialization error.");
        goto cleanup;
    }
    SecureZeroMemory(type_name, sizeof(type_name));

    result = (int32_t)run(pe_ptr, pe_len, host_digest, (int)OBFY_HASH_SIZE);
    SecureZeroMemory(plain, (size_t)plain_len);
    exit_code = (int)result;

cleanup:
    cleanup_jit_hook();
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
    free_path_buffers(&hostfxr_path, &host_path, &app_base, &cfg);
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
    uint8_t aad[OBFY_AAD_SIZE];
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
    if (overlay_is_unpatched(overlay_offset) ||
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
        SecureZeroMemory(&hdr, sizeof(hdr));
        CloseHandle(file);
        return invalid_payload();
    }

    if (hdr.magic[0] != (uint8_t)'O' ||
        hdr.magic[1] != (uint8_t)'B' ||
        hdr.magic[2] != (uint8_t)'P' ||
        hdr.magic[3] != (uint8_t)'1' ||
        hdr.version != OBFY_OVERLAY_VERSION ||
        hdr.header_size != OBFY_HEADER_SIZE ||
        (hdr.flags & OBFY_FLAG_REQUIRED) != OBFY_FLAG_REQUIRED ||
        (hdr.flags & ~OBFY_FLAG_ALL_VALID) != 0u ||
        hdr.payload_length == 0u ||
        hdr.payload_length > (uint32_t)INT32_MAX ||
        size - overlay_offset - OBFY_HEADER_SIZE < hdr.payload_length)
    {
        SecureZeroMemory(&hdr, sizeof(hdr));
        CloseHandle(file);
        return invalid_payload();
    }

    saved_flags = hdr.flags;
    if ((saved_flags & OBFY_FLAG_ANTI_DEBUG) != 0u && !run_native_anti_debug())
    {
        SecureZeroMemory(&hdr, sizeof(hdr));
        CloseHandle(file);
        return invalid_payload();
    }

    payload_len = hdr.payload_length;
    cipher = (uint8_t *)HeapAlloc(GetProcessHeap(), 0, payload_len);
    if (!cipher)
    {
        SecureZeroMemory(&hdr, sizeof(hdr));
        CloseHandle(file);
        return invalid_payload();
    }

    if (!read_exact(file, cipher, payload_len))
    {
        SecureZeroMemory(cipher, payload_len);
        HeapFree(GetProcessHeap(), 0, cipher);
        SecureZeroMemory(&hdr, sizeof(hdr));
        CloseHandle(file);
        return invalid_payload();
    }

    if (!compute_host_binding_hash(file, overlay_offset, binding_hash))
    {
        SecureZeroMemory(binding_hash, sizeof(binding_hash));
        SecureZeroMemory(cipher, payload_len);
        HeapFree(GetProcessHeap(), 0, cipher);
        SecureZeroMemory(&hdr, sizeof(hdr));
        CloseHandle(file);
        return invalid_payload();
    }
    CloseHandle(file);

    memcpy(aad, &hdr, OBFY_AAD_SIZE);
    memcpy(nonce, hdr.nonce, OBFY_NONCE_SIZE);
    memcpy(tag, hdr.tag, OBFY_TAG_SIZE);
    memcpy(expected_cfg_sha256, hdr.runtimeconfig_sha256, OBFY_HASH_SIZE);
    for (i = 0; i < OBFY_KEY_SIZE; i++)
    {
        key[i] = (uint8_t)(hdr.key_share_a[i] ^
                           hdr.key_share_b[i] ^
                           nonce[i % OBFY_NONCE_SIZE] ^
                           binding_hash[i]);
    }
    SecureZeroMemory(&hdr, sizeof(hdr));

    decrypted = decrypt_aes256_gcm(key, nonce, aad, OBFY_AAD_SIZE, tag, cipher, payload_len, &plain, &plain_len);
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
        if (plain)
        {
            SecureZeroMemory(plain, plain_len);
            HeapFree(GetProcessHeap(), 0, plain);
        }
        SecureZeroMemory(binding_hash, sizeof(binding_hash));
        SecureZeroMemory(expected_cfg_sha256, sizeof(expected_cfg_sha256));
        return invalid_payload();
    }

    rc = load_and_run(plain, (int32_t)plain_len, expected_cfg_sha256, saved_flags, binding_hash);
    SecureZeroMemory(binding_hash, sizeof(binding_hash));
    SecureZeroMemory(expected_cfg_sha256, sizeof(expected_cfg_sha256));
    SecureZeroMemory(plain, plain_len);
    HeapFree(GetProcessHeap(), 0, plain);
    return rc;
}
