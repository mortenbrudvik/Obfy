#include "vm_core.h"
#include "host_core.h"

#include <limits.h>
#include <math.h>
#include <stdlib.h>
#include <string.h>

#if defined(_WIN32)
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#endif

/* Canonical VmOp codes matching Src/Obfy.Core/Virtualization/VmIsa.cs (1..125). */
enum
{
    OP_LDC_I4 = 1, OP_LDC_I8 = 2, OP_LDC_R4 = 3, OP_LDC_R8 = 4, OP_LDNULL = 5, OP_LDSTR = 6,
    OP_LDARG = 7, OP_STARG = 8, OP_LDLOC = 9, OP_STLOC = 10, OP_DUP = 11, OP_POP = 12,
    OP_ADD = 13, OP_SUB = 14, OP_MUL = 15, OP_DIV = 16, OP_REM = 17, OP_DIV_UN = 18, OP_REM_UN = 19,
    OP_AND = 20, OP_OR = 21, OP_XOR = 22, OP_NOT = 23, OP_NEG = 24, OP_SHL = 25, OP_SHR = 26, OP_SHR_UN = 27,
    OP_CONV_I4 = 28, OP_CONV_I8 = 29, OP_CONV_R4 = 30, OP_CONV_R8 = 31, OP_CONV_U4 = 32, OP_CONV_U8 = 33,
    OP_CEQ = 34, OP_CGT = 35, OP_CGT_UN = 36, OP_CLT = 37, OP_CLT_UN = 38,
    OP_BR = 39, OP_BRTRUE = 40, OP_BRFALSE = 41, OP_BEQ = 42, OP_BNE = 43,
    OP_BLT = 44, OP_BLE = 45, OP_BGT = 46, OP_BGE = 47,
    OP_BLT_UN = 48, OP_BLE_UN = 49, OP_BGT_UN = 50, OP_BGE_UN = 51,
    OP_NEWOBJ = 52, OP_CALL = 53, OP_CALLVIRT = 54, OP_CALL_VM = 55,
    OP_LDFLD = 56, OP_STFLD = 57, OP_LDSFLD = 58, OP_STSFLD = 59,
    OP_BOX = 60, OP_UNBOX_ANY = 61, OP_CASTCLASS = 62, OP_ISINST = 63,
    OP_NEWARR = 64, OP_LDLEN = 65,
    OP_LDELEM_I4 = 66, OP_LDELEM_I8 = 67, OP_LDELEM_R4 = 68, OP_LDELEM_R8 = 69, OP_LDELEM_REF = 70,
    OP_STELEM_I4 = 71, OP_STELEM_I8 = 72, OP_STELEM_R4 = 73, OP_STELEM_R8 = 74, OP_STELEM_REF = 75,
    OP_THROW = 76, OP_RET = 77, OP_SWITCH = 78,
    OP_LDSTR_POOL = 79, OP_LDC_I4_POOL = 80, OP_LDC_I8_POOL = 81, OP_LDC_R4_POOL = 82, OP_LDC_R8_POOL = 83,
    OP_LEAVE = 84, OP_ENDFINALLY = 85, OP_RETHROW = 86,
    OP_LDLOC_LDCI4_ADD = 87, OP_LDLOC_INC_STLOC = 88, OP_LDLOC_LDLOC_ADD = 89, OP_LDARG0_LDARG1_ADD = 90,
    OP_LDLOC_LDCI4_BLT = 91, OP_LDLOC_LDLOC_BLT = 92, OP_LDARG_LDCI4_ADD = 93, OP_LDCI4_STLOC = 94,
    OP_LDLOCA = 95, OP_LDARGA = 96,
    OP_LDIND_I1 = 97, OP_LDIND_U1 = 98, OP_LDIND_I2 = 99, OP_LDIND_U2 = 100,
    OP_LDIND_I4 = 101, OP_LDIND_U4 = 102, OP_LDIND_I8 = 103, OP_LDIND_R4 = 104, OP_LDIND_R8 = 105, OP_LDIND_REF = 106,
    OP_STIND_I1 = 107, OP_STIND_I2 = 108, OP_STIND_I4 = 109, OP_STIND_I8 = 110, OP_STIND_R4 = 111, OP_STIND_R8 = 112, OP_STIND_REF = 113,
    OP_INITOBJ = 114, OP_LDOBJ = 115, OP_STOBJ = 116, OP_CALLVIRT_CONSTRAINED = 117,
    OP_ENDFILTER = 118, OP_CONV_I = 119, OP_CONV_U = 120,
    OP_LDIND_I = 121, OP_STIND_I = 122, OP_LDELEM_I = 123, OP_STELEM_I = 124,
    OP_SYNC_ROLL = 125
};

enum
{
    EH_KIND_CATCH = 0u,
    EH_KIND_FINALLY = 1u,
    EH_KIND_FAULT = 2u,
    EH_KIND_FILTER = 3u
};

typedef struct NativeEhClause
{
    uint16_t try_start;
    uint16_t try_end;
    uint16_t handler_start;
    uint16_t handler_end;
    uint8_t kind;
    uint16_t catch_type_idx;
} NativeEhClause;

typedef struct NativeVmImage
{
    int loaded;
    uint32_t method_count;
    uint32_t code_len;
    uint32_t eh_clause_count;
    uint32_t method_table_count;
    uint32_t id_mask;
    uint32_t host_flags;
    uint8_t op_map[256];
    uint8_t xor_key[8];
    int32_t *starts;
    uint8_t *local_counts;
    uint8_t *max_stacks;
    uint8_t *return_kinds;
    int32_t *arg_counts;
    uint16_t *method_sig_info;
    int32_t *eh_starts;
    NativeEhClause *eh_clauses;
    uint8_t *code;
} NativeVmImage;

static NativeVmImage g_vm;

static int vm_magic_valid(uint32_t magic)
{
    /* Masked XOR check for 0x31564E4Fu ("ONV1" LE) with zero plaintext magic in .text. */
    volatile uint32_t mask = 0x6C9A2E53u;
    volatile uint32_t masked_expected = 0x5DCC601Cu;
    return (magic ^ mask) == masked_expected ? 1 : 0;
}

static uint32_t read_le32(const uint8_t *p)
{
    return (uint32_t)p[0] |
           ((uint32_t)p[1] << 8) |
           ((uint32_t)p[2] << 16) |
           ((uint32_t)p[3] << 24);
}

static uint16_t read_le16(const uint8_t *p)
{
    return (uint16_t)((uint16_t)p[0] | ((uint16_t)p[1] << 8));
}

void obfy_vm_unload(void)
{
    if (g_vm.code != NULL)
    {
        obfy_secure_zero(g_vm.code, (size_t)g_vm.code_len);
        free(g_vm.code);
    }
    free(g_vm.starts);
    free(g_vm.local_counts);
    free(g_vm.max_stacks);
    free(g_vm.return_kinds);
    free(g_vm.arg_counts);
    free(g_vm.method_sig_info);
    free(g_vm.eh_starts);
    free(g_vm.eh_clauses);
    obfy_secure_zero(&g_vm, sizeof(g_vm));
}

int obfy_vm_is_loaded(void)
{
    return g_vm.loaded;
}

int obfy_vm_parse_and_load(
    uint8_t *plain,
    uint32_t plain_len,
    uint32_t host_flags,
    uint8_t **out_rest,
    uint32_t *out_rest_len)
{
    ObfyNativeVmHeader hdr;
    size_t pos;
    size_t need;
    uint32_t i;
    uint8_t op_map_mask;
    uint8_t xor_key_mask;

    if (plain == NULL || out_rest == NULL || out_rest_len == NULL)
        return 0;

    *out_rest = NULL;
    *out_rest_len = 0u;
    obfy_vm_unload();

    if (plain_len < OBFY_NATIVE_VM_HEADER_SIZE)
        return 0;

    memcpy(&hdr, plain, sizeof(hdr));
    if (!vm_magic_valid(hdr.magic) ||
        hdr.version != OBFY_NATIVE_VM_VERSION ||
        hdr.total_size < OBFY_NATIVE_VM_HEADER_SIZE ||
        hdr.total_size >= plain_len ||
        hdr.method_count == 0u ||
        hdr.method_count > 65536u ||
        hdr.code_len == 0u ||
        hdr.code_len > 64u * 1024u * 1024u ||
        hdr.eh_clause_count > 65536u ||
        hdr.method_table_count > 65536u)
    {
        obfy_secure_zero(&hdr, sizeof(hdr));
        return 0;
    }

    pos = OBFY_NATIVE_VM_HEADER_SIZE;
    need = pos + 256u + 8u + 4u;
    need += (size_t)hdr.method_count * (4u + 1u + 1u + 1u + 4u);
    need += (size_t)hdr.method_table_count * 2u;
    if (hdr.eh_clause_count > 0u)
    {
        need += ((size_t)hdr.method_count + 1u) * 4u;
        need += (size_t)hdr.eh_clause_count * 12u;
    }
    need += (size_t)hdr.code_len;
    if (need != (size_t)hdr.total_size)
    {
        obfy_secure_zero(&hdr, sizeof(hdr));
        return 0;
    }

    g_vm.method_count = hdr.method_count;
    g_vm.code_len = hdr.code_len;
    g_vm.eh_clause_count = hdr.eh_clause_count;
    g_vm.method_table_count = hdr.method_table_count;
    g_vm.id_mask = hdr.id_mask;
    g_vm.host_flags = hdr.host_flags | host_flags;

    memcpy(g_vm.op_map, plain + pos, 256u);
    pos += 256u;
    memcpy(g_vm.xor_key, plain + pos, 8u);
    pos += 8u;
    op_map_mask = plain[pos + 0u];
    xor_key_mask = plain[pos + 1u];
    pos += 4u;

    for (i = 0u; i < 256u; i++)
        g_vm.op_map[i] = (uint8_t)(g_vm.op_map[i] ^ (uint8_t)(op_map_mask ^ (uint8_t)(i * 31u)));
    for (i = 0u; i < 8u; i++)
        g_vm.xor_key[i] = (uint8_t)(g_vm.xor_key[i] ^ (uint8_t)(xor_key_mask ^ (uint8_t)(i * 17u)));

    g_vm.starts = (int32_t *)malloc((size_t)hdr.method_count * sizeof(int32_t));
    g_vm.local_counts = (uint8_t *)malloc((size_t)hdr.method_count);
    g_vm.max_stacks = (uint8_t *)malloc((size_t)hdr.method_count);
    g_vm.return_kinds = (uint8_t *)malloc((size_t)hdr.method_count);
    g_vm.arg_counts = (int32_t *)malloc((size_t)hdr.method_count * sizeof(int32_t));
    g_vm.code = (uint8_t *)malloc((size_t)hdr.code_len);
    if (hdr.method_table_count > 0u)
        g_vm.method_sig_info = (uint16_t *)malloc((size_t)hdr.method_table_count * sizeof(uint16_t));
    if (hdr.eh_clause_count > 0u)
    {
        g_vm.eh_starts = (int32_t *)malloc(((size_t)hdr.method_count + 1u) * sizeof(int32_t));
        g_vm.eh_clauses = (NativeEhClause *)malloc((size_t)hdr.eh_clause_count * sizeof(NativeEhClause));
    }

    if (g_vm.starts == NULL || g_vm.local_counts == NULL || g_vm.max_stacks == NULL ||
        g_vm.return_kinds == NULL || g_vm.arg_counts == NULL || g_vm.code == NULL ||
        (hdr.method_table_count > 0u && g_vm.method_sig_info == NULL) ||
        (hdr.eh_clause_count > 0u && (g_vm.eh_starts == NULL || g_vm.eh_clauses == NULL)))
    {
        obfy_vm_unload();
        obfy_secure_zero(&hdr, sizeof(hdr));
        return 0;
    }

    for (i = 0u; i < hdr.method_count; i++)
    {
        g_vm.starts[i] = (int32_t)read_le32(plain + pos);
        pos += 4u;
        if (g_vm.starts[i] < 0 || (uint32_t)g_vm.starts[i] > hdr.code_len ||
            (i > 0u && g_vm.starts[i] <= g_vm.starts[i - 1u]))
        {
            obfy_vm_unload();
            obfy_secure_zero(&hdr, sizeof(hdr));
            return 0;
        }
    }
    memcpy(g_vm.local_counts, plain + pos, (size_t)hdr.method_count);
    pos += (size_t)hdr.method_count;
    memcpy(g_vm.max_stacks, plain + pos, (size_t)hdr.method_count);
    pos += (size_t)hdr.method_count;
    memcpy(g_vm.return_kinds, plain + pos, (size_t)hdr.method_count);
    pos += (size_t)hdr.method_count;
    for (i = 0u; i < hdr.method_count; i++)
    {
        g_vm.arg_counts[i] = (int32_t)read_le32(plain + pos);
        pos += 4u;
        if (g_vm.arg_counts[i] < 0 || g_vm.arg_counts[i] > 256)
        {
            obfy_vm_unload();
            obfy_secure_zero(&hdr, sizeof(hdr));
            return 0;
        }
    }
    for (i = 0u; i < hdr.method_table_count; i++)
    {
        g_vm.method_sig_info[i] = read_le16(plain + pos);
        pos += 2u;
    }
    if (hdr.eh_clause_count > 0u)
    {
        for (i = 0u; i <= hdr.method_count; i++)
        {
            g_vm.eh_starts[i] = (int32_t)read_le32(plain + pos);
            pos += 4u;
            if (g_vm.eh_starts[i] < 0 || (uint32_t)g_vm.eh_starts[i] > hdr.eh_clause_count ||
                (i > 0u && g_vm.eh_starts[i] < g_vm.eh_starts[i - 1u]))
            {
                obfy_vm_unload();
                obfy_secure_zero(&hdr, sizeof(hdr));
                return 0;
            }
        }
        if (g_vm.eh_starts[0] != 0 || (uint32_t)g_vm.eh_starts[hdr.method_count] != hdr.eh_clause_count)
        {
            obfy_vm_unload();
            obfy_secure_zero(&hdr, sizeof(hdr));
            return 0;
        }
        for (i = 0u; i < hdr.eh_clause_count; i++)
        {
            uint32_t w0 = read_le32(plain + pos + 0u);
            uint32_t w1 = read_le32(plain + pos + 4u);
            uint32_t w2 = read_le32(plain + pos + 8u);
            pos += 12u;
            g_vm.eh_clauses[i].try_start = (uint16_t)(w0 & 0xFFFFu);
            g_vm.eh_clauses[i].try_end = (uint16_t)((w0 >> 16) & 0xFFFFu);
            g_vm.eh_clauses[i].handler_start = (uint16_t)(w1 & 0xFFFFu);
            g_vm.eh_clauses[i].handler_end = (uint16_t)((w1 >> 16) & 0xFFFFu);
            g_vm.eh_clauses[i].kind = (uint8_t)(w2 & 0xFFu);
            g_vm.eh_clauses[i].catch_type_idx = (uint16_t)((w2 >> 16) & 0xFFFFu);
        }
    }

    memcpy(g_vm.code, plain + pos, (size_t)hdr.code_len);
    g_vm.loaded = 1;

    /* Scrub ONV1 section from the decrypted overlay buffer before handing the PE to Managed. */
    obfy_secure_zero(plain, (size_t)hdr.total_size);
    *out_rest = plain + hdr.total_size;
    *out_rest_len = plain_len - hdr.total_size;
    obfy_secure_zero(&hdr, sizeof(hdr));
    return 1;
}

