using dnlib.DotNet;

namespace Obfy.Core.Virtualization;

/// <summary>
/// Interned member tokens written into VM bytecode as u16 indices.
/// </summary>
public sealed class VmMemberTables
{
    public const byte CallFlag = 1;
    public const byte CallvirtFlag = 2;
    public const byte NewobjFlag = 4;

    private readonly Dictionary<string, ushort> _methodKeys = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ushort> _fieldKeys = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ushort> _typeKeys = new(StringComparer.Ordinal);

    public List<IMethod> Methods { get; } = new();
    public List<byte> MethodCallFlags { get; } = new();
    public List<IField> Fields { get; } = new();
    public List<bool> FieldIsStatic { get; } = new();
    public List<ITypeDefOrRef> Types { get; } = new();

    internal readonly record struct Checkpoint(int MethodCount, int FieldCount, int TypeCount, byte[] MethodCallFlags);

    public ushort AddMethod(IMethod method) => AddMethod(method, 0);

    public ushort AddMethod(IMethod method, byte callFlags)
    {
        ArgumentNullException.ThrowIfNull(method);
        var id = Add(Methods, _methodKeys, method, method.MDToken, ScopeKey(method.DeclaringType), method.FullName);
        if (id >= MethodCallFlags.Count)
            MethodCallFlags.Add(callFlags);
        else if (callFlags != 0)
            MethodCallFlags[id] |= callFlags;
        return id;
    }

    public ushort AddField(IField field)
    {
        ArgumentNullException.ThrowIfNull(field);
        var isStatic = field.ResolveFieldDef()?.IsStatic ?? false;
        return AddField(field, isStatic);
    }

    public ushort AddField(IField field, bool isStatic)
    {
        ArgumentNullException.ThrowIfNull(field);
        var id = Add(Fields, _fieldKeys, field, field.MDToken, ScopeKey(field.DeclaringType), field.FullName);
        if (id >= FieldIsStatic.Count)
            FieldIsStatic.Add(isStatic);
        return id;
    }

    public ushort AddType(ITypeDefOrRef type)
    {
        ArgumentNullException.ThrowIfNull(type);
        return Add(Types, _typeKeys, type, type.MDToken, ScopeKey(type), type.FullName);
    }

    internal Checkpoint CaptureCheckpoint() =>
        new(Methods.Count, Fields.Count, Types.Count, MethodCallFlags.ToArray());

    internal void Rollback(Checkpoint checkpoint)
    {
        Rollback(checkpoint.MethodCount, checkpoint.FieldCount, checkpoint.TypeCount);
        var restoreCount = Math.Min(MethodCallFlags.Count, checkpoint.MethodCallFlags.Length);
        for (var i = 0; i < restoreCount; i++)
            MethodCallFlags[i] = checkpoint.MethodCallFlags[i];
    }

    internal void Rollback(int methodCount, int fieldCount, int typeCount)
    {
        Truncate(Methods, _methodKeys, methodCount);
        if (MethodCallFlags.Count > methodCount)
            MethodCallFlags.RemoveRange(methodCount, MethodCallFlags.Count - methodCount);
        Truncate(Fields, _fieldKeys, fieldCount);
        if (FieldIsStatic.Count > fieldCount)
            FieldIsStatic.RemoveRange(fieldCount, FieldIsStatic.Count - fieldCount);
        Truncate(Types, _typeKeys, typeCount);
    }

    private static ushort Add<T>(
        List<T> list,
        Dictionary<string, ushort> keys,
        T item,
        MDToken token,
        string scopeName,
        string fullName)
    {
        if (token.Rid != 0 && keys.TryGetValue(TokenKey(token), out var id))
            return id;
        var nameKey = NameKey(scopeName, fullName);
        if (keys.TryGetValue(nameKey, out id))
            return id;
        if (list.Count > ushort.MaxValue)
            throw new VmMemberTableOverflowException();

        id = (ushort)list.Count;
        list.Add(item);
        if (token.Rid != 0)
            keys[TokenKey(token)] = id;
        keys[nameKey] = id;
        return id;
    }

    private static void Truncate<T>(List<T> list, Dictionary<string, ushort> keys, int count)
    {
        if (list.Count > count)
            list.RemoveRange(count, list.Count - count);

        if (keys.Count == 0)
            return;

        var stale = new List<string>();
        foreach (var pair in keys)
        {
            if (pair.Value >= count)
                stale.Add(pair.Key);
        }

        foreach (var key in stale)
            keys.Remove(key);
    }

    private static string TokenKey(MDToken token) => "t:" + token.Raw.ToString("X8");

    private static string NameKey(string scopeName, string fullName) => "n:" + scopeName + "|" + fullName;

    private static string ScopeKey(ITypeDefOrRef? type)
    {
        if (type is null)
            return string.Empty;

        if (type.Scope is AssemblyRef assemblyRef && !UTF8String.IsNullOrEmpty(assemblyRef.Name))
            return assemblyRef.FullName;

        var defined = type.DefinitionAssembly;
        if (defined is not null && !UTF8String.IsNullOrEmpty(defined.Name))
            return defined.FullName;

        if (type.Scope is ModuleRef moduleRef)
            return "module:" + moduleRef.Name;

        return type.Scope?.ToString() ?? string.Empty;
    }
}

/// <summary>
/// The u16 member index cannot address another entry. <see cref="VmEncoder.TryEncode"/> turns this
/// into a skipped method instead of letting it fail the whole pass.
/// </summary>
public sealed class VmMemberTableOverflowException : InvalidOperationException
{
    public VmMemberTableOverflowException()
        : base("VM member table exceeds 65535 entries.")
    {
    }
}
