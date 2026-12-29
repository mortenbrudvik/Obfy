#ifndef OBFY_VM_CORE_H
#define OBFY_VM_CORE_H

#include <stddef.h>
#include <stdint.h>

#ifdef __cplusplus
extern "C" {
#endif

#define OBFY_NATIVE_VM_VERSION 1u
#define OBFY_NATIVE_VM_HEADER_SIZE 36u
#define OBFY_VM_MAX_CALL_DEPTH 100000

enum
{
    OBFY_VTYPE_I4 = 0u,
    OBFY_VTYPE_I8 = 1u,
    OBFY_VTYPE_R4 = 2u,
    OBFY_VTYPE_R8 = 3u,
    OBFY_VTYPE_O = 4u,
    OBFY_VTYPE_BYREF = 5u
};

enum
{
    OBFY_VMKIND_VOID = 0u,
    OBFY_VMKIND_BOOL = 1u,
    OBFY_VMKIND_CHAR = 2u,
    OBFY_VMKIND_I1 = 3u,
    OBFY_VMKIND_U1 = 4u,
    OBFY_VMKIND_I2 = 5u,
    OBFY_VMKIND_U2 = 6u,
    OBFY_VMKIND_I4 = 7u,
    OBFY_VMKIND_U4 = 8u,
    OBFY_VMKIND_I8 = 9u,
    OBFY_VMKIND_U8 = 10u,
    OBFY_VMKIND_R4 = 11u,
    OBFY_VMKIND_R8 = 12u,
    OBFY_VMKIND_REF = 13u,
    OBFY_VMKIND_STRUCT = 14u,
    OBFY_VMKIND_NATIVEINT = 15u
};

enum
{
    OBFY_BRIDGE_OK = 0,
    OBFY_BRIDGE_EXCEPTION = 1,
    OBFY_BRIDGE_FAULT = 2
};

enum
{
    OBFY_BRIDGE_CMD_INIT_ARGS = 200u,
    OBFY_BRIDGE_CMD_WRITEBACK_ARGS = 201u,
    OBFY_BRIDGE_CMD_BOX_RETURN = 202u,
    OBFY_BRIDGE_CMD_MATCH_CATCH = 203u,
    OBFY_BRIDGE_CMD_LDSTR_BYTES = 204u,
    OBFY_BRIDGE_CMD_COERCE_ARG = 205u
};

#pragma pack(push, 1)
typedef struct ObfyNativeVmHeader
{
    uint32_t magic;
    uint32_t version;
    uint32_t total_size;
    uint32_t method_count;
    uint32_t code_len;
    uint32_t eh_clause_count;
    uint32_t method_table_count;
    uint32_t id_mask;
    uint32_t host_flags;
} ObfyNativeVmHeader;
#pragma pack(pop)

typedef struct ObfyVmVal
{
    uint8_t type;
    uint8_t kind;
    uint8_t pad[6];
    int64_t bits;
} ObfyVmVal;

typedef struct ObfyVmBridgeReq
{
    uint32_t op;
    uint32_t idx0;
    uint32_t idx1;
    uint32_t flags;
    int32_t arg_count;
    int32_t out_ex_handle;
    int32_t out_has_ret;
    int32_t out_status;
    const uint8_t *bytes_ptr;
    uint32_t bytes_len;
    uint32_t pad0;
    ObfyVmVal *io_vals;
    ObfyVmVal ret_val;
} ObfyVmBridgeReq;

#if defined(_WIN32)
#define OBFY_VM_CALL __cdecl
#else
#define OBFY_VM_CALL
#endif

typedef int32_t (OBFY_VM_CALL *obfy_vm_bridge_fn)(void *session_ctx, ObfyVmBridgeReq *req);
typedef int32_t (OBFY_VM_CALL *obfy_vm_exec_fn)(
    int32_t masked_method_id,
    void *session_ctx,
    obfy_vm_bridge_fn bridge,
    int32_t *out_ex_handle);

int obfy_vm_parse_and_load(
    uint8_t *plain,
    uint32_t plain_len,
    uint32_t host_flags,
    uint8_t **out_rest,
    uint32_t *out_rest_len);

void obfy_vm_unload(void);
int obfy_vm_is_loaded(void);

int32_t OBFY_VM_CALL obfy_vm_execute(
    int32_t masked_method_id,
    void *session_ctx,
    obfy_vm_bridge_fn bridge,
    int32_t *out_ex_handle);

#ifdef __cplusplus
}
#endif

#endif /* OBFY_VM_CORE_H */