/* --- Rolling bytecode cipher matching VmSeed.cs / Vm.cs bit-for-bit --- */

static uint32_t vm_init_roll(int32_t method_start, int32_t rel_ip)
{
    uint32_t k0 = (uint32_t)g_vm.xor_key[0] |
                  ((uint32_t)g_vm.xor_key[1] << 8) |
                  ((uint32_t)g_vm.xor_key[2] << 16) |
                  ((uint32_t)g_vm.xor_key[3] << 24);
    uint32_t k1 = (uint32_t)g_vm.xor_key[4] |
                  ((uint32_t)g_vm.xor_key[5] << 8) |
                  ((uint32_t)g_vm.xor_key[6] << 16) |
                  ((uint32_t)g_vm.xor_key[7] << 24);
    uint32_t s = k0 ^ ((uint32_t)method_start * 0x85EBCA6Bu) ^ ((uint32_t)rel_ip * 0x9E3779B9u) ^ 0xA5A5F00Du;
    s ^= s >> 16;
    s *= 0x7FEB352Du;
    s ^= k1;
    s ^= s >> 15;
    return s;
}

static uint32_t vm_mix_roll(uint32_t roll, uint8_t wire_op, int32_t rel_ip)
{
    uint32_t s = roll ^ ((uint32_t)wire_op * 0x9E3779B9u) ^ ((uint32_t)rel_ip * 0x85EBCA6Bu) ^ 0x517CC1B7u;
    s = (s << 13) | (s >> 19);
    s *= 0x7FEB352Du;
    s ^= s >> 16;
    return s;
}

static uint8_t vm_key_byte(int32_t ip, int32_t method_start, uint32_t roll)
{
    uint32_t uip = (uint32_t)ip;
    uint32_t h = (uip * 0x9E3779B9u) ^
                 ((uint32_t)method_start * 0x85EBCA6Bu) ^
                 roll ^
                 ((uint32_t)g_vm.xor_key[uip & 7u] |
                  ((uint32_t)g_vm.xor_key[(uip + 3u) & 7u] << 8) |
                  ((uint32_t)g_vm.xor_key[(uip + 5u) & 7u] << 16) |
                  ((uint32_t)g_vm.xor_key[(uip + 7u) & 7u] << 24));
    h ^= h >> 16;
    h *= 0x7FEB352Du;
    h ^= h >> 15;
    return (uint8_t)(g_vm.xor_key[uip & 7u] ^ (h & 0xFFu));
}

static int32_t vm_method_end(int32_t id)
{
    return (uint32_t)(id + 1) < g_vm.method_count ? g_vm.starts[id + 1] : (int32_t)g_vm.code_len;
}

/* --- Per-execution state (100% thread-safe, zero global mutable execution state) --- */

typedef struct NativeUnwindEntry
{
    uint16_t handler_start;
    uint16_t handler_end;
    uint8_t is_exception;
    uint8_t has_resume_target;
    uint16_t resume_target;
    int32_t catch_clause_after;
    int32_t pending_ex_handle;
    uint8_t started;
} NativeUnwindEntry;

typedef struct NativeCatchEntry
{
    uint16_t handler_start;
    uint16_t handler_end;
    int32_t active_ex_handle;
} NativeCatchEntry;

typedef struct NativeVmCell
{
    ObfyVmVal *slots;
    int32_t index;
    uint8_t slot_kind;
    ObfyVmVal owned_storage;
    int uses_owned;
} NativeVmCell;

typedef struct NativeVmFrame
{
    int32_t method_id;
    int32_t ip;
    int32_t instr_rel_ip;
    uint32_t roll;
    ObfyVmVal *args;
    int32_t arg_count;
    ObfyVmVal *locals;
    int32_t local_count;
    ObfyVmVal *stack;
    int32_t stack_cap;
    int32_t sp;
    NativeUnwindEntry *unwind_stack;
    int32_t unwind_count;
    int32_t unwind_cap;
    NativeCatchEntry *catch_stack;
    int32_t catch_count;
    int32_t catch_cap;
    uint8_t is_filter;
    int32_t filter_clause_idx;
    int32_t filter_ex_handle;
    uint8_t filter_has_prev_bound;
    int32_t filter_prev_bound_start;
    int32_t filter_prev_bound_end;
} NativeVmFrame;

typedef struct NativeExecCtx
{
    void *session_ctx;
    obfy_vm_bridge_fn bridge;
    NativeVmFrame *frames;
    int32_t frame_cap;
    int32_t depth;
    NativeVmCell *cells;
    int32_t cell_count;
    int32_t cell_cap;
    int32_t *top_byref_cells;
    int32_t top_arg_count;
} NativeExecCtx;

static ObfyVmVal mk_i4(int32_t v)
{
    ObfyVmVal r;
    memset(&r, 0, sizeof(r));
    r.type = OBFY_VTYPE_I4;
    r.bits = (int64_t)v;
    return r;
}

static ObfyVmVal mk_i8(int64_t v)
{
    ObfyVmVal r;
    memset(&r, 0, sizeof(r));
    r.type = OBFY_VTYPE_I8;
    r.bits = v;
    return r;
}

static ObfyVmVal mk_r4(float v)
{
    ObfyVmVal r;
    int32_t bits = 0;
    memset(&r, 0, sizeof(r));
    memcpy(&bits, &v, sizeof(bits));
    r.type = OBFY_VTYPE_R4;
    r.bits = (int64_t)bits;
    return r;
}

static ObfyVmVal mk_r8(double v)
{
    ObfyVmVal r;
    int64_t bits = 0;
    memset(&r, 0, sizeof(r));
    memcpy(&bits, &v, sizeof(bits));
    r.type = OBFY_VTYPE_R8;
    r.bits = bits;
    return r;
}

static ObfyVmVal mk_o(int32_t handle)
{
    ObfyVmVal r;
    memset(&r, 0, sizeof(r));
    r.type = OBFY_VTYPE_O;
    r.bits = (int64_t)handle;
    return r;
}

static ObfyVmVal mk_byref(int32_t cell_idx)
{
    ObfyVmVal r;
    memset(&r, 0, sizeof(r));
    r.type = OBFY_VTYPE_BYREF;
    r.bits = (int64_t)cell_idx;
    return r;
}

static float to_r4_bits(ObfyVmVal v)
{
    float f = 0.0f;
    int32_t bits = (int32_t)v.bits;
    memcpy(&f, &bits, sizeof(f));
    return f;
}

static double to_r8_bits(ObfyVmVal v)
{
    double d = 0.0;
    memcpy(&d, &v.bits, sizeof(d));
    return d;
}

static int to_float(ObfyVmVal v, float *out)
{
    switch (v.type)
    {
        case OBFY_VTYPE_I4: *out = (float)(int32_t)v.bits; return 1;
        case OBFY_VTYPE_I8: *out = (float)v.bits; return 1;
        case OBFY_VTYPE_R4: *out = to_r4_bits(v); return 1;
        case OBFY_VTYPE_R8: *out = (float)to_r8_bits(v); return 1;
        default: return 0;
    }
}

static int to_double(ObfyVmVal v, double *out)
{
    switch (v.type)
    {
        case OBFY_VTYPE_I4: *out = (double)(int32_t)v.bits; return 1;
        case OBFY_VTYPE_I8: *out = (double)v.bits; return 1;
        case OBFY_VTYPE_R4: *out = (double)to_r4_bits(v); return 1;
        case OBFY_VTYPE_R8: *out = to_r8_bits(v); return 1;
        default: return 0;
    }
}

static int to_i4(ObfyVmVal v, int32_t *out)
{
    switch (v.type)
    {
        case OBFY_VTYPE_I4: *out = (int32_t)v.bits; return 1;
        case OBFY_VTYPE_I8: *out = (int32_t)v.bits; return 1;
        case OBFY_VTYPE_R4: *out = (int32_t)to_r4_bits(v); return 1;
        case OBFY_VTYPE_R8: *out = (int32_t)to_r8_bits(v); return 1;
        default: return 0;
    }
}

static int to_u4(ObfyVmVal v, uint32_t *out)
{
    switch (v.type)
    {
        case OBFY_VTYPE_I4: *out = (uint32_t)(int32_t)v.bits; return 1;
        case OBFY_VTYPE_I8: *out = (uint32_t)v.bits; return 1;
        case OBFY_VTYPE_R4: *out = (uint32_t)to_r4_bits(v); return 1;
        case OBFY_VTYPE_R8: *out = (uint32_t)to_r8_bits(v); return 1;
        default: return 0;
    }
}

static int to_i8(ObfyVmVal v, int is_unsigned, int64_t *out)
{
    switch (v.type)
    {
        case OBFY_VTYPE_I4:
            *out = is_unsigned ? (int64_t)(uint64_t)(uint32_t)(int32_t)v.bits : (int64_t)(int32_t)v.bits;
            return 1;
        case OBFY_VTYPE_I8:
            *out = v.bits;
            return 1;
        case OBFY_VTYPE_R4:
            *out = is_unsigned ? (int64_t)(uint64_t)to_r4_bits(v) : (int64_t)to_r4_bits(v);
            return 1;
        case OBFY_VTYPE_R8:
            *out = is_unsigned ? (int64_t)(uint64_t)to_r8_bits(v) : (int64_t)to_r8_bits(v);
            return 1;
        default:
            return 0;
    }
}

static ObfyVmVal coerce_float_slot(ObfyVmVal v, uint8_t target_type)
{
    if (target_type == OBFY_VTYPE_R8 && v.type == OBFY_VTYPE_R4)
        return mk_r8((double)to_r4_bits(v));
    if (target_type == OBFY_VTYPE_R4 && v.type == OBFY_VTYPE_R8)
        return mk_r4((float)to_r8_bits(v));
    return v;
}

static void widen_float_pair(ObfyVmVal *l, ObfyVmVal *r)
{
    if (l->type == OBFY_VTYPE_R4 && r->type == OBFY_VTYPE_R8)
        *l = mk_r8((double)to_r4_bits(*l));
    else if (l->type == OBFY_VTYPE_R8 && r->type == OBFY_VTYPE_R4)
        *r = mk_r8((double)to_r4_bits(*r));
}

static int32_t alloc_cell(NativeExecCtx *ex, ObfyVmVal *slots, int32_t index, uint8_t kind, int owned, ObfyVmVal init_val)
{
    if (ex->cell_count >= ex->cell_cap)
    {
        int32_t next_cap = ex->cell_cap == 0 ? 16 : ex->cell_cap * 2;
        NativeVmCell *grown = (NativeVmCell *)realloc(ex->cells, (size_t)next_cap * sizeof(NativeVmCell));
        if (grown == NULL)
            return -1;
        ex->cells = grown;
        ex->cell_cap = next_cap;
    }
    {
        int32_t idx = ex->cell_count++;
        NativeVmCell *c = &ex->cells[idx];
        c->slots = slots;
        c->index = index;
        c->slot_kind = kind;
        c->owned_storage = init_val;
        c->uses_owned = owned;
        return idx;
    }
}

static ObfyVmVal *cell_val_ptr(NativeExecCtx *ex, int32_t cell_idx)
{
    NativeVmCell *c;
    if (cell_idx < 0 || cell_idx >= ex->cell_count)
        return NULL;
    c = &ex->cells[cell_idx];
    return c->uses_owned ? &c->owned_storage : &c->slots[c->index];
}

static void free_frame(NativeVmFrame *f)
{
    if (!f->is_filter)
    {
        free(f->args);
        free(f->locals);
    }
    free(f->stack);
    free(f->unwind_stack);
    free(f->catch_stack);
    memset(f, 0, sizeof(*f));
}

