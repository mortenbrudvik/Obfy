#include "host_core.h"

#include <limits.h>
#include <stdlib.h>
#include <string.h>

#if defined(_WIN32)
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#endif

void obfy_secure_zero(void *ptr, size_t len)
{
    if (ptr == NULL || len == 0u)
        return;

#if defined(_WIN32)
    SecureZeroMemory(ptr, len);
#else
    {
        volatile uint8_t *p = (volatile uint8_t *)ptr;
        size_t i;
        for (i = 0u; i < len; i++)
            p[i] = 0u;
#if defined(__GNUC__) || defined(__clang__)
        __asm__ __volatile__("" : : "r"(ptr) : "memory");
#endif
    }
#endif
}

int obfy_ct_equal(const uint8_t *a, const uint8_t *b, size_t len)
{
    volatile uint8_t diff = 0u;
    size_t i;

    if (len == 0u)
        return 1;
    if (a == NULL || b == NULL)
        return 0;

    for (i = 0u; i < len; i++)
        diff = (uint8_t)(diff | (uint8_t)(a[i] ^ b[i]));

    return diff == 0u ? 1 : 0;
}

/* Reconstruct the unpatched sentinel without a second contiguous immediate. */
int obfy_overlay_is_unpatched(uint64_t offset)
{
    volatile uint32_t lo = 0x5950424Fu;
    volatile uint32_t hi = 0x314C564Fu;
    uint64_t sentinel = (uint64_t)lo | ((uint64_t)hi << 32);
    return offset == sentinel ? 1 : 0;
}

void obfy_decode_astr(char *dst, const uint8_t *enc, size_t count, uint8_t mask, uint8_t step)
{
    volatile uint8_t k = mask;
    size_t i;
    for (i = 0u; i < count; i++)
        dst[i] = (char)(enc[i] ^ (uint8_t)(k + (uint8_t)(i * step)));
    dst[count] = '\0';
}

void obfy_decode_wstr(wchar_t *dst, const uint16_t *enc, size_t count, uint16_t mask, uint16_t step)
{
    volatile uint16_t k = mask;
    size_t i;
    for (i = 0u; i < count; i++)
        dst[i] = (wchar_t)(enc[i] ^ (uint16_t)(k + (uint16_t)(i * step)));
    dst[count] = L'\0';
}

