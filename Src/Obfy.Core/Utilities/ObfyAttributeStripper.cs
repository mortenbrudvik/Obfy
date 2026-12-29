using dnlib.DotNet;

namespace Obfy.Core.Utilities;

/// <summary>
/// Removes <c>Obfy.Attributes.*</c> custom attributes from a module after obfuscation passes complete
/// (unless <c>StripAfterObfuscation = false</c> is explicitly set on an attribute instance), so
/// protected binaries carry zero Obfy markers and do not require <c>Obfy.Attributes.dll</c> at runtime.
/// </summary>
internal static class ObfyAttributeStripper
{
    internal const string AttributesNamespacePrefix = "Obfy.Attributes.";

    public static int Strip(ModuleDef module)
    {
        ArgumentNullException.ThrowIfNull(module);

        var count = 0;
        count += RemoveFrom(module.CustomAttributes);
        count += RemoveFrom(module.Assembly?.CustomAttributes);

        foreach (var type in module.GetTypes())
        {
            count += RemoveFrom(type.CustomAttributes);
            foreach (var gp in type.GenericParameters)
                count += RemoveFrom(gp.CustomAttributes);

            foreach (var method in type.Methods)
            {
                count += RemoveFrom(method.CustomAttributes);
                foreach (var gp in method.GenericParameters)
                    count += RemoveFrom(gp.CustomAttributes);
                foreach (var param in method.ParamDefs)
                {
                    if (param.HasCustomAttributes)
                        count += RemoveFrom(param.CustomAttributes);
                }
            }

            foreach (var field in type.Fields)
                count += RemoveFrom(field.CustomAttributes);
            foreach (var property in type.Properties)
                count += RemoveFrom(property.CustomAttributes);
            foreach (var evt in type.Events)
                count += RemoveFrom(evt.CustomAttributes);
        }

        return count;
    }

    private static int RemoveFrom(CustomAttributeCollection? attributes)
    {
        if (attributes is null || attributes.Count == 0)
            return 0;

        var count = 0;
        for (var i = attributes.Count - 1; i >= 0; i--)
        {
            var attr = attributes[i];
            if (!IsObfyAttribute(attr.TypeFullName))
                continue;

            var stripAfter = true;
            foreach (var named in attr.NamedArguments)
            {
                if (named.IsProperty &&
                    string.Equals(named.Name.String, "StripAfterObfuscation", StringComparison.Ordinal) &&
                    named.Value is bool flag &&
                    !flag)
                {
                    stripAfter = false;
                    break;
                }
            }

            if (!stripAfter)
                continue;

            attributes.RemoveAt(i);
            count++;
        }

        return count;
    }

    internal static bool IsObfyAttribute(string? fullName) =>
        !string.IsNullOrEmpty(fullName) &&
        fullName!.StartsWith(AttributesNamespacePrefix, StringComparison.Ordinal);
}