static int init_frame(NativeVmFrame *f, int32_t method_id, ObfyVmVal *args, int32_t arg_count)
{
    int32_t local_count;
    int32_t max_stack;
    memset(f, 0, sizeof(*f));
    local_count = (int32_t)g_vm.local_counts[method_id];
    if (local_count == 255)
        local_count = 256;
    max_stack = (int32_t)g_vm.max_stacks[method_id];
    if (max_stack < 1)
        max_stack = 1;

    f->method_id = method_id;
    f->ip = g_vm.starts[method_id];
    f->roll = vm_init_roll(g_vm.starts[method_id], 0);
    f->args = args;
    f->arg_count = arg_count;
    f->local_count = local_count;
    f->stack_cap = max_stack;
    f->sp = 0;

    if (local_count > 0)
    {
        f->locals = (ObfyVmVal *)calloc((size_t)local_count, sizeof(ObfyVmVal));
        if (f->locals == NULL)
            return 0;
    }
    f->stack = (ObfyVmVal *)calloc((size_t)max_stack, sizeof(ObfyVmVal));
    if (f->stack == NULL)
    {
        free(f->locals);
        f->locals = NULL;
        return 0;
    }
    return 1;
}

static int push_val(NativeVmFrame *f, ObfyVmVal v)
{
    if (f->sp >= f->stack_cap)
        return 0;
    f->stack[f->sp++] = v;
    return 1;
}

static int pop_val(NativeVmFrame *f, ObfyVmVal *out)
{
    if (f->sp <= 0)
        return 0;
    *out = f->stack[--f->sp];
    return 1;
}

static int fetch_op(NativeVmFrame *f, uint8_t *out_op)
{
    int32_t ip = f->ip;
    int32_t start = g_vm.starts[f->method_id];
    int32_t end = vm_method_end(f->method_id);
    uint8_t idx;
    uint8_t mapped;
    if (ip < start || ip >= end)
        return 0;
    idx = (uint8_t)(g_vm.code[ip] ^ vm_key_byte(ip, start, f->roll));
    f->roll = vm_mix_roll(f->roll, idx, ip - start);
    f->ip = ip + 1;
    mapped = g_vm.op_map[idx];
    if (mapped == 0xFFu)
        return 0;
    *out_op = mapped;
    return 1;
}

static int read_u8(NativeVmFrame *f, uint8_t *out)
{
    int32_t ip = f->ip;
    int32_t start = g_vm.starts[f->method_id];
    if (ip < start || ip >= vm_method_end(f->method_id))
        return 0;
    *out = (uint8_t)(g_vm.code[ip] ^ vm_key_byte(ip, start, f->roll));
    f->ip = ip + 1;
    return 1;
}

static int read_u16(NativeVmFrame *f, uint16_t *out)
{
    uint8_t b0, b1;
    if (!read_u8(f, &b0) || !read_u8(f, &b1))
        return 0;
    *out = (uint16_t)((uint16_t)b0 | ((uint16_t)b1 << 8));
    return 1;
}

static int read_i32(NativeVmFrame *f, int32_t *out)
{
    uint8_t b0, b1, b2, b3;
    if (!read_u8(f, &b0) || !read_u8(f, &b1) || !read_u8(f, &b2) || !read_u8(f, &b3))
        return 0;
    *out = (int32_t)((uint32_t)b0 | ((uint32_t)b1 << 8) | ((uint32_t)b2 << 16) | ((uint32_t)b3 << 24));
    return 1;
}

static int read_i64(NativeVmFrame *f, int64_t *out)
{
    int32_t lo, hi;
    if (!read_i32(f, &lo) || !read_i32(f, &hi))
        return 0;
    *out = (int64_t)((uint64_t)(uint32_t)lo | ((uint64_t)(uint32_t)hi << 32));
    return 1;
}

static int branch_to(NativeVmFrame *f, uint16_t offset)
{
    int32_t start = g_vm.starts[f->method_id];
    int32_t end = vm_method_end(f->method_id);
    int32_t target = start + (int32_t)offset;
    if (target < start || target >= end)
        return 0;
    f->ip = target;
    f->roll = vm_init_roll(start, (int32_t)offset);
    return 1;
}

static int is_true_val(ObfyVmVal v, int *out)
{
    switch (v.type)
    {
        case OBFY_VTYPE_I4: *out = ((int32_t)v.bits != 0); return 1;
        case OBFY_VTYPE_I8: *out = (v.bits != 0); return 1;
        case OBFY_VTYPE_R4: *out = (to_r4_bits(v) != 0.0f); return 1;
        case OBFY_VTYPE_R8: *out = (to_r8_bits(v) != 0.0); return 1;
        case OBFY_VTYPE_O:  *out = (v.bits != 0); return 1;
        case OBFY_VTYPE_BYREF: *out = (v.bits >= 0); return 1;
        default: return 0;
    }
}

static int cmp_equal(NativeExecCtx *ex, ObfyVmVal l, ObfyVmVal r, int *out)
{
    widen_float_pair(&l, &r);
    if (l.type != r.type)
        return 0;
    switch (l.type)
    {
        case OBFY_VTYPE_I4: *out = ((int32_t)l.bits == (int32_t)r.bits); return 1;
        case OBFY_VTYPE_I8: *out = (l.bits == r.bits); return 1;
        case OBFY_VTYPE_R4: *out = (to_r4_bits(l) == to_r4_bits(r)); return 1;
        case OBFY_VTYPE_R8: *out = (to_r8_bits(l) == to_r8_bits(r)); return 1;
        case OBFY_VTYPE_O:
        {
            if (l.bits == r.bits) { *out = 1; return 1; }
            if (l.bits == 0 || r.bits == 0) { *out = 0; return 1; }
            /* Reference equality for two distinct non-null arena handles via bridge. */
            {
                ObfyVmBridgeReq req;
                ObfyVmVal pair[2];
                memset(&req, 0, sizeof(req));
                pair[0] = l;
                pair[1] = r;
                req.op = OP_CEQ;
                req.arg_count = 2;
                req.io_vals = pair;
                ex->bridge(ex->session_ctx, &req);
                if (req.out_status != OBFY_BRIDGE_OK)
                    return 0;
                *out = (req.ret_val.bits != 0);
                return 1;
            }
        }
        case OBFY_VTYPE_BYREF:
        {
            ObfyVmVal *lp = cell_val_ptr(ex, (int32_t)l.bits);
            ObfyVmVal *rp = cell_val_ptr(ex, (int32_t)r.bits);
            *out = (lp != NULL && lp == rp);
            return 1;
        }
        default: return 0;
    }
}

static int cmp_less(ObfyVmVal l, ObfyVmVal r, int is_unsigned, int *out)
{
    widen_float_pair(&l, &r);
    if (l.type != r.type)
        return 0;
    if (is_unsigned)
    {
        switch (l.type)
        {
            case OBFY_VTYPE_I4: *out = ((uint32_t)(int32_t)l.bits < (uint32_t)(int32_t)r.bits); return 1;
            case OBFY_VTYPE_I8: *out = ((uint64_t)l.bits < (uint64_t)r.bits); return 1;
            case OBFY_VTYPE_R4: { float lf = to_r4_bits(l), rf = to_r4_bits(r); *out = (lf < rf || isnan(lf) || isnan(rf)); return 1; }
            case OBFY_VTYPE_R8: { double lf = to_r8_bits(l), rf = to_r8_bits(r); *out = (lf < rf || isnan(lf) || isnan(rf)); return 1; }
            case OBFY_VTYPE_O: *out = (l.bits == 0 && r.bits != 0); return 1;
            default: return 0;
        }
    }
    switch (l.type)
    {
        case OBFY_VTYPE_I4: *out = ((int32_t)l.bits < (int32_t)r.bits); return 1;
        case OBFY_VTYPE_I8: *out = (l.bits < r.bits); return 1;
        case OBFY_VTYPE_R4: *out = (to_r4_bits(l) < to_r4_bits(r)); return 1;
        case OBFY_VTYPE_R8: *out = (to_r8_bits(l) < to_r8_bits(r)); return 1;
        default: return 0;
    }
}

static int cmp_greater(ObfyVmVal l, ObfyVmVal r, int is_unsigned, int *out)
{
    widen_float_pair(&l, &r);
    if (l.type != r.type)
        return 0;
    if (is_unsigned)
    {
        switch (l.type)
        {
            case OBFY_VTYPE_I4: *out = ((uint32_t)(int32_t)l.bits > (uint32_t)(int32_t)r.bits); return 1;
            case OBFY_VTYPE_I8: *out = ((uint64_t)l.bits > (uint64_t)r.bits); return 1;
            case OBFY_VTYPE_R4: { float lf = to_r4_bits(l), rf = to_r4_bits(r); *out = (lf > rf || isnan(lf) || isnan(rf)); return 1; }
            case OBFY_VTYPE_R8: { double lf = to_r8_bits(l), rf = to_r8_bits(r); *out = (lf > rf || isnan(lf) || isnan(rf)); return 1; }
            case OBFY_VTYPE_O: *out = (l.bits != 0 && r.bits == 0); return 1;
            default: return 0;
        }
    }
    switch (l.type)
    {
        case OBFY_VTYPE_I4: *out = ((int32_t)l.bits > (int32_t)r.bits); return 1;
        case OBFY_VTYPE_I8: *out = (l.bits > r.bits); return 1;
        case OBFY_VTYPE_R4: *out = (to_r4_bits(l) > to_r4_bits(r)); return 1;
        case OBFY_VTYPE_R8: *out = (to_r8_bits(l) > to_r8_bits(r)); return 1;
        default: return 0;
    }
}

static int cmp_less_or_eq(ObfyVmVal l, ObfyVmVal r, int is_unsigned, int *out)
{
    int gt = 0;
    widen_float_pair(&l, &r);
    if (l.type != r.type)
        return 0;
    if (l.type == OBFY_VTYPE_R4)
    {
        float lf = to_r4_bits(l), rf = to_r4_bits(r);
        *out = is_unsigned ? !(lf > rf) : (lf <= rf);
        return 1;
    }
    if (l.type == OBFY_VTYPE_R8)
    {
        double lf = to_r8_bits(l), rf = to_r8_bits(r);
        *out = is_unsigned ? !(lf > rf) : (lf <= rf);
        return 1;
    }
    if (!cmp_greater(l, r, is_unsigned, &gt))
        return 0;
    *out = !gt;
    return 1;
}

static int cmp_greater_or_eq(ObfyVmVal l, ObfyVmVal r, int is_unsigned, int *out)
{
    int lt = 0;
    widen_float_pair(&l, &r);
    if (l.type != r.type)
        return 0;
    if (l.type == OBFY_VTYPE_R4)
    {
        float lf = to_r4_bits(l), rf = to_r4_bits(r);
        *out = is_unsigned ? !(lf < rf) : (lf >= rf);
        return 1;
    }
    if (l.type == OBFY_VTYPE_R8)
    {
        double lf = to_r8_bits(l), rf = to_r8_bits(r);
        *out = is_unsigned ? !(lf < rf) : (lf >= rf);
        return 1;
    }
    if (!cmp_less(l, r, is_unsigned, &lt))
        return 0;
    *out = !lt;
    return 1;
}

/* --- EH stack helpers matching Vm.cs 2-pass catch/finally/fault/filter semantics --- */

static int push_unwind(NativeVmFrame *f, NativeUnwindEntry e)
{
    if (f->unwind_count >= f->unwind_cap)
    {
        int32_t next = f->unwind_cap == 0 ? 4 : f->unwind_cap * 2;
        NativeUnwindEntry *g = (NativeUnwindEntry *)realloc(f->unwind_stack, (size_t)next * sizeof(NativeUnwindEntry));
        if (g == NULL)
            return 0;
        f->unwind_stack = g;
        f->unwind_cap = next;
    }
    f->unwind_stack[f->unwind_count++] = e;
    return 1;
}

static int push_catch(NativeVmFrame *f, NativeCatchEntry e)
{
    if (f->catch_count >= f->catch_cap)
    {
        int32_t next = f->catch_cap == 0 ? 4 : f->catch_cap * 2;
        NativeCatchEntry *g = (NativeCatchEntry *)realloc(f->catch_stack, (size_t)next * sizeof(NativeCatchEntry));
        if (g == NULL)
            return 0;
        f->catch_stack = g;
        f->catch_cap = next;
    }
    f->catch_stack[f->catch_count++] = e;
    return 1;
}

static void prune_catch_stack(NativeVmFrame *f, uint16_t ip)
{
    while (f->catch_count > 0)
    {
        NativeCatchEntry top = f->catch_stack[f->catch_count - 1];
        if (top.handler_start <= ip && ip < top.handler_end)
            break;
        f->catch_count--;
    }
}

static NativeUnwindEntry pop_unwind_batch(NativeVmFrame *f)
{
    NativeUnwindEntry popped = f->unwind_stack[--f->unwind_count];
    while (f->unwind_count > 0 && !f->unwind_stack[f->unwind_count - 1].started)
        f->unwind_count--;
    return popped;
}