uint8_t obfy_key_stream_byte(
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

int obfy_validate_overlay_header(
    const ObfyOverlayHeader *hdr,
    uint64_t file_size,
    uint64_t overlay_offset)
{
    uint64_t extra_hdr = 0u;
    if (hdr == NULL || overlay_offset > file_size || file_size - overlay_offset < OBFY_HEADER_SIZE)
        return 0;

    if ((hdr->flags & OBFY_FLAG_POLY_KDF) != 0u)
        extra_hdr = OBFY_POLY_KDF_SIZE;

    if (hdr->magic[0] != (uint8_t)'O' ||
        hdr->magic[1] != (uint8_t)'B' ||
        hdr->magic[2] != (uint8_t)'P' ||
        hdr->magic[3] != (uint8_t)'1' ||
        hdr->version != OBFY_OVERLAY_VERSION ||
        hdr->header_size != OBFY_HEADER_SIZE ||
        (hdr->flags & OBFY_FLAG_REQUIRED) != OBFY_FLAG_REQUIRED ||
        (hdr->flags & ~OBFY_FLAG_ALL_VALID) != 0u ||
        ((hdr->flags & OBFY_FLAG_SINGLE_FILE_BUNDLE) != 0u &&
         (hdr->flags & OBFY_FLAG_SELF_CONTAINED) == 0u) ||
        hdr->payload_length == 0u ||
        hdr->payload_length > (uint32_t)INT32_MAX ||
        file_size - overlay_offset - OBFY_HEADER_SIZE < extra_hdr + (uint64_t)hdr->payload_length)
    {
        return 0;
    }

    return 1;
}

int jit_table_magic_valid(uint32_t magic)
{
    /* Avoid emitting contiguous "OJT1" bytes in .text under /O2 or -O2. */
    volatile uint32_t mask = 0xA55A3C71u;
    volatile uint32_t masked_expected = 0x940E763Eu; /* 0x31544A4Fu ^ 0xA55A3C71u */
    return (magic ^ mask) == masked_expected ? 1 : 0;
}

int obfy_jit_compare_entries(const void *lhs, const void *rhs)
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

const ObfyJitMethodEntry *obfy_jit_find_entry(
    const ObfyJitMethodEntry *entries,
    uint32_t count,
    const uint8_t *il_code,
    uint32_t il_size)
{
    uint32_t lo = 0u;
    uint32_t hi = count;
    const ObfyJitMethodEntry *matched = NULL;

    if (entries == NULL || count == 0u || il_code == NULL || il_size == 0u)
        return NULL;

    while (lo < hi)
    {
        uint32_t mid = lo + ((hi - lo) >> 1);
        if (entries[mid].il_size < il_size)
            lo = mid + 1u;
        else
            hi = mid;
    }

    if (lo < count && entries[lo].il_size == il_size)
    {
        uint8_t digest[OBFY_HASH_SIZE];
        uint32_t idx;
        obfy_sha256(il_code, (size_t)il_size, digest);
        for (idx = lo; idx < count && entries[idx].il_size == il_size; idx++)
        {
            if (obfy_ct_equal(entries[idx].cipher_hash, digest, OBFY_HASH_SIZE))
            {
                matched = &entries[idx];
                break;
            }
        }
        obfy_secure_zero(digest, sizeof(digest));
    }

    return matched;
}

int obfy_bundle_ref_magic_valid(uint32_t magic)
{
    volatile uint32_t mask = 0x5A3C91E7u;
    volatile uint32_t masked_expected = 0x6B6ED3A8u; /* 0x3152424Fu ^ 0x5A3C91E7u */
    return (magic ^ mask) == masked_expected ? 1 : 0;
}

int obfy_bundle_archive_magic_valid(uint32_t magic)
{
    volatile uint32_t mask = 0x73C52A19u;
    volatile uint32_t masked_expected = 0x42876856u; /* 0x3142424Fu ^ 0x73C52A19u */
    return (magic ^ mask) == masked_expected ? 1 : 0;
}

int obfy_parse_bundle_ref(
    uint8_t *plain,
    uint32_t plain_len,
    ObfyBundleRefHeader *out_ref,
    uint8_t **out_rest,
    uint32_t *out_rest_len)
{
    ObfyBundleRefHeader ref;

    if (plain == NULL || out_ref == NULL || out_rest == NULL || out_rest_len == NULL)
        return 0;

    *out_rest = NULL;
    *out_rest_len = 0u;

    if (plain_len <= OBFY_BUNDLE_REF_SIZE)
        return 0;

    memcpy(&ref, plain, sizeof(ref));
    if (!obfy_bundle_ref_magic_valid(ref.magic) ||
        ref.version != OBFY_BUNDLE_REF_VERSION ||
        ref.bundle_length < OBFY_BUNDLE_ARCHIVE_HEADER_SIZE ||
        ref.bundle_length > 1024ULL * 1024ULL * 1024ULL)
    {
        obfy_secure_zero(&ref, sizeof(ref));
        return 0;
    }

    *out_ref = ref;
    obfy_secure_zero(&ref, sizeof(ref));
    obfy_secure_zero(plain, OBFY_BUNDLE_REF_SIZE);
    *out_rest = plain + OBFY_BUNDLE_REF_SIZE;
    *out_rest_len = plain_len - OBFY_BUNDLE_REF_SIZE;
    return 1;
}

int obfy_bundle_path_is_safe(const char *path, size_t len)
{
    size_t i;
    size_t seg_start = 0u;

    if (path == NULL || len == 0u || len > OBFY_BUNDLE_MAX_PATH)
        return 0;

    if (path[0] == '/' || path[0] == '\\' || path[len - 1u] == '/')
        return 0;

    for (i = 0u; i < len; i++)
    {
        unsigned char c = (unsigned char)path[i];
        if (c < 0x20u || c == 0x7Fu || c == (unsigned char)'\\' || c == (unsigned char)':')
            return 0;

        if (c == (unsigned char)'/')
        {
            size_t seg_len = i - seg_start;
            if (seg_len == 0u)
                return 0;
            if (seg_len == 1u && path[seg_start] == '.')
                return 0;
            if (seg_len == 2u && path[seg_start] == '.' && path[seg_start + 1u] == '.')
                return 0;
            seg_start = i + 1u;
        }
    }

    {
        size_t seg_len = len - seg_start;
        if (seg_len == 0u)
            return 0;
        if (seg_len == 1u && path[seg_start] == '.')
            return 0;
        if (seg_len == 2u && path[seg_start] == '.' && path[seg_start + 1u] == '.')
            return 0;
    }

    return 1;
}

void obfy_hex_encode_lower(const uint8_t *src, size_t len, char *dst_out)
{
    static const char hex[16] = {
        '0', '1', '2', '3', '4', '5', '6', '7',
        '8', '9', 'a', 'b', 'c', 'd', 'e', 'f'
    };
    size_t i;

    if (dst_out == NULL)
        return;

    for (i = 0u; i < len; i++)
    {
        dst_out[i * 2u] = hex[(src[i] >> 4) & 0x0Fu];
        dst_out[i * 2u + 1u] = hex[src[i] & 0x0Fu];
    }
    dst_out[len * 2u] = '\0';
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

    for (i = 0u; i < 16u; i++)
    {
        w[i] = ((uint32_t)block[i * 4u] << 24) |
               ((uint32_t)block[i * 4u + 1u] << 16) |
               ((uint32_t)block[i * 4u + 2u] << 8) |
               (uint32_t)block[i * 4u + 3u];
    }
    for (i = 16u; i < 64u; i++)
    {
        uint32_t s0 = obfy_rotr32(w[i - 15u], 7u) ^ obfy_rotr32(w[i - 15u], 18u) ^ (w[i - 15u] >> 3);
        uint32_t s1 = obfy_rotr32(w[i - 2u], 17u) ^ obfy_rotr32(w[i - 2u], 19u) ^ (w[i - 2u] >> 10);
        w[i] = w[i - 16u] + s0 + w[i - 7u] + s1;
    }

    a = state[0]; b = state[1]; c = state[2]; d = state[3];
    e = state[4]; f = state[5]; g = state[6]; h = state[7];

    for (i = 0u; i < 64u; i++)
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
    obfy_secure_zero(w, sizeof(w));
}

void obfy_sha256_init(ObfySha256Ctx *ctx)
{
    ctx->state[0] = 0x6A09E667u;
    ctx->state[1] = 0xBB67AE85u;
    ctx->state[2] = 0x3C6EF372u;
    ctx->state[3] = 0xA54FF53Au;
    ctx->state[4] = 0x510E527Fu;
    ctx->state[5] = 0x9B05688Cu;
    ctx->state[6] = 0x1F83D9ABu;
    ctx->state[7] = 0x5BE0CD19u;
    ctx->bit_len = 0ULL;
    ctx->buf_len = 0u;
    memset(ctx->buf, 0, sizeof(ctx->buf));
}

void obfy_sha256_update(ObfySha256Ctx *ctx, const uint8_t *data, size_t len)
{
    size_t off = 0u;

    if (len == 0u || data == NULL)
        return;

    ctx->bit_len += (uint64_t)len * 8ULL;

    if (ctx->buf_len > 0u)
    {
        size_t need = 64u - ctx->buf_len;
        size_t take = len < need ? len : need;
        memcpy(ctx->buf + ctx->buf_len, data, take);
        ctx->buf_len += take;
        off += take;
        if (ctx->buf_len == 64u)
        {
            obfy_sha256_compress(ctx->state, ctx->buf);
            ctx->buf_len = 0u;
        }
    }

    while (len - off >= 64u)
    {
        obfy_sha256_compress(ctx->state, data + off);
        off += 64u;
    }

    if (off < len)
    {
        size_t rem = len - off;
        memcpy(ctx->buf, data + off, rem);
        ctx->buf_len = rem;
    }
}

void obfy_sha256_final(ObfySha256Ctx *ctx, uint8_t out[OBFY_HASH_SIZE])
{
    size_t i;

    ctx->buf[ctx->buf_len++] = 0x80u;
    if (ctx->buf_len > 56u)
    {
        if (ctx->buf_len < 64u)
            memset(ctx->buf + ctx->buf_len, 0, 64u - ctx->buf_len);
        obfy_sha256_compress(ctx->state, ctx->buf);
        ctx->buf_len = 0u;
    }
    if (ctx->buf_len < 56u)
        memset(ctx->buf + ctx->buf_len, 0, 56u - ctx->buf_len);

    for (i = 0u; i < 8u; i++)
        ctx->buf[56u + i] = (uint8_t)(ctx->bit_len >> (56u - (i * 8u)));
    obfy_sha256_compress(ctx->state, ctx->buf);

    for (i = 0u; i < 8u; i++)
    {
        out[i * 4u]      = (uint8_t)(ctx->state[i] >> 24);
        out[i * 4u + 1u] = (uint8_t)(ctx->state[i] >> 16);
        out[i * 4u + 2u] = (uint8_t)(ctx->state[i] >> 8);
        out[i * 4u + 3u] = (uint8_t)ctx->state[i];
    }

    obfy_secure_zero(ctx, sizeof(*ctx));
}

void obfy_sha256(const uint8_t *data, size_t len, uint8_t out[OBFY_HASH_SIZE])
{
    ObfySha256Ctx ctx;
    obfy_sha256_init(&ctx);
    obfy_sha256_update(&ctx, data, len);
    obfy_sha256_final(&ctx, out);
}

/* ---- Pure-C AES-256 (NIST FIPS-197) + GHASH / GCTR (NIST SP 800-38D) ---- */

static const uint8_t OBFY_AES_SBOX[256] = {
    0x63u, 0x7Cu, 0x77u, 0x7Bu, 0xF2u, 0x6Bu, 0x6Fu, 0xC5u, 0x30u, 0x01u, 0x67u, 0x2Bu, 0xFEu, 0xD7u, 0xABu, 0x76u,
    0xCAu, 0x82u, 0xC9u, 0x7Du, 0xFAu, 0x59u, 0x47u, 0xF0u, 0xADu, 0xD4u, 0xA2u, 0xAFu, 0x9Cu, 0xA4u, 0x72u, 0xC0u,
    0xB7u, 0xFDu, 0x93u, 0x26u, 0x36u, 0x3Fu, 0xF7u, 0xCCu, 0x34u, 0xA5u, 0xE5u, 0xF1u, 0x71u, 0xD8u, 0x31u, 0x15u,
    0x04u, 0xC7u, 0x23u, 0xC3u, 0x18u, 0x96u, 0x05u, 0x9Au, 0x07u, 0x12u, 0x80u, 0xE2u, 0xEBu, 0x27u, 0xB2u, 0x75u,
    0x09u, 0x83u, 0x2Cu, 0x1Au, 0x1Bu, 0x6Eu, 0x5Au, 0xA0u, 0x52u, 0x3Bu, 0xD6u, 0xB3u, 0x29u, 0xE3u, 0x2Fu, 0x84u,
    0x53u, 0xD1u, 0x00u, 0xEDu, 0x20u, 0xFCu, 0xB1u, 0x5Bu, 0x6Au, 0xCBu, 0xBEu, 0x39u, 0x4Au, 0x4Cu, 0x58u, 0xCFu,
    0xD0u, 0xEFu, 0xAAu, 0xFBu, 0x43u, 0x4Du, 0x33u, 0x85u, 0x45u, 0xF9u, 0x02u, 0x7Fu, 0x50u, 0x3Cu, 0x9Fu, 0xA8u,
    0x51u, 0xA3u, 0x40u, 0x8Fu, 0x92u, 0x9Du, 0x38u, 0xF5u, 0xBCu, 0xB6u, 0xDAu, 0x21u, 0x10u, 0xFFu, 0xF3u, 0xD2u,
    0xCDu, 0x0Cu, 0x13u, 0xECu, 0x5Fu, 0x97u, 0x44u, 0x17u, 0xC4u, 0xA7u, 0x7Eu, 0x3Du, 0x64u, 0x5Du, 0x19u, 0x73u,
    0x60u, 0x81u, 0x4Fu, 0xDCu, 0x22u, 0x2Au, 0x90u, 0x88u, 0x46u, 0xEEu, 0xB8u, 0x14u, 0xDEu, 0x5Eu, 0x0Bu, 0xDBu,
    0xE0u, 0x32u, 0x3Au, 0x0Au, 0x49u, 0x06u, 0x24u, 0x5Cu, 0xC2u, 0xD3u, 0xACu, 0x62u, 0x91u, 0x95u, 0xE4u, 0x79u,
    0xE7u, 0xC8u, 0x37u, 0x6Du, 0x8Du, 0xD5u, 0x4Eu, 0xA9u, 0x6Cu, 0x56u, 0xF4u, 0xEAu, 0x65u, 0x7Au, 0xAEu, 0x08u,
    0xBAu, 0x78u, 0x25u, 0x2Eu, 0x1Cu, 0xA6u, 0xB4u, 0xC6u, 0xE8u, 0xDDu, 0x74u, 0x1Fu, 0x4Bu, 0xBDu, 0x8Bu, 0x8Au,
    0x70u, 0x3Eu, 0xB5u, 0x66u, 0x48u, 0x03u, 0xF6u, 0x0Eu, 0x61u, 0x35u, 0x57u, 0xB9u, 0x86u, 0xC1u, 0x1Du, 0x9Eu,
    0xE1u, 0xF8u, 0x98u, 0x11u, 0x69u, 0xD9u, 0x8Eu, 0x94u, 0x9Bu, 0x1Eu, 0x87u, 0xE9u, 0xCEu, 0x55u, 0x28u, 0xDFu,
    0x8Cu, 0xA1u, 0x89u, 0x0Du, 0xBFu, 0xE6u, 0x42u, 0x68u, 0x41u, 0x99u, 0x2Du, 0x0Fu, 0xB0u, 0x54u, 0xBBu, 0x16u
};

static uint32_t obfy_aes_sub_word(uint32_t w)
{
    return ((uint32_t)OBFY_AES_SBOX[(w >> 24) & 0xFFu] << 24) |
           ((uint32_t)OBFY_AES_SBOX[(w >> 16) & 0xFFu] << 16) |
           ((uint32_t)OBFY_AES_SBOX[(w >> 8) & 0xFFu] << 8) |
           (uint32_t)OBFY_AES_SBOX[w & 0xFFu];
}

static uint32_t obfy_load_be32(const uint8_t *p)
{
    return ((uint32_t)p[0] << 24) |
           ((uint32_t)p[1] << 16) |
           ((uint32_t)p[2] << 8) |
           (uint32_t)p[3];
}

static uint64_t obfy_load_be64(const uint8_t *p)
{
    return ((uint64_t)obfy_load_be32(p) << 32) | (uint64_t)obfy_load_be32(p + 4);
}

static void obfy_store_be32(uint8_t *p, uint32_t v)
{
    p[0] = (uint8_t)(v >> 24);
    p[1] = (uint8_t)(v >> 16);
    p[2] = (uint8_t)(v >> 8);
    p[3] = (uint8_t)v;
}

static void obfy_store_be64(uint8_t *p, uint64_t v)
{
    obfy_store_be32(p, (uint32_t)(v >> 32));
    obfy_store_be32(p + 4, (uint32_t)v);
}

static uint8_t obfy_aes_xtime(uint8_t x)
{
    uint8_t mask = (uint8_t)((uint8_t)0u - (uint8_t)((x >> 7) & 1u));
    return (uint8_t)((uint8_t)(x << 1) ^ (uint8_t)(0x1Bu & mask));
}

static void obfy_aes256_expand_key(const uint8_t key[OBFY_KEY_SIZE], uint32_t rk[60])
{
    static const uint8_t rcon[7] = { 0x01u, 0x02u, 0x04u, 0x08u, 0x10u, 0x20u, 0x40u };
    size_t i;

    for (i = 0u; i < 8u; i++)
        rk[i] = obfy_load_be32(key + i * 4u);

    for (i = 8u; i < 60u; i++)
    {
        uint32_t temp = rk[i - 1u];
        if ((i & 7u) == 0u)
        {
            uint32_t rot = (temp << 8) | (temp >> 24);
            temp = obfy_aes_sub_word(rot) ^ ((uint32_t)rcon[(i >> 3) - 1u] << 24);
        }
        else if ((i & 7u) == 4u)
        {
            temp = obfy_aes_sub_word(temp);
        }
        rk[i] = rk[i - 8u] ^ temp;
    }
}

static void obfy_aes_add_round_key(uint8_t s[16], const uint32_t rk[4])
{
    size_t c;
    for (c = 0u; c < 4u; c++)
    {
        uint32_t w = rk[c];
        s[c * 4u + 0u] ^= (uint8_t)(w >> 24);
        s[c * 4u + 1u] ^= (uint8_t)(w >> 16);
        s[c * 4u + 2u] ^= (uint8_t)(w >> 8);
        s[c * 4u + 3u] ^= (uint8_t)w;
    }
}

static void obfy_aes256_encrypt_block(const uint32_t rk[60], const uint8_t in[16], uint8_t out[16])
{
    uint8_t s[16];
    size_t r;
    size_t i;
    size_t c;

    memcpy(s, in, 16u);
    obfy_aes_add_round_key(s, &rk[0]);

    for (r = 1u; r <= 14u; r++)
    {
        uint8_t t;

        for (i = 0u; i < 16u; i++)
            s[i] = OBFY_AES_SBOX[s[i]];

        /* ShiftRows */
        t = s[1]; s[1] = s[5]; s[5] = s[9]; s[9] = s[13]; s[13] = t;
        t = s[2]; s[2] = s[10]; s[10] = t;
        t = s[6]; s[6] = s[14]; s[14] = t;
        t = s[15]; s[15] = s[11]; s[11] = s[7]; s[7] = s[3]; s[3] = t;

        if (r < 14u)
        {
            for (c = 0u; c < 4u; c++)
            {
                uint8_t *col = s + c * 4u;
                uint8_t a0 = col[0], a1 = col[1], a2 = col[2], a3 = col[3];
                uint8_t x0 = obfy_aes_xtime(a0);
                uint8_t x1 = obfy_aes_xtime(a1);
                uint8_t x2 = obfy_aes_xtime(a2);
                uint8_t x3 = obfy_aes_xtime(a3);
                col[0] = (uint8_t)(x0 ^ x1 ^ a1 ^ a2 ^ a3);
                col[1] = (uint8_t)(a0 ^ x1 ^ x2 ^ a2 ^ a3);
                col[2] = (uint8_t)(a0 ^ a1 ^ x2 ^ x3 ^ a3);
                col[3] = (uint8_t)(x0 ^ a0 ^ a1 ^ a2 ^ x3);
            }
        }

        obfy_aes_add_round_key(s, &rk[r * 4u]);
    }

    memcpy(out, s, 16u);
    obfy_secure_zero(s, sizeof(s));
}

static void obfy_ghash_mul(uint8_t x[16], const uint8_t h[16])
{
    uint64_t z0 = 0ULL;
    uint64_t z1 = 0ULL;
    uint64_t v0 = obfy_load_be64(h);
    uint64_t v1 = obfy_load_be64(h + 8);
    size_t i;

    for (i = 0u; i < 128u; i++)
    {
        uint64_t bit = (uint64_t)((x[i >> 3] >> (7u - (i & 7u))) & 1u);
        uint64_t zmask = (uint64_t)0ULL - bit;
        uint64_t lsb = v1 & 1ULL;
        uint64_t rmask = (uint64_t)0ULL - lsb;

        z0 ^= v0 & zmask;
        z1 ^= v1 & zmask;

        v1 = (v1 >> 1) | (v0 << 63);
        v0 = (v0 >> 1) ^ (0xE100000000000000ULL & rmask);
    }

    obfy_store_be64(x, z0);
    obfy_store_be64(x + 8, z1);
}

static void obfy_ghash_update(uint8_t y[16], const uint8_t h[16], const uint8_t *data, size_t len)
{
    size_t off = 0u;
    size_t i;

    while (off < len)
    {
        size_t take = len - off;
        if (take > 16u)
            take = 16u;
        for (i = 0u; i < take; i++)
            y[i] ^= data[off + i];
        obfy_ghash_mul(y, h);
        off += take;
    }
}

int obfy_aes256_gcm_decrypt(
    const uint8_t key[OBFY_KEY_SIZE],
    const uint8_t nonce[OBFY_NONCE_SIZE],
    const uint8_t *aad,
    size_t aad_len,
    const uint8_t tag[OBFY_TAG_SIZE],
    const uint8_t *cipher,
    size_t cipher_len,
    uint8_t *plain_out)
{
    uint32_t rk[60];
    uint8_t zero[16];
    uint8_t h[16];
    uint8_t j0[16];
    uint8_t cb[16];
    uint8_t y[16];
    uint8_t len_block[16];
    uint8_t expected_tag[16];
    uint8_t stream[16];
    uint32_t ctr;
    size_t off;
    size_t i;
    int ok = 0;

    if (key == NULL || nonce == NULL || tag == NULL)
        return 0;
    if ((aad_len > 0u && aad == NULL) || (cipher_len > 0u && (cipher == NULL || plain_out == NULL)))
        return 0;
    if ((uint64_t)aad_len > (UINT64_MAX >> 3) || (uint64_t)cipher_len > 0xFFFFFFFE0ULL)
        return 0;

    memset(zero, 0, sizeof(zero));
    memset(y, 0, sizeof(y));
    obfy_aes256_expand_key(key, rk);
    obfy_aes256_encrypt_block(rk, zero, h);

    memcpy(j0, nonce, OBFY_NONCE_SIZE);
    j0[12] = 0u;
    j0[13] = 0u;
    j0[14] = 0u;
    j0[15] = 1u;

    if (aad_len > 0u)
        obfy_ghash_update(y, h, aad, aad_len);
    if (cipher_len > 0u)
        obfy_ghash_update(y, h, cipher, cipher_len);

    obfy_store_be64(len_block, (uint64_t)aad_len * 8ULL);
    obfy_store_be64(len_block + 8, (uint64_t)cipher_len * 8ULL);
    obfy_ghash_update(y, h, len_block, sizeof(len_block));

    obfy_aes256_encrypt_block(rk, j0, expected_tag);
    for (i = 0u; i < OBFY_TAG_SIZE; i++)
        expected_tag[i] ^= y[i];

    if (!obfy_ct_equal(expected_tag, tag, OBFY_TAG_SIZE))
    {
        if (cipher_len > 0u && plain_out != NULL)
            obfy_secure_zero(plain_out, cipher_len);
        goto cleanup;
    }

    memcpy(cb, j0, 16u);
    ctr = obfy_load_be32(cb + 12);
    off = 0u;
    while (off < cipher_len)
    {
        size_t take = cipher_len - off;
        if (take > 16u)
            take = 16u;
        ctr++;
        obfy_store_be32(cb + 12, ctr);
        obfy_aes256_encrypt_block(rk, cb, stream);
        for (i = 0u; i < take; i++)
            plain_out[off + i] = (uint8_t)(cipher[off + i] ^ stream[i]);
        off += take;
    }

    ok = 1;

cleanup:
    obfy_secure_zero(rk, sizeof(rk));
    obfy_secure_zero(h, sizeof(h));
    obfy_secure_zero(j0, sizeof(j0));
    obfy_secure_zero(cb, sizeof(cb));
    obfy_secure_zero(y, sizeof(y));
    obfy_secure_zero(len_block, sizeof(len_block));
    obfy_secure_zero(expected_tag, sizeof(expected_tag));
    obfy_secure_zero(stream, sizeof(stream));
    return ok;
}

/* ---- Portable ELF64 & Mach-O 64-bit binding hash helpers ---- */

static uint16_t obfy_read_u16_le(const uint8_t *p)
{
    return (uint16_t)((uint16_t)p[0] | ((uint16_t)p[1] << 8));
}

static uint32_t obfy_read_u32_le(const uint8_t *p)
{
    return (uint32_t)p[0] |
           ((uint32_t)p[1] << 8) |
           ((uint32_t)p[2] << 16) |
           ((uint32_t)p[3] << 24);
}

static uint64_t obfy_read_u64_le(const uint8_t *p)
{
    return (uint64_t)obfy_read_u32_le(p) | ((uint64_t)obfy_read_u32_le(p + 4) << 32);
}

static int obfy_sha256_hash_range(
    ObfySha256Ctx *sha,
    obfy_read_range_fn read_range,
    void *ctx,
    uint64_t offset,
    uint64_t len,
    uint8_t *scratch,
    size_t scratch_size)
{
    uint64_t remaining = len;
    uint64_t pos = offset;

    while (remaining > 0ULL)
    {
        size_t chunk = remaining > (uint64_t)scratch_size ? scratch_size : (size_t)remaining;
        if (!read_range(ctx, pos, scratch, chunk))
            return 0;
        obfy_sha256_update(sha, scratch, chunk);
        pos += (uint64_t)chunk;
        remaining -= (uint64_t)chunk;
    }

    return 1;
}

int obfy_compute_elf64_binding_hash(
    obfy_read_range_fn read_range,
    void *ctx,
    uint64_t file_size,
    uint8_t out_hash[OBFY_HASH_SIZE])
{
    uint8_t ehdr[64];
    uint8_t shdr[64];
    uint64_t e_shoff;
    uint16_t e_shentsize;
    uint16_t e_shnum;
    uint16_t e_shstrndx;
    uint64_t strtab_off;
    uint64_t strtab_size;
    uint8_t *strtab = NULL;
    uint8_t *scratch = NULL;
    typedef struct ObfyHashRange
    {
        uint64_t offset;
        uint64_t size;
    } ObfyHashRange;

    ObfyHashRange ranges[4];
    size_t range_count = 0u;
    int found_text = 0;
    int found_rodata = 0;
    int found_data_rel_ro = 0;
    int found_init_array = 0;
    uint16_t i;
    size_t r;
    ObfySha256Ctx sha;
    int ok = 0;

    if (read_range == NULL || out_hash == NULL || file_size < 64ULL)
        return 0;

    if (!read_range(ctx, 0ULL, ehdr, sizeof(ehdr)))
        return 0;

    if (ehdr[0] != 0x7Fu || ehdr[1] != (uint8_t)'E' || ehdr[2] != (uint8_t)'L' || ehdr[3] != (uint8_t)'F' ||
        ehdr[4] != 2u || /* ELFCLASS64 */
        ehdr[5] != 1u)   /* ELFDATA2LSB */
    {
        return 0;
    }

    e_shoff = obfy_read_u64_le(ehdr + 40);
    e_shentsize = obfy_read_u16_le(ehdr + 58);
    e_shnum = obfy_read_u16_le(ehdr + 60);
    e_shstrndx = obfy_read_u16_le(ehdr + 62);

    if (e_shentsize < 64u || e_shnum == 0u || e_shnum > 4096u || e_shstrndx >= e_shnum)
        return 0;
    if (e_shoff > file_size || (uint64_t)e_shnum * (uint64_t)e_shentsize > file_size - e_shoff)
        return 0;

    if (!read_range(ctx, e_shoff + (uint64_t)e_shstrndx * (uint64_t)e_shentsize, shdr, sizeof(shdr)))
        return 0;

    strtab_off = obfy_read_u64_le(shdr + 24);
    strtab_size = obfy_read_u64_le(shdr + 32);
    if (strtab_size == 0ULL || strtab_size > 16ULL * 1024ULL * 1024ULL ||
        strtab_off > file_size || strtab_size > file_size - strtab_off)
    {
        return 0;
    }

    strtab = (uint8_t *)malloc((size_t)strtab_size);
    if (strtab == NULL)
        return 0;
    if (!read_range(ctx, strtab_off, strtab, (size_t)strtab_size))
        goto cleanup;

    for (i = 0u; i < e_shnum; i++)
    {
        uint32_t sh_name;
        uint32_t sh_type;
        uint64_t sh_offset;
        uint64_t sh_size;
        const char *name;
        size_t max_name;

        if (!read_range(ctx, e_shoff + (uint64_t)i * (uint64_t)e_shentsize, shdr, sizeof(shdr)))
            goto cleanup;

        sh_name = obfy_read_u32_le(shdr + 0);
        sh_type = obfy_read_u32_le(shdr + 4);
        sh_offset = obfy_read_u64_le(shdr + 24);
        sh_size = obfy_read_u64_le(shdr + 32);

        if (sh_type == 8u || (uint64_t)sh_name >= strtab_size) /* SHT_NOBITS */
            continue;

        name = (const char *)(strtab + sh_name);
        max_name = (size_t)(strtab_size - (uint64_t)sh_name);
        if (memchr(name, '\0', max_name) == NULL)
            continue;

        if (!found_text && strcmp(name, ".text") == 0)
        {
            if (sh_size == 0ULL || sh_offset > file_size || sh_size > file_size - sh_offset)
                goto cleanup;
            found_text = 1;
            ranges[range_count].offset = sh_offset;
            ranges[range_count].size = sh_size;
            range_count++;
        }
        else if (!found_rodata && strcmp(name, ".rodata") == 0)
        {
            if (sh_size == 0ULL || sh_offset > file_size || sh_size > file_size - sh_offset)
                goto cleanup;
            found_rodata = 1;
            ranges[range_count].offset = sh_offset;
            ranges[range_count].size = sh_size;
            range_count++;
        }
        else if (!found_data_rel_ro && strcmp(name, ".data.rel.ro") == 0)
        {
            found_data_rel_ro = 1;
            if (sh_size > 0ULL)
            {
                if (sh_offset > file_size || sh_size > file_size - sh_offset)
                    goto cleanup;
                ranges[range_count].offset = sh_offset;
                ranges[range_count].size = sh_size;
                range_count++;
            }
        }
        else if (!found_init_array && strcmp(name, ".init_array") == 0)
        {
            found_init_array = 1;
            if (sh_size > 0ULL)
            {
                if (sh_offset > file_size || sh_size > file_size - sh_offset)
                    goto cleanup;
                ranges[range_count].offset = sh_offset;
                ranges[range_count].size = sh_size;
                range_count++;
            }
        }
    }

    if (!found_text || !found_rodata)
        goto cleanup;

    scratch = (uint8_t *)malloc(OBFY_HASH_CHUNK_SIZE);
    if (scratch == NULL)
        goto cleanup;

    obfy_sha256_init(&sha);
    for (r = 0u; r < range_count; r++)
    {
        if (!obfy_sha256_hash_range(&sha, read_range, ctx, ranges[r].offset, ranges[r].size, scratch, OBFY_HASH_CHUNK_SIZE))
        {
            obfy_secure_zero(&sha, sizeof(sha));
            goto cleanup;
        }
    }
    obfy_sha256_final(&sha, out_hash);
    ok = 1;

cleanup:
    if (scratch != NULL)
    {
        obfy_secure_zero(scratch, OBFY_HASH_CHUNK_SIZE);
        free(scratch);
    }
    if (strtab != NULL)
    {
        obfy_secure_zero(strtab, (size_t)strtab_size);
        free(strtab);
    }
    return ok;
}

static int obfy_macho_name_eq(const char field[16], const char *expected)
{
    size_t len = strlen(expected);
    if (len >= 16u)
        return 0;
    return memcmp(field, expected, len) == 0 && field[len] == '\0';
}

int obfy_compute_macho64_binding_hash(
    obfy_read_range_fn read_range,
    void *ctx,
    uint64_t file_size,
    uint8_t out_hash[OBFY_HASH_SIZE])
{
    uint8_t hdr[32];
    uint32_t magic;
    uint32_t ncmds;
    uint32_t sizeofcmds;
    uint32_t consumed = 0u;
    uint32_t i;
    typedef struct ObfyMachoRange
    {
        uint64_t offset;
        uint64_t size;
    } ObfyMachoRange;

    ObfyMachoRange ranges[4];
    size_t range_count = 0u;
    int found_text = 0;
    int found_text_const = 0;
    int found_data_const = 0;
    int found_mod_init_func = 0;
    size_t r;
    uint8_t *scratch = NULL;
    ObfySha256Ctx sha;
    int ok = 0;

    if (read_range == NULL || out_hash == NULL || file_size < 32ULL)
        return 0;

    if (!read_range(ctx, 0ULL, hdr, sizeof(hdr)))
        return 0;

    magic = obfy_read_u32_le(hdr + 0);
    ncmds = obfy_read_u32_le(hdr + 16);
    sizeofcmds = obfy_read_u32_le(hdr + 20);
    if (magic != 0xFEEDFACFu || ncmds == 0u || ncmds > 4096u || (uint64_t)sizeofcmds > file_size - 32ULL)
        return 0;

    for (i = 0u; i < ncmds; i++)
    {
        uint8_t lc[72];
        uint64_t cmd_off = 32ULL + (uint64_t)consumed;
        uint32_t cmd;
        uint32_t cmdsize;

        if (sizeofcmds - consumed < 8u)
            return 0;
        if (!read_range(ctx, cmd_off, lc, 8u))
            return 0;

        cmd = obfy_read_u32_le(lc + 0);
        cmdsize = obfy_read_u32_le(lc + 4);
        if (cmdsize < 8u || cmdsize > sizeofcmds - consumed)
            return 0;

        if (cmd == 0x19u) /* LC_SEGMENT_64 */
        {
            uint32_t nsects;
            uint32_t s;
            if (cmdsize < 72u)
                return 0;
            if (!read_range(ctx, cmd_off, lc, 72u))
                return 0;

            nsects = obfy_read_u32_le(lc + 64);
            if ((uint64_t)nsects > ((uint64_t)cmdsize - 72ULL) / 80ULL)
                return 0;

            if (obfy_macho_name_eq((const char *)(lc + 8), "__TEXT"))
            {
                for (s = 0u; s < nsects; s++)
                {
                    uint8_t sec[80];
                    uint64_t sec_size;
                    uint32_t sec_off;

                    if (!read_range(ctx, cmd_off + 72ULL + (uint64_t)s * 80ULL, sec, sizeof(sec)))
                        return 0;

                    sec_size = obfy_read_u64_le(sec + 40);
                    sec_off = obfy_read_u32_le(sec + 48);

                    if (!found_text && obfy_macho_name_eq((const char *)(sec + 0), "__text"))
                    {
                        if (sec_size == 0ULL || (uint64_t)sec_off > file_size || sec_size > file_size - (uint64_t)sec_off)
                            return 0;
                        found_text = 1;
                        ranges[range_count].offset = (uint64_t)sec_off;
                        ranges[range_count].size = sec_size;
                        range_count++;
                    }
                    else if (!found_text_const && obfy_macho_name_eq((const char *)(sec + 0), "__const"))
                    {
                        found_text_const = 1;
                        if (sec_size > 0ULL)
                        {
                            if ((uint64_t)sec_off > file_size || sec_size > file_size - (uint64_t)sec_off)
                                return 0;
                            ranges[range_count].offset = (uint64_t)sec_off;
                            ranges[range_count].size = sec_size;
                            range_count++;
                        }
                    }
                }
            }
            else if (obfy_macho_name_eq((const char *)(lc + 8), "__DATA_CONST"))
            {
                for (s = 0u; s < nsects; s++)
                {
                    uint8_t sec[80];
                    uint64_t sec_size;
                    uint32_t sec_off;

                    if (!read_range(ctx, cmd_off + 72ULL + (uint64_t)s * 80ULL, sec, sizeof(sec)))
                        return 0;

                    sec_size = obfy_read_u64_le(sec + 40);
                    sec_off = obfy_read_u32_le(sec + 48);

                    if (!found_data_const && obfy_macho_name_eq((const char *)(sec + 0), "__const"))
                    {
                        found_data_const = 1;
                        if (sec_size > 0ULL)
                        {
                            if ((uint64_t)sec_off > file_size || sec_size > file_size - (uint64_t)sec_off)
                                return 0;
                            ranges[range_count].offset = (uint64_t)sec_off;
                            ranges[range_count].size = sec_size;
                            range_count++;
                        }
                    }
                    else if (!found_mod_init_func && obfy_macho_name_eq((const char *)(sec + 0), "__mod_init_func"))
                    {
                        found_mod_init_func = 1;
                        if (sec_size > 0ULL)
                        {
                            if ((uint64_t)sec_off > file_size || sec_size > file_size - (uint64_t)sec_off)
                                return 0;
                            ranges[range_count].offset = (uint64_t)sec_off;
                            ranges[range_count].size = sec_size;
                            range_count++;
                        }
                    }
                }
            }
        }

        consumed += cmdsize;
    }

    if (!found_text)
        return 0;

    scratch = (uint8_t *)malloc(OBFY_HASH_CHUNK_SIZE);
    if (scratch == NULL)
        return 0;

    obfy_sha256_init(&sha);
    for (r = 0u; r < range_count; r++)
    {
        if (!obfy_sha256_hash_range(&sha, read_range, ctx, ranges[r].offset, ranges[r].size, scratch, OBFY_HASH_CHUNK_SIZE))
        {
            obfy_secure_zero(&sha, sizeof(sha));
            goto cleanup;
        }
    }
    obfy_sha256_final(&sha, out_hash);
    ok = 1;

cleanup:
    obfy_secure_zero(scratch, OBFY_HASH_CHUNK_SIZE);
    free(scratch);
    return ok;
}

/* ---- Pure-C RFC 1951 raw DEFLATE inflate ---- */

#define OBFY_HUFF_MAX_BITS 15u
#define OBFY_HUFF_FAST_BITS 9u
#define OBFY_HUFF_FAST_SIZE (1u << OBFY_HUFF_FAST_BITS)

typedef struct ObfyBitStream
{
    const uint8_t *src;
    size_t src_len;
    size_t pos;
    uint64_t bitbuf;
    unsigned int bitcnt;
} ObfyBitStream;

typedef struct ObfyHuff
{
    uint16_t counts[OBFY_HUFF_MAX_BITS + 1u];
    uint16_t symbols[288];
    uint16_t fast[OBFY_HUFF_FAST_SIZE];
    int total_symbols;
} ObfyHuff;

static unsigned int obfy_bitrev(unsigned int code, unsigned int bits)
{
    unsigned int rev = 0u;
    unsigned int i;
    for (i = 0u; i < bits; i++)
    {
        rev = (rev << 1) | (code & 1u);
        code >>= 1;
    }
    return rev;
}

static int obfy_bs_fill(ObfyBitStream *bs, unsigned int need)
{
    while (bs->bitcnt < need)
    {
        if (bs->pos >= bs->src_len)
            return 0;
        bs->bitbuf |= (uint64_t)bs->src[bs->pos++] << bs->bitcnt;
        bs->bitcnt += 8u;
    }
    return 1;
}

static void obfy_bs_refill_best_effort(ObfyBitStream *bs, unsigned int target)
{
    while (bs->bitcnt < target && bs->pos < bs->src_len)
    {
        bs->bitbuf |= (uint64_t)bs->src[bs->pos++] << bs->bitcnt;
        bs->bitcnt += 8u;
    }
}

static int obfy_bs_bits(ObfyBitStream *bs, unsigned int n, uint32_t *out)
{
    if (n == 0u)
    {
        *out = 0u;
        return 1;
    }
    if (!obfy_bs_fill(bs, n))
        return 0;
    *out = (uint32_t)(bs->bitbuf & ((1ULL << n) - 1ULL));
    bs->bitbuf >>= n;
    bs->bitcnt -= n;
    return 1;
}

static void obfy_bs_align_byte(ObfyBitStream *bs)
{
    unsigned int drop = bs->bitcnt & 7u;
    bs->bitbuf >>= drop;
    bs->bitcnt -= drop;
    /* Rewind any whole prefetched bytes back into the byte cursor. */
    bs->pos -= (size_t)(bs->bitcnt >> 3);
    bs->bitbuf = 0ULL;
    bs->bitcnt = 0u;
}

static int obfy_huff_build(ObfyHuff *h, const uint8_t *lengths, int num_syms)
{
    uint16_t offs[OBFY_HUFF_MAX_BITS + 1u];
    int left;
    unsigned int len;
    int sym;
    unsigned int code;
    unsigned int idx;

    if (num_syms <= 0 || num_syms > 288)
        return 0;

    memset(h, 0, sizeof(*h));

    for (sym = 0; sym < num_syms; sym++)
    {
        if (lengths[sym] > OBFY_HUFF_MAX_BITS)
            return 0;
        if (lengths[sym] > 0u)
        {
            h->counts[lengths[sym]]++;
            h->total_symbols++;
        }
    }

    if (h->total_symbols == 0)
        return 1;

    left = 1;
    for (len = 1u; len <= OBFY_HUFF_MAX_BITS; len++)
    {
        left <<= 1;
        left -= (int)h->counts[len];
        if (left < 0)
            return 0;
    }

    offs[1] = 0u;
    for (len = 1u; len < OBFY_HUFF_MAX_BITS; len++)
        offs[len + 1u] = (uint16_t)(offs[len] + h->counts[len]);

    for (sym = 0; sym < num_syms; sym++)
    {
        uint8_t l = lengths[sym];
        if (l > 0u)
            h->symbols[offs[l]++] = (uint16_t)sym;
    }

    code = 0u;
    idx = 0u;
    for (len = 1u; len <= OBFY_HUFF_FAST_BITS; len++)
    {
        unsigned int count = h->counts[len];
        unsigned int j;
        unsigned int step = 1u << len;
        for (j = 0u; j < count; j++)
        {
            uint16_t s = h->symbols[idx++];
            unsigned int rev = obfy_bitrev(code, len);
            uint16_t entry = (uint16_t)((len << 12) | (unsigned int)s);
            unsigned int fill;
            for (fill = rev; fill < OBFY_HUFF_FAST_SIZE; fill += step)
                h->fast[fill] = entry;
            code++;
        }
        code <<= 1;
    }

    return 1;
}

static int obfy_huff_decode(ObfyBitStream *bs, const ObfyHuff *h, int *out_sym)
{
    int code = 0;
    int first = 0;
    int index = 0;
    unsigned int len;

    if (h->total_symbols == 0)
        return 0;

    obfy_bs_refill_best_effort(bs, OBFY_HUFF_FAST_BITS);
    if (bs->bitcnt > 0u)
    {
        uint16_t entry = h->fast[bs->bitbuf & (OBFY_HUFF_FAST_SIZE - 1u)];
        unsigned int flen = (unsigned int)(entry >> 12);
        if (flen != 0u && flen <= bs->bitcnt)
        {
            bs->bitbuf >>= flen;
            bs->bitcnt -= flen;
            *out_sym = (int)(entry & 0x0FFFu);
            return 1;
        }
    }

    for (len = 1u; len <= OBFY_HUFF_MAX_BITS; len++)
    {
        uint32_t bit = 0u;
        int count;
        if (!obfy_bs_bits(bs, 1u, &bit))
            return 0;
        code = (code << 1) | (int)bit;
        count = (int)h->counts[len];
        if (code - count < first)
        {
            *out_sym = (int)h->symbols[index + (code - first)];
            return 1;
        }
        index += count;
        first = (first + count) << 1;
    }

    return 0;
}

static int obfy_inflate_codes(
    ObfyBitStream *bs,
    const ObfyHuff *litlen,
    const ObfyHuff *dist_huff,
    uint8_t *dst,
    size_t dst_cap,
    size_t *out_pos)
{
    static const uint16_t len_base[29] = {
        3u, 4u, 5u, 6u, 7u, 8u, 9u, 10u, 11u, 13u, 15u, 17u, 19u, 23u, 27u, 31u,
        35u, 43u, 51u, 59u, 67u, 83u, 99u, 115u, 131u, 163u, 195u, 227u, 258u
    };
    static const uint8_t len_extra[29] = {
        0u, 0u, 0u, 0u, 0u, 0u, 0u, 0u, 1u, 1u, 1u, 1u, 2u, 2u, 2u, 2u,
        3u, 3u, 3u, 3u, 4u, 4u, 4u, 4u, 5u, 5u, 5u, 5u, 0u
    };
    static const uint16_t dist_base[30] = {
        1u, 2u, 3u, 4u, 5u, 7u, 9u, 13u, 17u, 25u, 33u, 49u, 65u, 97u, 129u, 193u,
        257u, 385u, 513u, 769u, 1025u, 1537u, 2049u, 3073u, 4097u, 6145u, 8193u, 12289u, 16385u, 24577u
    };
    static const uint8_t dist_extra[30] = {
        0u, 0u, 0u, 0u, 1u, 1u, 2u, 2u, 3u, 3u, 4u, 4u, 5u, 5u, 6u, 6u,
        7u, 7u, 8u, 8u, 9u, 9u, 10u, 10u, 11u, 11u, 12u, 12u, 13u, 13u
    };

    for (;;)
    {
        int sym = 0;
        if (!obfy_huff_decode(bs, litlen, &sym))
            return 0;

        if (sym < 256)
        {
            if (*out_pos >= dst_cap)
                return 0;
            dst[(*out_pos)++] = (uint8_t)sym;
        }
        else if (sym == 256)
        {
            return 1;
        }
        else
        {
            int lidx = sym - 257;
            uint32_t extra = 0u;
            size_t match_len;
            int dsym = 0;
            size_t dist;
            size_t k;

            if (lidx < 0 || lidx >= 29)
                return 0;
            if (!obfy_bs_bits(bs, len_extra[lidx], &extra))
                return 0;
            match_len = (size_t)len_base[lidx] + (size_t)extra;

            if (!obfy_huff_decode(bs, dist_huff, &dsym))
                return 0;
            if (dsym < 0 || dsym >= 30)
                return 0;
            if (!obfy_bs_bits(bs, dist_extra[dsym], &extra))
                return 0;
            dist = (size_t)dist_base[dsym] + (size_t)extra;

            if (dist == 0u || dist > *out_pos || match_len > dst_cap - *out_pos)
                return 0;

            for (k = 0u; k < match_len; k++)
                dst[*out_pos + k] = dst[*out_pos - dist + k];
            *out_pos += match_len;
        }
    }
}

int obfy_deflate_inflate(
    const uint8_t *src,
    size_t src_len,
    uint8_t *dst,
    size_t expected_dst_len)
{
    static const uint8_t cl_order[19] = {
        16u, 17u, 18u, 0u, 8u, 7u, 9u, 6u, 10u, 5u, 11u, 4u, 12u, 3u, 13u, 2u, 14u, 1u, 15u
    };
    ObfyBitStream bs;
    ObfyHuff *litlen = NULL;
    ObfyHuff *dist_huff = NULL;
    size_t out_pos = 0u;
    int fixed_built = 0;
    int ok = 0;

    if (src == NULL && src_len > 0u)
        return 0;
    if (dst == NULL && expected_dst_len > 0u)
        return 0;

    litlen = (ObfyHuff *)malloc(sizeof(ObfyHuff));
    dist_huff = (ObfyHuff *)malloc(sizeof(ObfyHuff));
    if (litlen == NULL || dist_huff == NULL)
        goto cleanup;

    bs.src = src;
    bs.src_len = src_len;
    bs.pos = 0u;
    bs.bitbuf = 0ULL;
    bs.bitcnt = 0u;

    for (;;)
    {
        uint32_t bfinal = 0u;
        uint32_t btype = 0u;

        if (!obfy_bs_bits(&bs, 1u, &bfinal) || !obfy_bs_bits(&bs, 2u, &btype))
            goto cleanup;

        if (btype == 0u)
        {
            uint16_t len;
            uint16_t nlen;
            obfy_bs_align_byte(&bs);
            if (bs.src_len - bs.pos < 4u)
                goto cleanup;
            len = obfy_read_u16_le(bs.src + bs.pos);
            nlen = obfy_read_u16_le(bs.src + bs.pos + 2u);
            bs.pos += 4u;
            if ((uint16_t)(len ^ 0xFFFFu) != nlen)
                goto cleanup;
            if (bs.src_len - bs.pos < (size_t)len || expected_dst_len - out_pos < (size_t)len)
                goto cleanup;
            if (len > 0u)
            {
                memcpy(dst + out_pos, bs.src + bs.pos, (size_t)len);
                bs.pos += (size_t)len;
                out_pos += (size_t)len;
            }
        }
        else if (btype == 1u)
        {
            if (!fixed_built)
            {
                uint8_t lengths[288];
                int i;
                for (i = 0; i < 144; i++) lengths[i] = 8u;
                for (; i < 256; i++) lengths[i] = 9u;
                for (; i < 280; i++) lengths[i] = 7u;
                for (; i < 288; i++) lengths[i] = 8u;
                if (!obfy_huff_build(litlen, lengths, 288))
                    goto cleanup;
                for (i = 0; i < 32; i++) lengths[i] = 5u;
                if (!obfy_huff_build(dist_huff, lengths, 32))
                    goto cleanup;
                fixed_built = 1;
            }
            if (!obfy_inflate_codes(&bs, litlen, dist_huff, dst, expected_dst_len, &out_pos))
                goto cleanup;
        }
        else if (btype == 2u)
        {
            uint32_t hlit_r = 0u;
            uint32_t hdist_r = 0u;
            uint32_t hclen_r = 0u;
            int hlit;
            int hdist;
            int hclen;
            int total;
            int i;
            uint8_t cl_lengths[19];
            uint8_t lengths[288 + 32];
            ObfyHuff cl_huff;

            fixed_built = 0;
            if (!obfy_bs_bits(&bs, 5u, &hlit_r) ||
                !obfy_bs_bits(&bs, 5u, &hdist_r) ||
                !obfy_bs_bits(&bs, 4u, &hclen_r))
            {
                goto cleanup;
            }

            hlit = (int)hlit_r + 257;
            hdist = (int)hdist_r + 1;
            hclen = (int)hclen_r + 4;
            if (hlit > 286 || hdist > 30)
                goto cleanup;

            memset(cl_lengths, 0, sizeof(cl_lengths));
            for (i = 0; i < hclen; i++)
            {
                uint32_t v = 0u;
                if (!obfy_bs_bits(&bs, 3u, &v))
                    goto cleanup;
                cl_lengths[cl_order[i]] = (uint8_t)v;
            }

            if (!obfy_huff_build(&cl_huff, cl_lengths, 19))
                goto cleanup;

            total = hlit + hdist;
            i = 0;
            while (i < total)
            {
                int sym = 0;
                if (!obfy_huff_decode(&bs, &cl_huff, &sym))
                    goto cleanup;
                if (sym < 16)
                {
                    lengths[i++] = (uint8_t)sym;
                }
                else
                {
                    uint32_t extra = 0u;
                    int repeat;
                    uint8_t val = 0u;

                    if (sym == 16)
                    {
                        if (i == 0 || !obfy_bs_bits(&bs, 2u, &extra))
                            goto cleanup;
                        val = lengths[i - 1];
                        repeat = (int)extra + 3;
                    }
                    else if (sym == 17)
                    {
                        if (!obfy_bs_bits(&bs, 3u, &extra))
                            goto cleanup;
                        repeat = (int)extra + 3;
                    }
                    else if (sym == 18)
                    {
                        if (!obfy_bs_bits(&bs, 7u, &extra))
                            goto cleanup;
                        repeat = (int)extra + 11;
                    }
                    else
                    {
                        goto cleanup;
                    }

                    if (i + repeat > total)
                        goto cleanup;
                    while (repeat-- > 0)
                        lengths[i++] = val;
                }
            }

            if (lengths[256] == 0u)
                goto cleanup;
            if (!obfy_huff_build(litlen, lengths, hlit) ||
                !obfy_huff_build(dist_huff, lengths + hlit, hdist))
            {
                goto cleanup;
            }
            if (!obfy_inflate_codes(&bs, litlen, dist_huff, dst, expected_dst_len, &out_pos))
                goto cleanup;
        }
        else
        {
            goto cleanup;
        }

        if (bfinal != 0u)
            break;
    }

    ok = (out_pos == expected_dst_len) ? 1 : 0;

cleanup:
    free(litlen);
    free(dist_huff);
    return ok;
}

static uint32_t obfy_rotl32(uint32_t v, uint32_t r)
{
    r &= 31u;
    if (r == 0u)
        return v;
    return (v << r) | (v >> (32u - r));
}

static uint8_t obfy_rotl8(uint8_t v, uint32_t r)
{
    r &= 7u;
    if (r == 0u)
        return v;
    return (uint8_t)((v << r) | (v >> (8u - r)));
}

static uint32_t obfy_read_le32_bytes(const uint8_t *p)
{
    return (uint32_t)p[0] |
           ((uint32_t)p[1] << 8) |
           ((uint32_t)p[2] << 16) |
           ((uint32_t)p[3] << 24);
}

static void obfy_write_le32_bytes(uint8_t *p, uint32_t v)
{
    p[0] = (uint8_t)(v & 0xFFu);
    p[1] = (uint8_t)((v >> 8) & 0xFFu);
    p[2] = (uint8_t)((v >> 16) & 0xFFu);
    p[3] = (uint8_t)((v >> 24) & 0xFFu);
}

void obfy_derive_key_poly(
    const uint8_t key_share_a[OBFY_KEY_SIZE],
    const uint8_t key_share_b[OBFY_KEY_SIZE],
    const uint8_t nonce[OBFY_NONCE_SIZE],
    const uint8_t binding_hash[OBFY_HASH_SIZE],
    const uint8_t program[OBFY_POLY_KDF_SIZE],
    uint8_t out_key[OBFY_KEY_SIZE])
{
    uint8_t seed_bytes[OBFY_KEY_SIZE];
    uint32_t state[8];
    uint8_t hash_in[OBFY_KEY_SIZE + OBFY_NONCE_SIZE];
    uint8_t mask[OBFY_HASH_SIZE];
    size_t i;

    for (i = 0u; i < OBFY_KEY_SIZE; i++)
    {
        seed_bytes[i] = (uint8_t)(key_share_a[i] ^
                                  nonce[i % OBFY_NONCE_SIZE] ^
                                  binding_hash[i]);
    }
    for (i = 0u; i < 8u; i++)
        state[i] = obfy_read_le32_bytes(seed_bytes + i * 4u);

    for (i = 0u; i < OBFY_POLY_KDF_OPS; i++)
    {
        uint8_t op = (uint8_t)(program[i * 4u + 0u] & 7u);
        uint8_t d = (uint8_t)(program[i * 4u + 1u] & 7u);
        uint8_t s = (uint8_t)(program[i * 4u + 2u] & 7u);
        uint8_t imm = program[i * 4u + 3u];
        switch (op)
        {
            case 0u:
                state[d] = state[d] + state[s] + ((uint32_t)imm * 0x9E3779B9u);
                break;
            case 1u:
                state[d] = state[d] - state[s] - ((uint32_t)imm * 0x85EBCA6Bu);
                break;
            case 2u:
                state[d] ^= obfy_rotl32(state[s], ((uint32_t)imm & 31u) | 1u);
                break;
            case 3u:
                state[d] = obfy_rotl32(state[d], ((uint32_t)imm & 31u) | 1u) ^ (uint32_t)imm;
                break;
            case 4u:
                state[d] *= (((uint32_t)(imm | 1u) * 0x01000193u) | 1u);
                break;
            case 5u:
                state[d] ^= (state[s] >> (((uint32_t)imm & 15u) + 1u)) ^
                            (state[d] << (((uint32_t)imm & 7u) + 1u));
                break;
            case 6u:
            {
                uint32_t v = state[d];
                uint8_t b0 = (uint8_t)(obfy_rotl8((uint8_t)((uint8_t)(v & 0xFFu) * 0xB5u + 0x63u), 3u) ^ imm);
                uint8_t b1 = (uint8_t)(obfy_rotl8((uint8_t)((uint8_t)((v >> 8) & 0xFFu) * 0xB5u + 0x63u), 3u) ^ imm);
                uint8_t b2 = (uint8_t)(obfy_rotl8((uint8_t)((uint8_t)((v >> 16) & 0xFFu) * 0xB5u + 0x63u), 3u) ^ imm);
                uint8_t b3 = (uint8_t)(obfy_rotl8((uint8_t)((uint8_t)((v >> 24) & 0xFFu) * 0xB5u + 0x63u), 3u) ^ imm);
                state[d] = (uint32_t)b0 | ((uint32_t)b1 << 8) | ((uint32_t)b2 << 16) | ((uint32_t)b3 << 24);
                break;
            }
            default:
                state[d] = (state[d] + obfy_rotl32(state[s], 13u)) ^ 0x517CC1B7u ^ ((uint32_t)imm << 24);
                break;
        }
    }

    for (i = 0u; i < 8u; i++)
        obfy_write_le32_bytes(hash_in + i * 4u, state[i]);
    memcpy(hash_in + OBFY_KEY_SIZE, nonce, OBFY_NONCE_SIZE);
    obfy_sha256(hash_in, sizeof(hash_in), mask);

    for (i = 0u; i < OBFY_KEY_SIZE; i++)
        out_key[i] = (uint8_t)(key_share_b[i] ^ mask[i]);

    obfy_secure_zero(seed_bytes, sizeof(seed_bytes));
    obfy_secure_zero(state, sizeof(state));
    obfy_secure_zero(hash_in, sizeof(hash_in));
    obfy_secure_zero(mask, sizeof(mask));
}
