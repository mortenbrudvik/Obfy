#ifndef OBFY_HOST_CORE_H
#define OBFY_HOST_CORE_H

#include <assert.h>
#include <stddef.h>
#include <stdint.h>
#include <wchar.h>

#ifdef __cplusplus
extern "C" {
#endif

#define OBFY_HEADER_SIZE 148u
#define OBFY_OVERLAY_VERSION 3u
#define OBFY_FLAG_AES_GCM (1u << 0)
#define OBFY_FLAG_VERIFY_RUNTIMECONFIG (1u << 1)
#define OBFY_FLAG_ANTI_DEBUG (1u << 2)
#define OBFY_FLAG_JIT_HOOK (1u << 3)
#define OBFY_FLAG_SELF_CONTAINED (1u << 4)
#define OBFY_FLAG_SINGLE_FILE_BUNDLE (1u << 5)
#define OBFY_FLAG_POLY_KDF (1u << 6)
#define OBFY_FLAG_NATIVE_VM (1u << 7)
#define OBFY_FLAG_REQUIRED (OBFY_FLAG_AES_GCM | OBFY_FLAG_VERIFY_RUNTIMECONFIG)
#define OBFY_FLAG_ALL_VALID (OBFY_FLAG_AES_GCM | OBFY_FLAG_VERIFY_RUNTIMECONFIG | OBFY_FLAG_ANTI_DEBUG | OBFY_FLAG_JIT_HOOK | OBFY_FLAG_SELF_CONTAINED | OBFY_FLAG_SINGLE_FILE_BUNDLE | OBFY_FLAG_POLY_KDF | OBFY_FLAG_NATIVE_VM)
#define OBFY_POLY_KDF_SIZE 64u
#define OBFY_POLY_KDF_OPS 16u
#define OBFY_JIT_TABLE_MAGIC 0x31544A4Fu /* "OJT1" LE */
#define OBFY_JIT_TABLE_VERSION 1u
#define OBFY_BUNDLE_REF_MAGIC 0x3152424Fu /* "OBR1" LE */
#define OBFY_BUNDLE_REF_VERSION 1u
#define OBFY_BUNDLE_REF_SIZE 48u
#define OBFY_BUNDLE_ARCHIVE_MAGIC 0x3142424Fu /* "OBB1" LE */
#define OBFY_BUNDLE_ARCHIVE_VERSION 1u
#define OBFY_BUNDLE_ARCHIVE_HEADER_SIZE 16u
#define OBFY_BUNDLE_ENTRY_HEADER_SIZE 16u
#define OBFY_BUNDLE_METHOD_STORED 0u
#define OBFY_BUNDLE_METHOD_DEFLATE 1u
#define OBFY_BUNDLE_MAX_PATH 260u
#define OBFY_CORJIT_OUTOFMEM ((int32_t)0x8007000Eu)
#define OBFY_NONCE_SIZE 12u
#define OBFY_KEY_SIZE 32u
#define OBFY_HASH_SIZE 32u
#define OBFY_TAG_SIZE 16u
#define OBFY_BOOTSTRAP_HEADER_SIZE (OBFY_NONCE_SIZE + OBFY_TAG_SIZE)
#define OBFY_AAD_SIZE 132u
#define OBFY_MAX_AAD_SIZE (OBFY_AAD_SIZE + OBFY_POLY_KDF_SIZE)
#define OBFY_HASH_CHUNK_SIZE 16384u
#define OBFY_OVERLAY_MAGIC "OBP1"
/* ASCII "OBPYOVL1" as little-endian uint64. Use only once (to initialize ObfyOverlayOffset). */
#define OBFY_SENTINEL 0x314C564F5950424FULL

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

typedef struct ObfyBundleRefHeader
{
    uint32_t magic;
    uint32_t version;
    uint64_t bundle_length;
    uint8_t bundle_sha256[OBFY_HASH_SIZE];
} ObfyBundleRefHeader;

typedef struct ObfyBundleArchiveHeader
{
    uint32_t magic;
    uint32_t version;
    uint32_t file_count;
    uint32_t flags;
} ObfyBundleArchiveHeader;

typedef struct ObfyBundleEntryHeader
{
    uint16_t path_len;
    uint16_t mode;
    uint32_t uncompressed_size;
    uint32_t compressed_size;
    uint32_t method;
} ObfyBundleEntryHeader;
#pragma pack(pop)

static_assert(sizeof(ObfyOverlayHeader) == OBFY_HEADER_SIZE, "overlay header must be 148 bytes");
static_assert(offsetof(ObfyOverlayHeader, tag) == OBFY_AAD_SIZE, "AAD must cover header prefix before tag");
static_assert(sizeof(ObfyJitTableHeader) == 48u, "OJT1 header must be 48 bytes");
static_assert(sizeof(ObfyJitMethodEntry) == 48u, "OJT1 entry must be 48 bytes");
static_assert(sizeof(ObfyBundleRefHeader) == OBFY_BUNDLE_REF_SIZE, "OBR1 header must be 48 bytes");
static_assert(sizeof(ObfyBundleArchiveHeader) == OBFY_BUNDLE_ARCHIVE_HEADER_SIZE, "OBB1 header must be 16 bytes");
static_assert(sizeof(ObfyBundleEntryHeader) == OBFY_BUNDLE_ENTRY_HEADER_SIZE, "OBB1 entry header must be 16 bytes");

typedef struct ObfySha256Ctx
{
    uint32_t state[8];
    uint64_t bit_len;
    uint8_t buf[64];
    size_t buf_len;
} ObfySha256Ctx;

typedef int (*obfy_read_range_fn)(void *ctx, uint64_t offset, void *buf, size_t len);

void obfy_secure_zero(void *ptr, size_t len);
int obfy_ct_equal(const uint8_t *a, const uint8_t *b, size_t len);
int obfy_overlay_is_unpatched(uint64_t offset);
void obfy_decode_astr(char *dst, const uint8_t *enc, size_t count, uint8_t mask, uint8_t step);
void obfy_decode_wstr(wchar_t *dst, const uint16_t *enc, size_t count, uint16_t mask, uint16_t step);
uint8_t obfy_key_stream_byte(
    const uint8_t master_key[OBFY_KEY_SIZE],
    uint32_t j,
    uint32_t nonce_lo,
    uint32_t nonce_hi);

int obfy_validate_overlay_header(
    const ObfyOverlayHeader *hdr,
    uint64_t file_size,
    uint64_t overlay_offset);

void obfy_derive_key_poly(
    const uint8_t key_share_a[OBFY_KEY_SIZE],
    const uint8_t key_share_b[OBFY_KEY_SIZE],
    const uint8_t nonce[OBFY_NONCE_SIZE],
    const uint8_t binding_hash[OBFY_HASH_SIZE],
    const uint8_t program[OBFY_POLY_KDF_SIZE],
    uint8_t out_key[OBFY_KEY_SIZE]);

int jit_table_magic_valid(uint32_t magic);
int obfy_jit_compare_entries(const void *lhs, const void *rhs);
const ObfyJitMethodEntry *obfy_jit_find_entry(
    const ObfyJitMethodEntry *entries,
    uint32_t count,
    const uint8_t *il_code,
    uint32_t il_size);

int obfy_bundle_ref_magic_valid(uint32_t magic);
int obfy_bundle_archive_magic_valid(uint32_t magic);
int obfy_parse_bundle_ref(
    uint8_t *plain,
    uint32_t plain_len,
    ObfyBundleRefHeader *out_ref,
    uint8_t **out_rest,
    uint32_t *out_rest_len);
int obfy_bundle_path_is_safe(const char *path, size_t len);
void obfy_hex_encode_lower(const uint8_t *src, size_t len, char *dst_out);
int obfy_deflate_inflate(
    const uint8_t *src,
    size_t src_len,
    uint8_t *dst,
    size_t expected_dst_len);

void obfy_sha256_init(ObfySha256Ctx *ctx);
void obfy_sha256_update(ObfySha256Ctx *ctx, const uint8_t *data, size_t len);
void obfy_sha256_final(ObfySha256Ctx *ctx, uint8_t out[OBFY_HASH_SIZE]);
void obfy_sha256(const uint8_t *data, size_t len, uint8_t out[OBFY_HASH_SIZE]);

int obfy_aes256_gcm_decrypt(
    const uint8_t key[OBFY_KEY_SIZE],
    const uint8_t nonce[OBFY_NONCE_SIZE],
    const uint8_t *aad,
    size_t aad_len,
    const uint8_t tag[OBFY_TAG_SIZE],
    const uint8_t *cipher,
    size_t cipher_len,
    uint8_t *plain_out);

int obfy_compute_elf64_binding_hash(
    obfy_read_range_fn read_range,
    void *ctx,
    uint64_t file_size,
    uint8_t out_hash[OBFY_HASH_SIZE]);

int obfy_compute_macho64_binding_hash(
    obfy_read_range_fn read_range,
    void *ctx,
    uint64_t file_size,
    uint8_t out_hash[OBFY_HASH_SIZE]);

#ifdef __cplusplus
}
#endif

#endif /* OBFY_HOST_CORE_H */