static void writeback_top_args(NativeExecCtx *ex)
{
    ObfyVmBridgeReq req;
    ObfyVmVal vals_stack[16];
    ObfyVmVal *vals = vals_stack;
    int32_t i;
    int has_any = 0;

    if (ex->top_arg_count <= 0 || ex->top_byref_cells == NULL)
        return;

    for (i = 0; i < ex->top_arg_count; i++)
    {
        if (ex->top_byref_cells[i] >= 0)
        {
            has_any = 1;
            break;
        }
    }
    if (!has_any)
        return;

    if (ex->top_arg_count > 16)
    {
        vals = (ObfyVmVal *)calloc((size_t)ex->top_arg_count, sizeof(ObfyVmVal));
        if (vals == NULL)
            return;
    }
    else
    {
        memset(vals_stack, 0, sizeof(vals_stack));
    }

    for (i = 0; i < ex->top_arg_count; i++)
    {
        if (ex->top_byref_cells[i] >= 0)
        {
            ObfyVmVal *p = cell_val_ptr(ex, ex->top_byref_cells[i]);
            if (p != NULL)
            {
                vals[i] = *p;
                vals[i].kind = (uint8_t)(ex->cells[ex->top_byref_cells[i]].slot_kind | 0x80u);
            }
        }
    }

    memset(&req, 0, sizeof(req));
    req.op = OBFY_BRIDGE_CMD_WRITEBACK_ARGS;
    req.idx0 = (uint32_t)ex->frames[0].method_id;
    req.arg_count = ex->top_arg_count;
    req.io_vals = vals;
    ex->bridge(ex->session_ctx, &req);

    if (vals != vals_stack)
        free(vals);
}

static int match_catch_type(NativeExecCtx *ex, uint16_t catch_type_idx, int32_t ex_handle)
{
    ObfyVmBridgeReq req;
    ObfyVmVal v;
    if (catch_type_idx == 0xFFFFu)
        return 1;
    memset(&req, 0, sizeof(req));
    v = mk_o(ex_handle);
    req.op = OBFY_BRIDGE_CMD_MATCH_CATCH;
    req.idx0 = (uint32_t)catch_type_idx;
    req.arg_count = 1;
    req.io_vals = &v;
    ex->bridge(ex->session_ctx, &req);
    return (req.out_status == OBFY_BRIDGE_OK && req.ret_val.bits != 0) ? 1 : 0;
}

static int ensure_frame_capacity(NativeExecCtx *ex, int32_t next)
{
    if (next >= OBFY_VM_MAX_CALL_DEPTH)
        return 0;
    if (next >= ex->frame_cap)
    {
        int32_t next_cap = ex->frame_cap * 2;
        NativeVmFrame *grown = (NativeVmFrame *)realloc(ex->frames, (size_t)next_cap * sizeof(NativeVmFrame));
        if (grown == NULL)
            return 0;
        ex->frames = grown;
        ex->frame_cap = next_cap;
    }
    return 1;
}

static int enter_matched_filter_clause(
    NativeExecCtx *ex,
    int32_t matched_clause_idx,
    int32_t ex_handle,
    uint8_t has_prev_bound,
    int32_t prev_bound_start,
    int32_t prev_bound_end)
{
    NativeVmFrame *f = &ex->frames[ex->depth];
    int32_t ip = f->instr_rel_ip;
    int32_t eh_begin = g_vm.eh_starts[f->method_id];
    int has_bound = (f->unwind_count > 0 && f->unwind_stack[f->unwind_count - 1].started);
    int32_t bound_start = has_bound ? (int32_t)f->unwind_stack[f->unwind_count - 1].handler_start : 0;
    int32_t bound_end = has_bound ? (int32_t)f->unwind_stack[f->unwind_count - 1].handler_end : INT32_MAX;
    NativeEhClause batch_stack[16];
    NativeEhClause *batch = batch_stack;
    int32_t batch_cap = 16;
    int32_t batch_count = 0;
    int32_t i;
    int ok = 1;

    for (i = eh_begin; i < matched_clause_idx; i++)
    {
        NativeEhClause c = g_vm.eh_clauses[i];
        if ((int32_t)c.try_start < bound_start || (int32_t)c.try_end > bound_end)
            continue;
        if (has_prev_bound && (int32_t)c.try_start >= prev_bound_start && (int32_t)c.try_end <= prev_bound_end)
            continue;
        if (ip < (int32_t)c.try_start || ip >= (int32_t)c.try_end)
            continue;
        if (c.kind == EH_KIND_FINALLY || c.kind == EH_KIND_FAULT)
        {
            if (batch_count >= batch_cap)
            {
                int32_t ncap = batch_cap * 2;
                NativeEhClause *g = (NativeEhClause *)malloc((size_t)ncap * sizeof(NativeEhClause));
                if (g == NULL) { ok = 0; break; }
                memcpy(g, batch, (size_t)batch_count * sizeof(NativeEhClause));
                if (batch != batch_stack) free(batch);
                batch = g;
                batch_cap = ncap;
            }
            batch[batch_count++] = c;
        }
    }

    if (!ok)
    {
        if (batch != batch_stack) free(batch);
        return 0;
    }

    if (batch_count > 0)
    {
        prune_catch_stack(f, batch[0].handler_start);
        for (i = batch_count - 1; i >= 0; i--)
        {
            NativeUnwindEntry ue;
            memset(&ue, 0, sizeof(ue));
            ue.handler_start = batch[i].handler_start;
            ue.handler_end = batch[i].handler_end;
            ue.is_exception = (i == batch_count - 1) ? 1u : 0u;
            ue.has_resume_target = 0u;
            ue.catch_clause_after = (i == batch_count - 1) ? matched_clause_idx : -1;
            ue.pending_ex_handle = (i == batch_count - 1) ? ex_handle : 0;
            ue.started = (i == 0) ? 1u : 0u;
            if (!push_unwind(f, ue)) { ok = 0; break; }
        }
        if (ok)
            ok = branch_to(f, batch[0].handler_start);
        if (batch != batch_stack) free(batch);
        return ok;
    }

    {
        NativeEhClause cc = g_vm.eh_clauses[matched_clause_idx];
        NativeCatchEntry ce;
        ce.handler_start = cc.handler_start;
        ce.handler_end = cc.handler_end;
        ce.active_ex_handle = ex_handle;
        prune_catch_stack(f, cc.handler_start);
        if (!push_catch(f, ce) || !push_val(f, mk_o(ex_handle)) || !branch_to(f, cc.handler_start))
            return 0;
        return 1;
    }
}

static int try_handle_exception(
    NativeExecCtx *ex,
    int32_t ex_handle,
    int abort_top_unwind,
    int32_t resume_clause_idx,
    uint8_t resume_has_prev_bound,
    int32_t resume_prev_bound_start,
    int32_t resume_prev_bound_end,
    int32_t *out_unhandled_ex)
{
    while (ex->depth >= 0)
    {
        NativeVmFrame *f = &ex->frames[ex->depth];
        int32_t ip;
        int32_t eh_begin = 0;
        int32_t eh_end = 0;

        if (f->is_filter)
        {
            int32_t orig_ex = f->filter_ex_handle;
            int32_t next_clause = f->filter_clause_idx + 1;
            uint8_t saved_has_prev = f->filter_has_prev_bound;
            int32_t saved_prev_start = f->filter_prev_bound_start;
            int32_t saved_prev_end = f->filter_prev_bound_end;
            free_frame(f);
            ex->depth--;
            if (ex->depth < 0)
            {
                *out_unhandled_ex = orig_ex;
                return 0;
            }
            ex_handle = orig_ex;
            abort_top_unwind = 0;
            resume_clause_idx = next_clause;
            resume_has_prev_bound = saved_has_prev;
            resume_prev_bound_start = saved_prev_start;
            resume_prev_bound_end = saved_prev_end;
            continue;
        }

        f->sp = 0;
        ip = f->instr_rel_ip;
        if (g_vm.eh_clause_count > 0u && g_vm.eh_starts != NULL)
        {
            eh_begin = g_vm.eh_starts[f->method_id];
            eh_end = g_vm.eh_starts[f->method_id + 1];
        }

        if (eh_begin < eh_end)
        {
            NativeEhClause batch_stack[16];
            NativeEhClause *batch = batch_stack;
            int32_t batch_cap = 16;
            int32_t batch_count = 0;
            int32_t matched_catch_idx = -1;
            uint8_t has_prev_bound = resume_has_prev_bound;
            int32_t prev_bound_start = resume_prev_bound_start;
            int32_t prev_bound_end = resume_prev_bound_end;
            resume_has_prev_bound = 0u;

            if (abort_top_unwind)
            {
                abort_top_unwind = 0;
                if (f->unwind_count > 0 && f->unwind_stack[f->unwind_count - 1].started)
                {
                    NativeUnwindEntry aborted = pop_unwind_batch(f);
                    has_prev_bound = 1u;
                    prev_bound_start = (int32_t)aborted.handler_start;
                    prev_bound_end = (int32_t)aborted.handler_end;
                }
            }

            for (;;)
            {
                int has_bound = (f->unwind_count > 0 && f->unwind_stack[f->unwind_count - 1].started);
                int32_t bound_start = has_bound ? (int32_t)f->unwind_stack[f->unwind_count - 1].handler_start : 0;
                int32_t bound_end = has_bound ? (int32_t)f->unwind_stack[f->unwind_count - 1].handler_end : INT32_MAX;
                int32_t i;

                for (i = eh_begin; i < eh_end; i++)
                {
                    NativeEhClause c = g_vm.eh_clauses[i];
                    if ((int32_t)c.try_start < bound_start || (int32_t)c.try_end > bound_end)
                        continue;
                    if (has_prev_bound && (int32_t)c.try_start >= prev_bound_start && (int32_t)c.try_end <= prev_bound_end)
                        continue;
                    if (ip < (int32_t)c.try_start || ip >= (int32_t)c.try_end)
                        continue;

                    if (c.kind == EH_KIND_CATCH)
                    {
                        if (resume_clause_idx >= 0 && i < resume_clause_idx)
                            continue;
                        if (match_catch_type(ex, c.catch_type_idx, ex_handle))
                        {
                            matched_catch_idx = i;
                            break;
                        }
                    }
                    else if (c.kind == EH_KIND_FILTER)
                    {
                        int32_t method_id;
                        ObfyVmVal *f_args;
                        int32_t f_argc;
                        ObfyVmVal *f_locals;
                        int32_t f_locc;
                        int32_t next;
                        int32_t max_stack;
                        uint16_t filter_start;
                        int32_t start;
                        NativeVmFrame *nf;

                        if (resume_clause_idx >= 0 && i < resume_clause_idx)
                            continue;

                        method_id = f->method_id;
                        f_args = f->args;
                        f_argc = f->arg_count;
                        f_locals = f->locals;
                        f_locc = f->local_count;
                        next = ex->depth + 1;
                        if (!ensure_frame_capacity(ex, next))
                        {
                            if (batch != batch_stack) free(batch);
                            *out_unhandled_ex = ex_handle;
                            return 0;
                        }
                        max_stack = (int32_t)g_vm.max_stacks[method_id];
                        if (max_stack < 1) max_stack = 1;
                        filter_start = c.catch_type_idx;
                        start = g_vm.starts[method_id];
                        nf = &ex->frames[next];
                        memset(nf, 0, sizeof(*nf));
                        nf->stack = (ObfyVmVal *)calloc((size_t)max_stack, sizeof(ObfyVmVal));
                        if (nf->stack == NULL)
                        {
                            if (batch != batch_stack) free(batch);
                            *out_unhandled_ex = ex_handle;
                            return 0;
                        }
                        nf->method_id = method_id;
                        nf->ip = start + (int32_t)filter_start;
                        nf->roll = vm_init_roll(start, (int32_t)filter_start);
                        nf->args = f_args;
                        nf->arg_count = f_argc;
                        nf->locals = f_locals;
                        nf->local_count = f_locc;
                        nf->stack_cap = max_stack;
                        nf->stack[0] = mk_o(ex_handle);
                        nf->sp = 1;
                        nf->is_filter = 1u;
                        nf->filter_clause_idx = i;
                        nf->filter_ex_handle = ex_handle;
                        nf->filter_has_prev_bound = has_prev_bound;
                        nf->filter_prev_bound_start = prev_bound_start;
                        nf->filter_prev_bound_end = prev_bound_end;
                        ex->depth = next;
                        if (batch != batch_stack) free(batch);
                        return 1;
                    }
                    else if (c.kind == EH_KIND_FINALLY || c.kind == EH_KIND_FAULT)
                    {
                        if (batch_count >= batch_cap)
                        {
                            int32_t ncap = batch_cap * 2;
                            NativeEhClause *g = (NativeEhClause *)malloc((size_t)ncap * sizeof(NativeEhClause));
                            if (g == NULL)
                            {
                                if (batch != batch_stack) free(batch);
                                *out_unhandled_ex = ex_handle;
                                return 0;
                            }
                            memcpy(g, batch, (size_t)batch_count * sizeof(NativeEhClause));
                            if (batch != batch_stack) free(batch);
                            batch = g;
                            batch_cap = ncap;
                        }
                        batch[batch_count++] = c;
                    }
                }

                if (matched_catch_idx >= 0 || batch_count > 0 || !has_bound)
                    break;

                {
                    NativeUnwindEntry aborted = pop_unwind_batch(f);
                    prev_bound_start = (int32_t)aborted.handler_start;
                    prev_bound_end = (int32_t)aborted.handler_end;
                    has_prev_bound = 1u;
                    resume_clause_idx = -1;
                }
            }

            if (batch_count > 0)
            {
                int32_t i;
                prune_catch_stack(f, batch[0].handler_start);
                for (i = batch_count - 1; i >= 0; i--)
                {
                    NativeUnwindEntry ue;
                    memset(&ue, 0, sizeof(ue));
                    ue.handler_start = batch[i].handler_start;
                    ue.handler_end = batch[i].handler_end;
                    ue.is_exception = (i == batch_count - 1) ? 1u : 0u;
                    ue.has_resume_target = 0u;
                    ue.catch_clause_after = (i == batch_count - 1) ? matched_catch_idx : -1;
                    ue.pending_ex_handle = (i == batch_count - 1) ? ex_handle : 0;
                    ue.started = (i == 0) ? 1u : 0u;
                    if (!push_unwind(f, ue))
                    {
                        if (batch != batch_stack) free(batch);
                        *out_unhandled_ex = ex_handle;
                        return 0;
                    }
                }
                {
                    int br_ok = branch_to(f, batch[0].handler_start);
                    if (batch != batch_stack) free(batch);
                    if (!br_ok) { *out_unhandled_ex = ex_handle; return 0; }
                    return 1;
                }
            }

            if (batch != batch_stack) free(batch);

            if (matched_catch_idx >= 0)
            {
                NativeEhClause cc = g_vm.eh_clauses[matched_catch_idx];
                NativeCatchEntry ce;
                ce.handler_start = cc.handler_start;
                ce.handler_end = cc.handler_end;
                ce.active_ex_handle = ex_handle;
                prune_catch_stack(f, cc.handler_start);
                if (!push_catch(f, ce) || !push_val(f, mk_o(ex_handle)) || !branch_to(f, cc.handler_start))
                {
                    *out_unhandled_ex = ex_handle;
                    return 0;
                }
                return 1;
            }
        }
        else
        {
            abort_top_unwind = 0;
            f->unwind_count = 0;
        }

        if (ex->depth == 0)
            writeback_top_args(ex);
        free_frame(f);
        ex->depth--;
        resume_clause_idx = -1;
        resume_has_prev_bound = 0u;
    }

    *out_unhandled_ex = ex_handle;
    return 0;
}

/* Helper to bridge member/type/array/throw ops cleanly with ByRef cell writeback. */
static int invoke_bridged_op(
    NativeExecCtx *ex,
    NativeVmFrame *f,
    uint32_t op,
    uint32_t idx0,
    uint32_t idx1,
    uint32_t flags,
    int32_t pop_count,
    int32_t *out_ex_handle)
{
    ObfyVmVal stack_vals[16];
    int32_t stack_cells[16];
    ObfyVmVal *vals = stack_vals;
    int32_t *cells = stack_cells;
    ObfyVmBridgeReq req;
    int32_t i;
    int status;

    if (pop_count > 16)
    {
        vals = (ObfyVmVal *)calloc((size_t)pop_count, sizeof(ObfyVmVal));
        cells = (int32_t *)malloc((size_t)pop_count * sizeof(int32_t));
        if (vals == NULL || cells == NULL)
        {
            free(vals);
            free(cells);
            return OBFY_BRIDGE_FAULT;
        }
    }

    for (i = pop_count - 1; i >= 0; i--)
    {
        ObfyVmVal v;
        if (!pop_val(f, &v))
        {
            if (vals != stack_vals) { free(vals); free(cells); }
            return OBFY_BRIDGE_FAULT;
        }
        if (v.type == OBFY_VTYPE_BYREF)
        {
            int32_t cidx = (int32_t)v.bits;
            ObfyVmVal *cp = cell_val_ptr(ex, cidx);
            if (cp == NULL)
            {
                if (vals != stack_vals) { free(vals); free(cells); }
                return OBFY_BRIDGE_FAULT;
            }
            cells[i] = cidx;
            vals[i] = *cp;
            vals[i].kind = (uint8_t)(ex->cells[cidx].slot_kind | 0x80u);
        }
        else
        {
            cells[i] = -1;
            vals[i] = v;
        }
    }

    memset(&req, 0, sizeof(req));
    req.op = op;
    req.idx0 = idx0;
    req.idx1 = idx1;
    req.flags = flags;
    req.arg_count = pop_count;
    req.io_vals = pop_count > 0 ? vals : NULL;
    ex->bridge(ex->session_ctx, &req);

    /* Always write back ByRef cells even when an exception was thrown! */
    for (i = 0; i < pop_count; i++)
    {
        if (cells[i] >= 0)
        {
            ObfyVmVal *cp = cell_val_ptr(ex, cells[i]);
            if (cp != NULL)
            {
                ObfyVmVal updated = vals[i];
                updated.kind = 0u;
                *cp = coerce_float_slot(updated, cp->type);
            }
        }
    }

    status = req.out_status;
    if (status == OBFY_BRIDGE_OK)
    {
        if (req.out_has_ret && !push_val(f, req.ret_val))
            status = OBFY_BRIDGE_FAULT;
    }
    else if (status == OBFY_BRIDGE_EXCEPTION)
    {
        *out_ex_handle = req.out_ex_handle;
    }

    if (vals != stack_vals)
    {
        free(vals);
        free(cells);
    }
    return status;
}

int32_t OBFY_VM_CALL obfy_vm_execute(
    int32_t masked_method_id,
    void *session_ctx,
    obfy_vm_bridge_fn bridge,
    int32_t *out_ex_handle)
{
    int32_t id;
    NativeExecCtx ex;
    ObfyVmVal *top_args = NULL;
    int32_t top_argc;
    int32_t rc = OBFY_BRIDGE_FAULT;
    uint32_t step_counter = 0u;

    if (out_ex_handle != NULL)
        *out_ex_handle = 0;
    if (!g_vm.loaded || bridge == NULL || out_ex_handle == NULL)
        return OBFY_BRIDGE_FAULT;

    id = (int32_t)((uint32_t)masked_method_id ^ g_vm.id_mask);
    if (id < 0 || (uint32_t)id >= g_vm.method_count)
        return OBFY_BRIDGE_FAULT;

    memset(&ex, 0, sizeof(ex));
    ex.session_ctx = session_ctx;
    ex.bridge = bridge;
    ex.frame_cap = 4;
    ex.frames = (NativeVmFrame *)calloc((size_t)ex.frame_cap, sizeof(NativeVmFrame));
    if (ex.frames == NULL)
        return OBFY_BRIDGE_FAULT;

    top_argc = g_vm.arg_counts[id];
    ex.top_arg_count = top_argc;
    if (top_argc > 0)
    {
        ObfyVmBridgeReq init_req;
        int32_t i;
        top_args = (ObfyVmVal *)calloc((size_t)top_argc, sizeof(ObfyVmVal));
        ex.top_byref_cells = (int32_t *)malloc((size_t)top_argc * sizeof(int32_t));
        if (top_args == NULL || ex.top_byref_cells == NULL)
        {
            free(top_args);
            goto cleanup;
        }
        memset(&init_req, 0, sizeof(init_req));
        init_req.op = OBFY_BRIDGE_CMD_INIT_ARGS;
        init_req.idx0 = (uint32_t)id;
        init_req.arg_count = top_argc;
        init_req.io_vals = top_args;
        bridge(session_ctx, &init_req);
        if (init_req.out_status != OBFY_BRIDGE_OK)
        {
            free(top_args);
            rc = init_req.out_status;
            *out_ex_handle = init_req.out_ex_handle;
            goto cleanup;
        }
        for (i = 0; i < top_argc; i++)
        {
            if ((top_args[i].kind & 0x80u) != 0u)
            {
                uint8_t elem_kind = (uint8_t)(top_args[i].kind & 0x0Fu);
                ObfyVmVal init_v = top_args[i];
                int32_t cidx;
                init_v.kind = 0u;
                cidx = alloc_cell(&ex, NULL, 0, elem_kind, 1, init_v);
                if (cidx < 0)
                {
                    free(top_args);
                    goto cleanup;
                }
                ex.top_byref_cells[i] = cidx;
                top_args[i] = mk_byref(cidx);
            }
            else
            {
                ex.top_byref_cells[i] = -1;
                top_args[i].kind = 0u;
            }
        }
    }

    if (!init_frame(&ex.frames[0], id, top_args, top_argc))
    {
        free(top_args);
        goto cleanup;
    }
    ex.depth = 0;

    while (ex.depth >= 0)
    {
        NativeVmFrame *f = &ex.frames[ex.depth];
        uint8_t op = 0u;
        int32_t thrown_ex = 0;
        int handle_ex = 0;

        step_counter++;
#if defined(_WIN32)
        if ((g_vm.host_flags & OBFY_FLAG_ANTI_DEBUG) != 0u && (step_counter & 4095u) == 1u)
        {
            if (IsDebuggerPresent())
                ExitProcess(1u);
        }
#else
        (void)step_counter;
#endif

        f->instr_rel_ip = f->ip - g_vm.starts[f->method_id];
        if (!fetch_op(f, &op))
            goto cleanup;

        switch (op)
        {
            case OP_LDC_I4:
            {
                int32_t v;
                if (!read_i32(f, &v) || !push_val(f, mk_i4(v))) goto cleanup;
                break;
            }
            case OP_LDC_I8:
            {
                int64_t v;
                if (!read_i64(f, &v) || !push_val(f, mk_i8(v))) goto cleanup;
                break;
            }
            case OP_LDC_R4:
            {
                int32_t bits;
                ObfyVmVal v;
                if (!read_i32(f, &bits)) goto cleanup;
                memset(&v, 0, sizeof(v));
                v.type = OBFY_VTYPE_R4;
                v.bits = (int64_t)bits;
                if (!push_val(f, v)) goto cleanup;
                break;
            }
            case OP_LDC_R8:
            {
                int64_t bits;
                ObfyVmVal v;
                if (!read_i64(f, &bits)) goto cleanup;
                memset(&v, 0, sizeof(v));
                v.type = OBFY_VTYPE_R8;
                v.bits = bits;
                if (!push_val(f, v)) goto cleanup;
                break;
            }
            case OP_LDNULL:
                if (!push_val(f, mk_o(0))) goto cleanup;
                break;
            case OP_LDSTR:
            {
                uint16_t len;
                uint8_t stack_buf[256];
                uint8_t *buf = stack_buf;
                uint16_t k;
                ObfyVmBridgeReq req;
                if (!read_u16(f, &len)) goto cleanup;
                if (len > sizeof(stack_buf))
                {
                    buf = (uint8_t *)malloc((size_t)len);
                    if (buf == NULL) goto cleanup;
                }
                for (k = 0u; k < len; k++)
                {
                    if (!read_u8(f, &buf[k]))
                    {
                        if (buf != stack_buf) free(buf);
                        goto cleanup;
                    }
                }
                memset(&req, 0, sizeof(req));
                req.op = OBFY_BRIDGE_CMD_LDSTR_BYTES;
                req.bytes_ptr = buf;
                req.bytes_len = (uint32_t)len;
                bridge(session_ctx, &req);
                if (buf != stack_buf) free(buf);
                if (req.out_status != OBFY_BRIDGE_OK || !push_val(f, req.ret_val)) goto cleanup;
                break;
            }
            case OP_LDSTR_POOL:
            case OP_LDC_I4_POOL:
            case OP_LDC_I8_POOL:
            case OP_LDC_R4_POOL:
            case OP_LDC_R8_POOL:
            {
                uint16_t pidx;
                int st;
                if (!read_u16(f, &pidx)) goto cleanup;
                st = invoke_bridged_op(&ex, f, (uint32_t)op, (uint32_t)pidx, 0u, 0u, 0, &thrown_ex);
                if (st == OBFY_BRIDGE_EXCEPTION) { handle_ex = 1; break; }
                if (st != OBFY_BRIDGE_OK) goto cleanup;
                break;
            }
            case OP_LDARG:
            {
                uint8_t idx;
                if (!read_u8(f, &idx) || (int32_t)idx >= f->arg_count) goto cleanup;
                if (!push_val(f, f->args[idx])) goto cleanup;
                break;
            }
            case OP_STARG:
            {
                uint8_t idx;
                ObfyVmVal v;
                if (!read_u8(f, &idx) || (int32_t)idx >= f->arg_count || !pop_val(f, &v)) goto cleanup;
                f->args[idx] = coerce_float_slot(v, f->args[idx].type);
                break;
            }
            case OP_LDLOC:
            {
                uint8_t idx;
                if (!read_u8(f, &idx) || (int32_t)idx >= f->local_count) goto cleanup;
                if (!push_val(f, f->locals[idx])) goto cleanup;
                break;
            }
            case OP_STLOC:
            {
                uint8_t idx;
                ObfyVmVal v;
                if (!read_u8(f, &idx) || (int32_t)idx >= f->local_count || !pop_val(f, &v)) goto cleanup;
                f->locals[idx] = coerce_float_slot(v, f->locals[idx].type);
                break;
            }
            case OP_DUP:
                if (f->sp <= 0 || !push_val(f, f->stack[f->sp - 1])) goto cleanup;
                break;
            case OP_POP:
            {
                ObfyVmVal dummy;
                if (!pop_val(f, &dummy)) goto cleanup;
                break;
            }
            case OP_ADD:
            case OP_SUB:
            case OP_MUL:
            case OP_DIV:
            case OP_REM:
            case OP_DIV_UN:
            case OP_REM_UN:
            case OP_AND:
            case OP_OR:
            case OP_XOR:
            {
                ObfyVmVal r, l, res;
                if (!pop_val(f, &r) || !pop_val(f, &l)) goto cleanup;
                widen_float_pair(&l, &r);
                if (l.type != r.type) goto cleanup;
                if (op == OP_ADD)
                {
                    if (l.type == OBFY_VTYPE_I4) res = mk_i4((int32_t)((uint32_t)(int32_t)l.bits + (uint32_t)(int32_t)r.bits));
                    else if (l.type == OBFY_VTYPE_I8) res = mk_i8((int64_t)((uint64_t)l.bits + (uint64_t)r.bits));
                    else if (l.type == OBFY_VTYPE_R4) res = mk_r4(to_r4_bits(l) + to_r4_bits(r));
                    else if (l.type == OBFY_VTYPE_R8) res = mk_r8(to_r8_bits(l) + to_r8_bits(r));
                    else goto cleanup;
                }
                else if (op == OP_SUB)
                {
                    if (l.type == OBFY_VTYPE_I4) res = mk_i4((int32_t)((uint32_t)(int32_t)l.bits - (uint32_t)(int32_t)r.bits));
                    else if (l.type == OBFY_VTYPE_I8) res = mk_i8((int64_t)((uint64_t)l.bits - (uint64_t)r.bits));
                    else if (l.type == OBFY_VTYPE_R4) res = mk_r4(to_r4_bits(l) - to_r4_bits(r));
                    else if (l.type == OBFY_VTYPE_R8) res = mk_r8(to_r8_bits(l) - to_r8_bits(r));
                    else goto cleanup;
                }
                else if (op == OP_MUL)
                {
                    if (l.type == OBFY_VTYPE_I4) res = mk_i4((int32_t)((uint32_t)(int32_t)l.bits * (uint32_t)(int32_t)r.bits));
                    else if (l.type == OBFY_VTYPE_I8) res = mk_i8((int64_t)((uint64_t)l.bits * (uint64_t)r.bits));
                    else if (l.type == OBFY_VTYPE_R4) res = mk_r4(to_r4_bits(l) * to_r4_bits(r));
                    else if (l.type == OBFY_VTYPE_R8) res = mk_r8(to_r8_bits(l) * to_r8_bits(r));
                    else goto cleanup;
                }
                else if (op == OP_DIV || op == OP_REM)
                {
                    if (l.type == OBFY_VTYPE_I4)
                    {
                        int32_t a = (int32_t)l.bits, b = (int32_t)r.bits;
                        if (b == 0 || (a == INT32_MIN && b == -1))
                        {
                            int st = invoke_bridged_op(&ex, f, (uint32_t)op, (uint32_t)(b == 0 ? 1u : 2u), 0u, 0u, 0, &thrown_ex);
                            if (st == OBFY_BRIDGE_EXCEPTION) { handle_ex = 1; break; }
                            goto cleanup;
                        }
                        res = mk_i4(op == OP_DIV ? (a / b) : (a % b));
                    }
                    else if (l.type == OBFY_VTYPE_I8)
                    {
                        int64_t a = l.bits, b = r.bits;
                        if (b == 0 || (a == INT64_MIN && b == -1))
                        {
                            int st = invoke_bridged_op(&ex, f, (uint32_t)op, (uint32_t)(b == 0 ? 1u : 2u), 0u, 0u, 0, &thrown_ex);
                            if (st == OBFY_BRIDGE_EXCEPTION) { handle_ex = 1; break; }
                            goto cleanup;
                        }
                        res = mk_i8(op == OP_DIV ? (a / b) : (a % b));
                    }
                    else if (l.type == OBFY_VTYPE_R4)
                    {
                        float a = to_r4_bits(l), b = to_r4_bits(r);
                        res = mk_r4(op == OP_DIV ? (a / b) : fmodf(a, b));
                    }
                    else if (l.type == OBFY_VTYPE_R8)
                    {
                        double a = to_r8_bits(l), b = to_r8_bits(r);
                        res = mk_r8(op == OP_DIV ? (a / b) : fmod(a, b));
                    }
                    else goto cleanup;
                }
                else if (op == OP_DIV_UN || op == OP_REM_UN)
                {
                    if (l.type == OBFY_VTYPE_I4)
                    {
                        uint32_t a = (uint32_t)(int32_t)l.bits, b = (uint32_t)(int32_t)r.bits;
                        if (b == 0u)
                        {
                            int st = invoke_bridged_op(&ex, f, (uint32_t)op, 1u, 0u, 0u, 0, &thrown_ex);
                            if (st == OBFY_BRIDGE_EXCEPTION) { handle_ex = 1; break; }
                            goto cleanup;
                        }
                        res = mk_i4((int32_t)(op == OP_DIV_UN ? (a / b) : (a % b)));
                    }
                    else if (l.type == OBFY_VTYPE_I8)
                    {
                        uint64_t a = (uint64_t)l.bits, b = (uint64_t)r.bits;
                        if (b == 0u)
                        {
                            int st = invoke_bridged_op(&ex, f, (uint32_t)op, 1u, 0u, 0u, 0, &thrown_ex);
                            if (st == OBFY_BRIDGE_EXCEPTION) { handle_ex = 1; break; }
                            goto cleanup;
                        }
                        res = mk_i8((int64_t)(op == OP_DIV_UN ? (a / b) : (a % b)));
                    }
                    else goto cleanup;
                }
                else /* AND / OR / XOR */
                {
                    if (l.type == OBFY_VTYPE_I4)
                    {
                        uint32_t a = (uint32_t)(int32_t)l.bits, b = (uint32_t)(int32_t)r.bits;
                        res = mk_i4((int32_t)(op == OP_AND ? (a & b) : (op == OP_OR ? (a | b) : (a ^ b))));
                    }
                    else if (l.type == OBFY_VTYPE_I8)
                    {
                        uint64_t a = (uint64_t)l.bits, b = (uint64_t)r.bits;
                        res = mk_i8((int64_t)(op == OP_AND ? (a & b) : (op == OP_OR ? (a | b) : (a ^ b))));
                    }
                    else goto cleanup;
                }
                if (!push_val(f, res)) goto cleanup;
                break;
            }
            case OP_NOT:
            {
                ObfyVmVal v;
                if (!pop_val(f, &v)) goto cleanup;
                if (v.type == OBFY_VTYPE_I4) { if (!push_val(f, mk_i4((int32_t)~(uint32_t)(int32_t)v.bits))) goto cleanup; }
                else if (v.type == OBFY_VTYPE_I8) { if (!push_val(f, mk_i8((int64_t)~(uint64_t)v.bits))) goto cleanup; }
                else goto cleanup;
                break;
            }
            case OP_NEG:
            {
                ObfyVmVal v;
                if (!pop_val(f, &v)) goto cleanup;
                if (v.type == OBFY_VTYPE_I4) { if (!push_val(f, mk_i4((int32_t)(0u - (uint32_t)(int32_t)v.bits)))) goto cleanup; }
                else if (v.type == OBFY_VTYPE_I8) { if (!push_val(f, mk_i8((int64_t)(0ULL - (uint64_t)v.bits)))) goto cleanup; }
                else if (v.type == OBFY_VTYPE_R4) { if (!push_val(f, mk_r4(-to_r4_bits(v)))) goto cleanup; }
                else if (v.type == OBFY_VTYPE_R8) { if (!push_val(f, mk_r8(-to_r8_bits(v)))) goto cleanup; }
                else goto cleanup;
                break;
            }
            case OP_SHL:
            case OP_SHR:
            case OP_SHR_UN:
            {
                ObfyVmVal cnt, val;
                uint32_t sh;
                if (!pop_val(f, &cnt) || !pop_val(f, &val) || cnt.type != OBFY_VTYPE_I4) goto cleanup;
                if (val.type == OBFY_VTYPE_I4)
                {
                    sh = ((uint32_t)(int32_t)cnt.bits) & 31u;
                    if (op == OP_SHL) val = mk_i4((int32_t)((uint32_t)(int32_t)val.bits << sh));
                    else if (op == OP_SHR) val = mk_i4((int32_t)val.bits >> sh);
                    else val = mk_i4((int32_t)((uint32_t)(int32_t)val.bits >> sh));
                }
                else if (val.type == OBFY_VTYPE_I8)
                {
                    sh = ((uint32_t)(int32_t)cnt.bits) & 63u;
                    if (op == OP_SHL) val = mk_i8((int64_t)((uint64_t)val.bits << sh));
                    else if (op == OP_SHR) val = mk_i8(val.bits >> sh);
                    else val = mk_i8((int64_t)((uint64_t)val.bits >> sh));
                }
                else goto cleanup;
                if (!push_val(f, val)) goto cleanup;
                break;
            }
            case OP_CONV_I4:
            case OP_CONV_I8:
            case OP_CONV_R4:
            case OP_CONV_R8:
            case OP_CONV_U4:
            case OP_CONV_U8:
            case OP_CONV_I:
            case OP_CONV_U:
            {
                ObfyVmVal v, res;
                if (!pop_val(f, &v)) goto cleanup;
                if (op == OP_CONV_I4) { int32_t t; if (!to_i4(v, &t)) goto cleanup; res = mk_i4(t); }
                else if (op == OP_CONV_I8) { int64_t t; if (!to_i8(v, 0, &t)) goto cleanup; res = mk_i8(t); }
                else if (op == OP_CONV_R4) { float t; if (!to_float(v, &t)) goto cleanup; res = mk_r4(t); }
                else if (op == OP_CONV_R8) { double t; if (!to_double(v, &t)) goto cleanup; res = mk_r8(t); }
                else if (op == OP_CONV_U4) { uint32_t t; if (!to_u4(v, &t)) goto cleanup; res = mk_i4((int32_t)t); }
                else if (op == OP_CONV_I) { int64_t t; if (!to_i8(v, 0, &t)) goto cleanup; res = mk_i8(sizeof(void *) == 4u ? (int64_t)(int32_t)t : t); }
                else if (op == OP_CONV_U) { int64_t t; if (!to_i8(v, 1, &t)) goto cleanup; res = mk_i8(sizeof(void *) == 4u ? (int64_t)(uint64_t)(uint32_t)t : t); }
                else { int64_t t; if (!to_i8(v, 1, &t)) goto cleanup; res = mk_i8(t); }
                if (!push_val(f, res)) goto cleanup;
                break;
            }
            case OP_CEQ:
            case OP_CGT:
            case OP_CGT_UN:
            case OP_CLT:
            case OP_CLT_UN:
            {
                ObfyVmVal r, l;
                int c = 0;
                if (!pop_val(f, &r) || !pop_val(f, &l)) goto cleanup;
                if (op == OP_CEQ) { if (!cmp_equal(&ex, l, r, &c)) goto cleanup; }
                else if (op == OP_CGT) { if (!cmp_greater(l, r, 0, &c)) goto cleanup; }
                else if (op == OP_CGT_UN) { if (!cmp_greater(l, r, 1, &c)) goto cleanup; }
                else if (op == OP_CLT) { if (!cmp_less(l, r, 0, &c)) goto cleanup; }
                else { if (!cmp_less(l, r, 1, &c)) goto cleanup; }
                if (!push_val(f, mk_i4(c ? 1 : 0))) goto cleanup;
                break;
            }
            case OP_BR:
            {
                uint16_t off;
                if (!read_u16(f, &off) || !branch_to(f, off)) goto cleanup;
                break;
            }
            case OP_BRTRUE:
            case OP_BRFALSE:
            {
                ObfyVmVal v;
                uint16_t off;
                int t = 0;
                if (!pop_val(f, &v) || !is_true_val(v, &t) || !read_u16(f, &off)) goto cleanup;
                if ((op == OP_BRTRUE ? t : !t) && !branch_to(f, off)) goto cleanup;
                break;
            }
            case OP_BEQ:
            case OP_BNE:
            case OP_BLT:
            case OP_BLE:
            case OP_BGT:
            case OP_BGE:
            case OP_BLT_UN:
            case OP_BLE_UN:
            case OP_BGT_UN:
            case OP_BGE_UN:
            {
                ObfyVmVal r, l;
                uint16_t off;
                int take = 0;
                if (!pop_val(f, &r) || !pop_val(f, &l) || !read_u16(f, &off)) goto cleanup;
                if (op == OP_BEQ) { if (!cmp_equal(&ex, l, r, &take)) goto cleanup; }
                else if (op == OP_BNE) { if (!cmp_equal(&ex, l, r, &take)) goto cleanup; take = !take; }
                else if (op == OP_BLT) { if (!cmp_less(l, r, 0, &take)) goto cleanup; }
                else if (op == OP_BLE) { if (!cmp_less_or_eq(l, r, 0, &take)) goto cleanup; }
                else if (op == OP_BGT) { if (!cmp_greater(l, r, 0, &take)) goto cleanup; }
                else if (op == OP_BGE) { if (!cmp_greater_or_eq(l, r, 0, &take)) goto cleanup; }
                else if (op == OP_BLT_UN) { if (!cmp_less(l, r, 1, &take)) goto cleanup; }
                else if (op == OP_BLE_UN) { if (!cmp_less_or_eq(l, r, 1, &take)) goto cleanup; }
                else if (op == OP_BGT_UN) { if (!cmp_greater(l, r, 1, &take)) goto cleanup; }
                else { if (!cmp_greater_or_eq(l, r, 1, &take)) goto cleanup; }
                if (take && !branch_to(f, off)) goto cleanup;
                break;
            }
            case OP_SWITCH:
            {
                ObfyVmVal v;
                uint16_t count;
                int32_t table_start;
                int32_t table_bytes;
                uint32_t idx;
                if (!pop_val(f, &v) || v.type != OBFY_VTYPE_I4 || !read_u16(f, &count)) goto cleanup;
                idx = (uint32_t)(int32_t)v.bits;
                table_start = f->ip;
                table_bytes = (int32_t)count * 2;
                if (table_start + table_bytes > vm_method_end(f->method_id)) goto cleanup;
                if (idx < (uint32_t)count)
                {
                    uint16_t off;
                    f->ip = table_start + (int32_t)idx * 2;
                    if (!read_u16(f, &off) || !branch_to(f, off)) goto cleanup;
                }
                else
                {
                    f->ip = table_start + table_bytes;
                }
                break;
            }
            case OP_CALL_VM:
            {
                uint16_t target_id;
                uint8_t argc;
                ObfyVmVal *cargs = NULL;
                int32_t i;
                int32_t next;
                if (!read_u16(f, &target_id) || !read_u8(f, &argc) || (uint32_t)target_id >= g_vm.method_count) goto cleanup;
                if (argc > 0u)
                {
                    cargs = (ObfyVmVal *)calloc((size_t)argc, sizeof(ObfyVmVal));
                    if (cargs == NULL) goto cleanup;
                    for (i = (int32_t)argc - 1; i >= 0; i--)
                    {
                        if (!pop_val(f, &cargs[i])) { free(cargs); goto cleanup; }
                    }
                }
                next = ex.depth + 1;
                if (!ensure_frame_capacity(&ex, next) || !init_frame(&ex.frames[next], (int32_t)target_id, cargs, (int32_t)argc))
                {
                    free(cargs);
                    goto cleanup;
                }
                ex.depth = next;
                break;
            }
            case OP_NEWOBJ:
            {
                uint16_t midx;
                int32_t pcnt;
                int st;
                if (!read_u16(f, &midx) || (uint32_t)midx >= g_vm.method_table_count) goto cleanup;
                pcnt = (int32_t)(g_vm.method_sig_info[midx] & 0xFFu);
                st = invoke_bridged_op(&ex, f, OP_NEWOBJ, (uint32_t)midx, 0u, 0u, pcnt, &thrown_ex);
                if (st == OBFY_BRIDGE_EXCEPTION) { handle_ex = 1; break; }
                if (st != OBFY_BRIDGE_OK) goto cleanup;
                break;
            }
            case OP_CALL:
            case OP_CALLVIRT:
            {
                uint16_t midx;
                int32_t pcnt;
                int st;
                if (!read_u16(f, &midx) || (uint32_t)midx >= g_vm.method_table_count) goto cleanup;
                pcnt = (int32_t)(g_vm.method_sig_info[midx] & 0xFFu) + ((g_vm.method_sig_info[midx] & 0x100u) ? 1 : 0);
                st = invoke_bridged_op(&ex, f, (uint32_t)op, (uint32_t)midx, 0u, op == OP_CALLVIRT ? 1u : 0u, pcnt, &thrown_ex);
                if (st == OBFY_BRIDGE_EXCEPTION) { handle_ex = 1; break; }
                if (st != OBFY_BRIDGE_OK) goto cleanup;
                break;
            }
            case OP_CALLVIRT_CONSTRAINED:
            {
                uint16_t midx, tidx;
                int32_t pcnt;
                int st;
                if (!read_u16(f, &midx) || !read_u16(f, &tidx) || (uint32_t)midx >= g_vm.method_table_count) goto cleanup;
                pcnt = (int32_t)(g_vm.method_sig_info[midx] & 0xFFu) + 1;
                st = invoke_bridged_op(&ex, f, OP_CALLVIRT_CONSTRAINED, (uint32_t)midx, (uint32_t)tidx, 1u, pcnt, &thrown_ex);
                if (st == OBFY_BRIDGE_EXCEPTION) { handle_ex = 1; break; }
                if (st != OBFY_BRIDGE_OK) goto cleanup;
                break;
            }
            case OP_LDFLD:
            case OP_LDSFLD:
            {
                uint16_t fidx;
                int st;
                if (!read_u16(f, &fidx)) goto cleanup;
                st = invoke_bridged_op(&ex, f, (uint32_t)op, (uint32_t)fidx, 0u, op == OP_LDSFLD ? 1u : 0u, op == OP_LDSFLD ? 0 : 1, &thrown_ex);
                if (st == OBFY_BRIDGE_EXCEPTION) { handle_ex = 1; break; }
                if (st != OBFY_BRIDGE_OK) goto cleanup;
                break;
            }
            case OP_STFLD:
            case OP_STSFLD:
            {
                uint16_t fidx;
                int st;
                if (!read_u16(f, &fidx)) goto cleanup;
                st = invoke_bridged_op(&ex, f, (uint32_t)op, (uint32_t)fidx, 0u, op == OP_STSFLD ? 1u : 0u, op == OP_STSFLD ? 1 : 2, &thrown_ex);
                if (st == OBFY_BRIDGE_EXCEPTION) { handle_ex = 1; break; }
                if (st != OBFY_BRIDGE_OK) goto cleanup;
                break;
            }
            case OP_BOX:
            case OP_UNBOX_ANY:
            case OP_CASTCLASS:
            case OP_ISINST:
            case OP_NEWARR:
            case OP_INITOBJ:
            case OP_LDOBJ:
            {
                uint16_t tidx;
                int st;
                if (!read_u16(f, &tidx)) goto cleanup;
                st = invoke_bridged_op(&ex, f, (uint32_t)op, (uint32_t)tidx, 0u, op == OP_CASTCLASS ? 1u : 0u, 1, &thrown_ex);
                if (st == OBFY_BRIDGE_EXCEPTION) { handle_ex = 1; break; }
                if (st != OBFY_BRIDGE_OK) goto cleanup;
                break;
            }
            case OP_STOBJ:
            {
                uint16_t tidx;
                int st;
                if (!read_u16(f, &tidx)) goto cleanup;
                st = invoke_bridged_op(&ex, f, OP_STOBJ, (uint32_t)tidx, 0u, 0u, 2, &thrown_ex);
                if (st == OBFY_BRIDGE_EXCEPTION) { handle_ex = 1; break; }
                if (st != OBFY_BRIDGE_OK) goto cleanup;
                break;
            }
            case OP_LDLEN:
            {
                int st = invoke_bridged_op(&ex, f, OP_LDLEN, 0u, 0u, 0u, 1, &thrown_ex);
                if (st == OBFY_BRIDGE_EXCEPTION) { handle_ex = 1; break; }
                if (st != OBFY_BRIDGE_OK) goto cleanup;
                break;
            }
            case OP_LDELEM_I4:
            case OP_LDELEM_I8:
            case OP_LDELEM_R4:
            case OP_LDELEM_R8:
            case OP_LDELEM_REF:
            case OP_LDELEM_I:
            {
                int st = invoke_bridged_op(&ex, f, (uint32_t)op, 0u, 0u, 0u, 2, &thrown_ex);
                if (st == OBFY_BRIDGE_EXCEPTION) { handle_ex = 1; break; }
                if (st != OBFY_BRIDGE_OK) goto cleanup;
                break;
            }
            case OP_STELEM_I4:
            case OP_STELEM_I8:
            case OP_STELEM_R4:
            case OP_STELEM_R8:
            case OP_STELEM_REF:
            case OP_STELEM_I:
            {
                int st = invoke_bridged_op(&ex, f, (uint32_t)op, 0u, 0u, 0u, 3, &thrown_ex);
                if (st == OBFY_BRIDGE_EXCEPTION) { handle_ex = 1; break; }
                if (st != OBFY_BRIDGE_OK) goto cleanup;
                break;
            }
            case OP_THROW:
            {
                int st = invoke_bridged_op(&ex, f, OP_THROW, 0u, 0u, 0u, 1, &thrown_ex);
                if (st == OBFY_BRIDGE_EXCEPTION) { handle_ex = 1; break; }
                goto cleanup;
            }
            case OP_RETHROW:
            {
                int32_t i;
                int found = 0;
                for (i = f->catch_count - 1; i >= 0; i--)
                {
                    if (f->catch_stack[i].handler_start <= f->instr_rel_ip && f->instr_rel_ip < f->catch_stack[i].handler_end)
                    {
                        thrown_ex = f->catch_stack[i].active_ex_handle;
                        found = 1;
                        break;
                    }
                }
                if (!found) goto cleanup;
                handle_ex = 1;
                break;
            }
            case OP_LEAVE:
            {
                uint16_t target;
                int32_t leave_ip = f->instr_rel_ip;
                int has_bound;
                uint16_t bound_start;
                int32_t bound_end;
                NativeEhClause fin_stack[16];
                NativeEhClause *fins = fin_stack;
                int32_t fin_cap = 16;
                int32_t fin_count = 0;
                int32_t i;

                if (!read_u16(f, &target)) goto cleanup;
                f->sp = 0;
                if ((int32_t)target >= vm_method_end(f->method_id) - g_vm.starts[f->method_id]) goto cleanup;

                has_bound = (f->unwind_count > 0 && f->unwind_stack[f->unwind_count - 1].started);
                bound_start = has_bound ? f->unwind_stack[f->unwind_count - 1].handler_start : 0u;
                bound_end = has_bound ? (int32_t)f->unwind_stack[f->unwind_count - 1].handler_end : INT32_MAX;

                if (g_vm.eh_clause_count > 0u && g_vm.eh_starts != NULL)
                {
                    int32_t eh_begin = g_vm.eh_starts[f->method_id];
                    int32_t eh_end = g_vm.eh_starts[f->method_id + 1];
                    for (i = eh_begin; i < eh_end; i++)
                    {
                        NativeEhClause c = g_vm.eh_clauses[i];
                        if (c.kind != EH_KIND_FINALLY) continue;
                        if (c.try_start < bound_start || (int32_t)c.try_end > bound_end) continue;
                        if ((int32_t)c.try_start <= leave_ip && leave_ip < (int32_t)c.try_end &&
                            !(c.try_start <= target && target < c.try_end))
                        {
                            if (fin_count >= fin_cap)
                            {
                                int32_t ncap = fin_cap * 2;
                                NativeEhClause *g = (NativeEhClause *)malloc((size_t)ncap * sizeof(NativeEhClause));
                                if (g == NULL) { if (fins != fin_stack) free(fins); goto cleanup; }
                                memcpy(g, fins, (size_t)fin_count * sizeof(NativeEhClause));
                                if (fins != fin_stack) free(fins);
                                fins = g;
                                fin_cap = ncap;
                            }
                            fins[fin_count++] = c;
                        }
                    }
                }

                if (fin_count == 0)
                {
                    prune_catch_stack(f, target);
                    if (!branch_to(f, target)) goto cleanup;
                    break;
                }

                prune_catch_stack(f, fins[0].handler_start);
                for (i = fin_count - 1; i >= 0; i--)
                {
                    NativeUnwindEntry ue;
                    memset(&ue, 0, sizeof(ue));
                    ue.handler_start = fins[i].handler_start;
                    ue.handler_end = fins[i].handler_end;
                    ue.is_exception = 0u;
                    ue.has_resume_target = (i == fin_count - 1) ? 1u : 0u;
                    ue.resume_target = (i == fin_count - 1) ? target : 0u;
                    ue.catch_clause_after = -1;
                    ue.pending_ex_handle = 0;
                    ue.started = (i == 0) ? 1u : 0u;
                    if (!push_unwind(f, ue)) { if (fins != fin_stack) free(fins); goto cleanup; }
                }
                {
                    int ok = branch_to(f, fins[0].handler_start);
                    if (fins != fin_stack) free(fins);
                    if (!ok) goto cleanup;
                }
                break;
            }
            case OP_ENDFINALLY:
            {
                NativeUnwindEntry popped;
                if (f->unwind_count <= 0) goto cleanup;
                f->sp = 0;
                popped = f->unwind_stack[--f->unwind_count];
                if (f->unwind_count > 0 && !f->unwind_stack[f->unwind_count - 1].started)
                {
                    NativeUnwindEntry *next = &f->unwind_stack[f->unwind_count - 1];
                    next->started = 1u;
                    prune_catch_stack(f, next->handler_start);
                    if (!branch_to(f, next->handler_start)) goto cleanup;
                    break;
                }
                if (popped.has_resume_target)
                {
                    prune_catch_stack(f, popped.resume_target);
                    if (!branch_to(f, popped.resume_target)) goto cleanup;
                    break;
                }
                if (popped.catch_clause_after >= 0)
                {
                    NativeEhClause cc = g_vm.eh_clauses[popped.catch_clause_after];
                    NativeCatchEntry ce;
                    ce.handler_start = cc.handler_start;
                    ce.handler_end = cc.handler_end;
                    ce.active_ex_handle = popped.pending_ex_handle;
                    prune_catch_stack(f, cc.handler_start);
                    if (!push_catch(f, ce) || !push_val(f, mk_o(popped.pending_ex_handle)) || !branch_to(f, cc.handler_start))
                        goto cleanup;
                    break;
                }
                if (popped.is_exception)
                {
                    int32_t pending = popped.pending_ex_handle;
                    if (f->unwind_count > 0)
                    {
                        int32_t unhand = 0;
                        if (!try_handle_exception(&ex, pending, 1, -1, 0u, 0, 0, &unhand))
                        {
                            *out_ex_handle = unhand;
                            rc = OBFY_BRIDGE_EXCEPTION;
                            goto cleanup;
                        }
                        break;
                    }
                    if (ex.depth == 0)
                        writeback_top_args(&ex);
                    free_frame(f);
                    ex.depth--;
                    if (ex.depth < 0)
                    {
                        *out_ex_handle = pending;
                        rc = OBFY_BRIDGE_EXCEPTION;
                        goto cleanup;
                    }
                    {
                        int32_t unhand = 0;
                        if (!try_handle_exception(&ex, pending, 0, -1, 0u, 0, 0, &unhand))
                        {
                            *out_ex_handle = unhand;
                            rc = OBFY_BRIDGE_EXCEPTION;
                            goto cleanup;
                        }
                    }
                    break;
                }
                goto cleanup;
            }
            case OP_ENDFILTER:
            {
                ObfyVmVal v;
                int32_t res = 0;
                int32_t clause_idx;
                int32_t fex;
                uint8_t hpb;
                int32_t pbs, pbe;
                if (!f->is_filter || ex.depth <= 0 || !pop_val(f, &v) || !to_i4(v, &res)) goto cleanup;
                clause_idx = f->filter_clause_idx;
                fex = f->filter_ex_handle;
                hpb = f->filter_has_prev_bound;
                pbs = f->filter_prev_bound_start;
                pbe = f->filter_prev_bound_end;
                free_frame(f);
                ex.depth--;
                if (res != 0)
                {
                    if (!enter_matched_filter_clause(&ex, clause_idx, fex, hpb, pbs, pbe))
                        goto cleanup;
                }
                else
                {
                    int32_t unhand = 0;
                    if (!try_handle_exception(&ex, fex, 0, clause_idx + 1, hpb, pbs, pbe, &unhand))
                    {
                        *out_ex_handle = unhand;
                        rc = OBFY_BRIDGE_EXCEPTION;
                        goto cleanup;
                    }
                }
                break;
            }
            /* --- 8 Fused superoperators --- */
            case OP_LDLOC_LDCI4_ADD:
            {
                uint8_t loc; int32_t imm;
                if (!read_u8(f, &loc) || !read_i32(f, &imm) || (int32_t)loc >= f->local_count) goto cleanup;
                if (f->locals[loc].type != OBFY_VTYPE_I4) goto cleanup;
                if (!push_val(f, mk_i4((int32_t)((uint32_t)(int32_t)f->locals[loc].bits + (uint32_t)imm)))) goto cleanup;
                break;
            }
            case OP_LDLOC_INC_STLOC:
            {
                uint8_t loc;
                if (!read_u8(f, &loc) || (int32_t)loc >= f->local_count || f->locals[loc].type != OBFY_VTYPE_I4) goto cleanup;
                f->locals[loc] = mk_i4((int32_t)((uint32_t)(int32_t)f->locals[loc].bits + 1u));
                break;
            }
            case OP_LDLOC_LDLOC_ADD:
            {
                uint8_t la, lb; ObfyVmVal l, r, res;
                if (!read_u8(f, &la) || !read_u8(f, &lb) || (int32_t)la >= f->local_count || (int32_t)lb >= f->local_count) goto cleanup;
                l = f->locals[la]; r = f->locals[lb];
                widen_float_pair(&l, &r);
                if (l.type != r.type) goto cleanup;
                if (l.type == OBFY_VTYPE_I4) res = mk_i4((int32_t)((uint32_t)(int32_t)l.bits + (uint32_t)(int32_t)r.bits));
                else if (l.type == OBFY_VTYPE_I8) res = mk_i8((int64_t)((uint64_t)l.bits + (uint64_t)r.bits));
                else if (l.type == OBFY_VTYPE_R4) res = mk_r4(to_r4_bits(l) + to_r4_bits(r));
                else if (l.type == OBFY_VTYPE_R8) res = mk_r8(to_r8_bits(l) + to_r8_bits(r));
                else goto cleanup;
                if (!push_val(f, res)) goto cleanup;
                break;
            }
            case OP_LDARG0_LDARG1_ADD:
            {
                ObfyVmVal l, r, res;
                if (f->arg_count < 2) goto cleanup;
                l = f->args[0]; r = f->args[1];
                widen_float_pair(&l, &r);
                if (l.type != r.type) goto cleanup;
                if (l.type == OBFY_VTYPE_I4) res = mk_i4((int32_t)((uint32_t)(int32_t)l.bits + (uint32_t)(int32_t)r.bits));
                else if (l.type == OBFY_VTYPE_I8) res = mk_i8((int64_t)((uint64_t)l.bits + (uint64_t)r.bits));
                else if (l.type == OBFY_VTYPE_R4) res = mk_r4(to_r4_bits(l) + to_r4_bits(r));
                else if (l.type == OBFY_VTYPE_R8) res = mk_r8(to_r8_bits(l) + to_r8_bits(r));
                else goto cleanup;
                if (!push_val(f, res)) goto cleanup;
                break;
            }
            case OP_LDLOC_LDCI4_BLT:
            {
                uint8_t loc; int32_t imm; uint16_t tgt; int take = 0;
                if (!read_u8(f, &loc) || !read_i32(f, &imm) || !read_u16(f, &tgt) || (int32_t)loc >= f->local_count) goto cleanup;
                if (!cmp_less(f->locals[loc], mk_i4(imm), 0, &take)) goto cleanup;
                if (take && !branch_to(f, tgt)) goto cleanup;
                break;
            }
            case OP_LDLOC_LDLOC_BLT:
            {
                uint8_t la, lb; uint16_t tgt; int take = 0;
                if (!read_u8(f, &la) || !read_u8(f, &lb) || !read_u16(f, &tgt) ||
                    (int32_t)la >= f->local_count || (int32_t)lb >= f->local_count) goto cleanup;
                if (!cmp_less(f->locals[la], f->locals[lb], 0, &take)) goto cleanup;
                if (take && !branch_to(f, tgt)) goto cleanup;
                break;
            }
            case OP_LDARG_LDCI4_ADD:
            {
                uint8_t arg; int32_t imm;
                if (!read_u8(f, &arg) || !read_i32(f, &imm) || (int32_t)arg >= f->arg_count) goto cleanup;
                if (f->args[arg].type != OBFY_VTYPE_I4) goto cleanup;
                if (!push_val(f, mk_i4((int32_t)((uint32_t)(int32_t)f->args[arg].bits + (uint32_t)imm)))) goto cleanup;
                break;
            }
            case OP_LDCI4_STLOC:
            {
                int32_t imm; uint8_t loc;
                if (!read_i32(f, &imm) || !read_u8(f, &loc) || (int32_t)loc >= f->local_count) goto cleanup;
                f->locals[loc] = mk_i4(imm);
                break;
            }
            /* --- ByRef address & indirect loads/stores --- */
            case OP_LDLOCA:
            {
                uint8_t loc; int32_t cidx;
                if (!read_u8(f, &loc) || (int32_t)loc >= f->local_count) goto cleanup;
                cidx = alloc_cell(&ex, f->locals, (int32_t)loc, 0xFFu, 0, mk_i4(0));
                if (cidx < 0 || !push_val(f, mk_byref(cidx))) goto cleanup;
                break;
            }
            case OP_LDARGA:
            {
                uint8_t arg; int32_t cidx;
                if (!read_u8(f, &arg) || (int32_t)arg >= f->arg_count) goto cleanup;
                cidx = alloc_cell(&ex, f->args, (int32_t)arg, 0xFFu, 0, mk_i4(0));
                if (cidx < 0 || !push_val(f, mk_byref(cidx))) goto cleanup;
                break;
            }
            case OP_LDIND_I1: case OP_LDIND_U1: case OP_LDIND_I2: case OP_LDIND_U2:
            case OP_LDIND_I4: case OP_LDIND_U4: case OP_LDIND_I8:
            case OP_LDIND_R4: case OP_LDIND_R8: case OP_LDIND_REF: case OP_LDIND_I:
            {
                ObfyVmVal ptr_v, *cp, out_v;
                if (!pop_val(f, &ptr_v) || ptr_v.type != OBFY_VTYPE_BYREF) goto cleanup;
                cp = cell_val_ptr(&ex, (int32_t)ptr_v.bits);
                if (cp == NULL) goto cleanup;
                if (op == OP_LDIND_REF) { if (cp->type != OBFY_VTYPE_O) goto cleanup; out_v = *cp; }
                else if (op == OP_LDIND_R4) { float fv; if (!to_float(*cp, &fv)) goto cleanup; out_v = mk_r4(fv); }
                else if (op == OP_LDIND_R8) { double dv; if (!to_double(*cp, &dv)) goto cleanup; out_v = mk_r8(dv); }
                else
                {
                    if (cp->type != OBFY_VTYPE_I4 && cp->type != OBFY_VTYPE_I8) goto cleanup;
                    if (op == OP_LDIND_I1) out_v = mk_i4((int32_t)(int8_t)(int32_t)cp->bits);
                    else if (op == OP_LDIND_U1) out_v = mk_i4((int32_t)(uint8_t)(int32_t)cp->bits);
                    else if (op == OP_LDIND_I2) out_v = mk_i4((int32_t)(int16_t)(int32_t)cp->bits);
                    else if (op == OP_LDIND_U2) out_v = mk_i4((int32_t)(uint16_t)(int32_t)cp->bits);
                    else if (op == OP_LDIND_I4) out_v = mk_i4((int32_t)cp->bits);
                    else if (op == OP_LDIND_U4) out_v = mk_i4((int32_t)(uint32_t)(int32_t)cp->bits);
                    else if (op == OP_LDIND_I) out_v = mk_i8(sizeof(void *) == 4u ? (int64_t)(int32_t)cp->bits : cp->bits);
                    else out_v = mk_i8(cp->bits);
                }
                if (!push_val(f, out_v)) goto cleanup;
                break;
            }
            case OP_STIND_I1: case OP_STIND_I2: case OP_STIND_I4: case OP_STIND_I8:
            case OP_STIND_R4: case OP_STIND_R8: case OP_STIND_REF: case OP_STIND_I:
            {
                ObfyVmVal val_v, ptr_v, *cp;
                uint8_t sk;
                if (!pop_val(f, &val_v) || !pop_val(f, &ptr_v) || ptr_v.type != OBFY_VTYPE_BYREF) goto cleanup;
                cp = cell_val_ptr(&ex, (int32_t)ptr_v.bits);
                if (cp == NULL) goto cleanup;
                sk = ex.cells[(int32_t)ptr_v.bits].slot_kind;
                if (op == OP_STIND_REF) { if (val_v.type != OBFY_VTYPE_O) goto cleanup; *cp = val_v; }
                else if (op == OP_STIND_R4) { float fv; if (!to_float(val_v, &fv)) goto cleanup; *cp = mk_r4(fv); }
                else if (op == OP_STIND_R8) { double dv; if (!to_double(val_v, &dv)) goto cleanup; *cp = mk_r8(dv); }
                else
                {
                    if (val_v.type != OBFY_VTYPE_I4 && val_v.type != OBFY_VTYPE_I8) goto cleanup;
                    if (op == OP_STIND_I1) *cp = mk_i4((sk == OBFY_VMKIND_U1 || sk == OBFY_VMKIND_BOOL) ? (int32_t)(uint8_t)(int32_t)val_v.bits : (int32_t)(int8_t)(int32_t)val_v.bits);
                    else if (op == OP_STIND_I2) *cp = mk_i4((sk == OBFY_VMKIND_U2 || sk == OBFY_VMKIND_CHAR) ? (int32_t)(uint16_t)(int32_t)val_v.bits : (int32_t)(int16_t)(int32_t)val_v.bits);
                    else if (op == OP_STIND_I4) *cp = mk_i4((int32_t)val_v.bits);
                    else if (op == OP_STIND_I) *cp = mk_i8(sizeof(void *) == 4u ? (int64_t)(int32_t)val_v.bits : val_v.bits);
                    else *cp = mk_i8(val_v.bits);
                }
                break;
            }
            case OP_SYNC_ROLL:
                f->roll = vm_init_roll(g_vm.starts[f->method_id], f->ip - g_vm.starts[f->method_id]);
                break;
            case OP_RET:
            {
                uint8_t rkind;
                int is_void;
                ObfyVmVal ret_v;
                int32_t cur_mid = f->method_id;
                if (f->is_filter) goto cleanup;
                rkind = g_vm.return_kinds[cur_mid];
                is_void = (rkind == OBFY_VMKIND_VOID);
                memset(&ret_v, 0, sizeof(ret_v));
                if (!is_void && !pop_val(f, &ret_v)) goto cleanup;
                if (ex.depth == 0)
                {
                    ObfyVmBridgeReq breq;
                    writeback_top_args(&ex);
                    memset(&breq, 0, sizeof(breq));
                    breq.op = OBFY_BRIDGE_CMD_BOX_RETURN;
                    breq.idx0 = (uint32_t)cur_mid;
                    breq.arg_count = is_void ? 0 : 1;
                    breq.io_vals = is_void ? NULL : &ret_v;
                    bridge(session_ctx, &breq);
                    free_frame(f);
                    ex.depth = -1;
                    rc = breq.out_status;
                    *out_ex_handle = breq.out_ex_handle;
                    goto cleanup;
                }
                free_frame(f);
                ex.depth--;
                if (!is_void)
                {
                    uint8_t want_t = (rkind == OBFY_VMKIND_R8) ? OBFY_VTYPE_R8 : ((rkind == OBFY_VMKIND_R4) ? OBFY_VTYPE_R4 : ret_v.type);
                    if (!push_val(&ex.frames[ex.depth], coerce_float_slot(ret_v, want_t)))
                        goto cleanup;
                }
                break;
            }
            default:
                goto cleanup;
        }

        if (handle_ex)
        {
            int32_t unhand = 0;
            if (!try_handle_exception(&ex, thrown_ex, 0, -1, 0u, 0, 0, &unhand))
            {
                *out_ex_handle = unhand;
                rc = OBFY_BRIDGE_EXCEPTION;
                goto cleanup;
            }
        }
    }

cleanup:
    while (ex.depth >= 0)
    {
        free_frame(&ex.frames[ex.depth]);
        ex.depth--;
    }
    free(ex.frames);
    free(ex.cells);
    free(ex.top_byref_cells);
    return rc;
}
