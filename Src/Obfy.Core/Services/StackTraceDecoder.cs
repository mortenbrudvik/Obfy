using System.Globalization;
using System.Reflection.Metadata;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Obfy.Core.Models;

namespace Obfy.Core.Services;

/// <summary>
/// Default implementation of <see cref="IStackTraceDecoder"/>.
/// Reverses Obfy symbol maps (<c>Namespace:</c>, <c>Type:</c>, <c>Method:</c>, <c>Property:</c>, <c>Event:</c>)
/// including nested types, generic arities, <c>overloadInduction</c> signature disambiguation, compiler-generated
/// <c>async</c>/iterator state machines, renamed exception headers, and optional Portable PDB IL-offset line lookup.
/// </summary>
public sealed class StackTraceDecoder : IStackTraceDecoder
{
    private static readonly Regex FrameRegex = new(
        @"^(?<indent>\s*)(?<keyword>(?:at|ved|bei|à|en|в)\s+)(?<member>.+?)\((?<params>[^)]*)\)(?<tail>.*)$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(2));

    private static readonly Regex ExceptionHeaderRegex = new(
        @"^(?<prefix>(?:\s*--->\s*|\s*Unhandled exception\.\s*|\s*))(?<type>[A-Za-z0-9_`+.$<>]+(?:\[[^\]]+\])?)(?<rest>:\s*.*|$)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(2));

    private static readonly Regex IlOffsetRegex = new(
        @"\b(?:IL_|offset\s+0x)(?<hex>[0-9A-Fa-f]+)\b",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(1));

    private static readonly Dictionary<string, string> PrimitiveAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["void"] = "System.Void",
        ["bool"] = "System.Boolean",
        ["boolean"] = "System.Boolean",
        ["byte"] = "System.Byte",
        ["sbyte"] = "System.SByte",
        ["char"] = "System.Char",
        ["short"] = "System.Int16",
        ["int16"] = "System.Int16",
        ["ushort"] = "System.UInt16",
        ["uint16"] = "System.UInt16",
        ["int"] = "System.Int32",
        ["int32"] = "System.Int32",
        ["uint"] = "System.UInt32",
        ["uint32"] = "System.UInt32",
        ["long"] = "System.Int64",
        ["int64"] = "System.Int64",
        ["ulong"] = "System.UInt64",
        ["uint64"] = "System.UInt64",
        ["float"] = "System.Single",
        ["single"] = "System.Single",
        ["double"] = "System.Double",
        ["decimal"] = "System.Decimal",
        ["string"] = "System.String",
        ["object"] = "System.Object",
        ["nint"] = "System.IntPtr",
        ["intptr"] = "System.IntPtr",
        ["nuint"] = "System.UIntPtr",
        ["uintptr"] = "System.UIntPtr"
    };

    /// <inheritdoc/>
    public async Task<Dictionary<string, string>> LoadSymbolMapsAsync(
        IEnumerable<string> mapPaths,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(mapPaths);

        var merged = new Dictionary<string, string>(StringComparer.Ordinal);
        var files = ExpandMapFiles(mapPaths);
        if (files.Count == 0)
            throw new FileNotFoundException("No symbol map files were found at the specified path(s).");

        foreach (var file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!File.Exists(file))
                throw new FileNotFoundException($"Symbol map file not found: {file}", file);

            await using var stream = File.OpenRead(file);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException($"Symbol map file '{file}' must contain a JSON object.");

            var mapElement = doc.RootElement;
            if (TryGetSymbolMapProperty(doc.RootElement, out var embeddedMap))
                mapElement = embeddedMap;

            foreach (var prop in mapElement.EnumerateObject())
            {
                if (prop.Value.ValueKind == JsonValueKind.String)
                {
                    var value = prop.Value.GetString();
                    if (value is not null)
                        merged[prop.Name] = value;
                }
            }
        }

        return merged;
    }

    /// <inheritdoc/>
    public StackTraceDecodeResult Decode(
        string stackTrace,
        IReadOnlyDictionary<string, string> symbolMap,
        IReadOnlyList<string>? pdbPaths = null)
    {
        ArgumentNullException.ThrowIfNull(stackTrace);
        ArgumentNullException.ThrowIfNull(symbolMap);

        var index = ReverseSymbolIndex.Build(symbolMap);
        using var pdbLookup = PdbLineLookup.Load(pdbPaths);

        // Preserve original line endings cleanly while splitting line-by-line.
        var lineEnding = stackTrace.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var rawLines = stackTrace.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');

        var decodedLines = new string[rawLines.Length];
        var frames = new List<DecodedStackFrame>();
        var resolvedCount = 0;
        var ambiguousCount = 0;
        var unmappedCount = 0;

        for (var i = 0; i < rawLines.Length; i++)
        {
            var line = rawLines[i];
            var frameMatch = FrameRegex.Match(line);
            if (frameMatch.Success)
            {
                var frame = DecodeFrameLine(i + 1, line, frameMatch, index, pdbLookup);
                decodedLines[i] = frame.DecodedLine;
                frames.Add(frame);
                switch (frame.Status)
                {
                    case StackFrameMatchKind.Resolved:
                        resolvedCount++;
                        break;
                    case StackFrameMatchKind.Ambiguous:
                        ambiguousCount++;
                        break;
                    default:
                        unmappedCount++;
                        break;
                }
                continue;
            }

            decodedLines[i] = DecodeNonFrameLine(line, index);
        }

        var decodedText = string.Join(lineEnding, decodedLines);
        return new StackTraceDecodeResult(
            DecodedText: decodedText,
            Frames: frames,
            TotalFrames: frames.Count,
            ResolvedFrames: resolvedCount,
            AmbiguousFrames: ambiguousCount,
            UnmappedFrames: unmappedCount);
    }

    private static string DecodeNonFrameLine(string line, ReverseSymbolIndex index)
    {
        if (string.IsNullOrWhiteSpace(line))
            return line;

        var match = ExceptionHeaderRegex.Match(line);
        if (!match.Success)
            return line;

        var typeToken = match.Groups["type"].Value;
        var decodedType = index.DecodeTypeExpression(typeToken, out var changed);
        if (!changed)
            return line;

        return match.Groups["prefix"].Value + decodedType + match.Groups["rest"].Value;
    }

    private static DecodedStackFrame DecodeFrameLine(
        int lineNumber,
        string originalLine,
        Match match,
        ReverseSymbolIndex index,
        PdbLineLookup pdbLookup)
    {
        var indent = match.Groups["indent"].Value;
        var keyword = match.Groups["keyword"].Value;
        var member = match.Groups["member"].Value;
        var rawParams = match.Groups["params"].Value;
        var tail = match.Groups["tail"].Value;

        if (!TrySplitTypeAndMethod(member, out var obfTypeExpr, out var obfMethodName, out var methodGenericSuffix))
        {
            return new DecodedStackFrame(
                lineNumber, originalLine, originalLine, StackFrameMatchKind.Unmapped,
                null, null, null, null, Array.Empty<string>());
        }

        var parsedParams = ParseStackTraceParameters(rawParams);
        var obfTypeBase = StripGenericArguments(obfTypeExpr);
        var decodedTypeExpr = index.DecodeTypeExpression(obfTypeExpr, out var typeChanged);
        var decodedParamsText = DecodeParametersText(parsedParams, index, out var paramsChanged);

        // Try matching renamed methods on the obfuscated type (both '+' and '.' nested forms).
        var methodCandidates = index.FindMethods(obfTypeBase, obfMethodName);
        var status = StackFrameMatchKind.Unmapped;
        var resolvedType = typeChanged ? StripGenericArguments(decodedTypeExpr) : null;
        string? resolvedMethod = null;
        var ambiguousCandidates = Array.Empty<string>();
        var finalMethodName = obfMethodName;
        var finalTypeExpr = decodedTypeExpr;

        if (methodCandidates.Count > 0)
        {
            var exact = FilterByParameters(methodCandidates, parsedParams, index);
            if (exact.Count == 1)
            {
                var chosen = exact[0];
                status = StackFrameMatchKind.Resolved;
                finalMethodName = chosen.OriginalMethodName;
                resolvedMethod = chosen.OriginalMethodName;
                resolvedType ??= chosen.OriginalTypeRuntimeName;
                if (!typeChanged)
                    finalTypeExpr = ReplaceBaseType(obfTypeExpr, chosen.OriginalTypeRuntimeName);
            }
            else if (exact.Count > 1)
            {
                status = StackFrameMatchKind.Ambiguous;
                ambiguousCandidates = exact
                    .Select(c => $"{c.OriginalMethodName}({string.Join(", ", c.OriginalParamShortNames)})")
                    .Distinct(StringComparer.Ordinal)
                    .ToArray();
                resolvedType ??= exact[0].OriginalTypeRuntimeName;
                if (!typeChanged)
                    finalTypeExpr = ReplaceBaseType(obfTypeExpr, exact[0].OriginalTypeRuntimeName);
            }
            else
            {
                // Fallback: match by parameter count.
                var byArity = methodCandidates.Where(c => c.OriginalParamFullNames.Count == parsedParams.Count).ToList();
                var pool = byArity.Count > 0 ? byArity : methodCandidates;
                if (pool.Count == 1)
                {
                    var chosen = pool[0];
                    status = StackFrameMatchKind.Resolved;
                    finalMethodName = chosen.OriginalMethodName;
                    resolvedMethod = chosen.OriginalMethodName;
                    resolvedType ??= chosen.OriginalTypeRuntimeName;
                    if (!typeChanged)
                        finalTypeExpr = ReplaceBaseType(obfTypeExpr, chosen.OriginalTypeRuntimeName);
                }
                else
                {
                    status = StackFrameMatchKind.Ambiguous;
                    ambiguousCandidates = pool
                        .Select(c => $"{c.OriginalMethodName}({string.Join(", ", c.OriginalParamShortNames)})")
                        .Distinct(StringComparer.Ordinal)
                        .ToArray();
                    resolvedType ??= pool[0].OriginalTypeRuntimeName;
                    if (!typeChanged)
                        finalTypeExpr = ReplaceBaseType(obfTypeExpr, pool[0].OriginalTypeRuntimeName);
                }
            }
        }
        else if (typeChanged || paramsChanged)
        {
            status = StackFrameMatchKind.Resolved;
            resolvedMethod = obfMethodName;
        }

        // Optional Portable PDB enrichment when the frame has an IL offset but no file:line yet.
        string? sourceFile = null;
        int? sourceLine = null;
        var finalTail = tail;
        if (pdbLookup.HasEntries &&
            !tail.Contains(":line ", StringComparison.OrdinalIgnoreCase) &&
            TryExtractIlOffset(tail, out var ilOffset))
        {
            // Portable PDB lookup by method token if present in tail (e.g. token 0x06000005), or single-method match.
            if (pdbLookup.TryResolveLocation(tail, ilOffset, out var file, out var line))
            {
                sourceFile = file;
                sourceLine = line;
                finalTail = $"{tail} in {file}:line {line}";
            }
        }

        string decodedLine;
        if (status == StackFrameMatchKind.Unmapped && sourceFile is null)
        {
            decodedLine = originalLine;
        }
        else
        {
            var sb = new StringBuilder(originalLine.Length + 64);
            sb.Append(indent);
            sb.Append(keyword);
            sb.Append(finalTypeExpr);
            sb.Append('.');
            sb.Append(finalMethodName);
            sb.Append(methodGenericSuffix);
            sb.Append('(');
            sb.Append(decodedParamsText);
            sb.Append(')');
            sb.Append(finalTail);
            if (status == StackFrameMatchKind.Ambiguous && ambiguousCandidates.Length > 0)
            {
                sb.Append(" [ambiguous: ");
                sb.Append(string.Join(" | ", ambiguousCandidates));
                sb.Append(']');
            }
            decodedLine = sb.ToString();
        }

        return new DecodedStackFrame(
            LineNumber: lineNumber,
            OriginalLine: originalLine,
            DecodedLine: decodedLine,
            Status: status,
            OriginalType: resolvedType,
            OriginalMethod: resolvedMethod,
            SourceFile: sourceFile,
            SourceLine: sourceLine,
            Candidates: ambiguousCandidates);
    }

    private static List<MethodCandidate> FilterByParameters(
        List<MethodCandidate> candidates,
        List<ParsedParam> frameParams,
        ReverseSymbolIndex index)
    {
        var matches = new List<MethodCandidate>();
        foreach (var candidate in candidates)
        {
            if (candidate.OriginalParamFullNames.Count != frameParams.Count)
                continue;

            var allMatch = true;
            for (var i = 0; i < frameParams.Count; i++)
            {
                if (!ParameterMatches(frameParams[i].TypeName, candidate, i, index))
                {
                    allMatch = false;
                    break;
                }
            }

            if (allMatch)
                matches.Add(candidate);
        }

        return matches;
    }

    private static bool ParameterMatches(
        string frameParamType,
        MethodCandidate candidate,
        int paramIndex,
        ReverseSymbolIndex index)
    {
        var normFrame = NormalizeTypeForComparison(frameParamType);
        var decodedFrame = NormalizeTypeForComparison(index.DecodeTypeExpression(frameParamType, out _));

        var origFull = NormalizeTypeForComparison(candidate.OriginalParamFullNames[paramIndex]);
        var origShort = NormalizeTypeForComparison(candidate.OriginalParamShortNames[paramIndex]);
        var obfFull = NormalizeTypeForComparison(candidate.ObfuscatedParamFullNames[paramIndex]);
        var obfShort = NormalizeTypeForComparison(candidate.ObfuscatedParamShortNames[paramIndex]);

        return normFrame.Equals(origFull, StringComparison.Ordinal) ||
               normFrame.Equals(origShort, StringComparison.Ordinal) ||
               normFrame.Equals(obfFull, StringComparison.Ordinal) ||
               normFrame.Equals(obfShort, StringComparison.Ordinal) ||
               decodedFrame.Equals(origFull, StringComparison.Ordinal) ||
               decodedFrame.Equals(origShort, StringComparison.Ordinal) ||
               SimpleTypeName(decodedFrame).Equals(SimpleTypeName(origFull), StringComparison.Ordinal);
    }

    private static string DecodeParametersText(
        List<ParsedParam> parsedParams,
        ReverseSymbolIndex index,
        out bool anyChanged)
    {
        anyChanged = false;
        if (parsedParams.Count == 0)
            return string.Empty;

        var parts = new string[parsedParams.Count];
        for (var i = 0; i < parsedParams.Count; i++)
        {
            var p = parsedParams[i];
            var decodedType = index.DecodeTypeExpression(p.TypeName, out var changed);
            if (changed)
                anyChanged = true;

            parts[i] = string.IsNullOrEmpty(p.ParamName)
                ? decodedType
                : $"{decodedType} {p.ParamName}";
        }

        return string.Join(", ", parts);
    }

    private static bool TrySplitTypeAndMethod(
        string member,
        out string typeExpr,
        out string methodName,
        out string methodGenericSuffix)
    {
        typeExpr = string.Empty;
        methodName = string.Empty;
        methodGenericSuffix = string.Empty;

        // Peel trailing method generic arguments like Foo[T1,T2] or Foo<T1,T2>.
        var end = member.Length;
        if (end > 2 && (member[end - 1] == ']' || member[end - 1] == '>'))
        {
            var close = member[end - 1];
            var open = close == ']' ? '[' : '<';
            var depth = 0;
            for (var i = end - 1; i >= 0; i--)
            {
                if (member[i] == close) depth++;
                else if (member[i] == open)
                {
                    depth--;
                    if (depth == 0)
                    {
                        methodGenericSuffix = member[i..];
                        end = i;
                        break;
                    }
                }
            }
        }

        // Find the last '.' separating declaring type from method name, ignoring dots inside brackets/angles
        // and preserving .ctor / .cctor.
        var body = member[..end];
        if (body.EndsWith("..ctor", StringComparison.Ordinal) || body.EndsWith("..cctor", StringComparison.Ordinal))
        {
            var ctorDot = body.LastIndexOf("..", StringComparison.Ordinal);
            typeExpr = body[..ctorDot];
            methodName = body[(ctorDot + 1)..];
            return typeExpr.Length > 0;
        }

        var bracketDepth = 0;
        var angleDepth = 0;
        var splitDot = -1;
        for (var i = body.Length - 1; i >= 0; i--)
        {
            var ch = body[i];
            if (ch == ']') bracketDepth++;
            else if (ch == '[') bracketDepth--;
            else if (ch == '>') angleDepth++;
            else if (ch == '<') angleDepth--;
            else if (ch == '.' && bracketDepth == 0 && angleDepth == 0)
            {
                splitDot = i;
                break;
            }
        }

        if (splitDot <= 0 || splitDot >= body.Length - 1)
            return false;

        typeExpr = body[..splitDot];
        methodName = body[(splitDot + 1)..];
        return true;
    }

    private static List<ParsedParam> ParseStackTraceParameters(string rawParams)
    {
        var result = new List<ParsedParam>();
        if (string.IsNullOrWhiteSpace(rawParams))
            return result;

        foreach (var segment in SplitTopLevel(rawParams, ','))
        {
            var trimmed = segment.Trim();
            if (trimmed.Length == 0)
                continue;

            // Stack traces typically print "TypeName paramName" or "TypeName& paramName" or just "TypeName".
            // Split on the last space outside generic brackets/angles.
            var lastSpace = FindLastTopLevelSpace(trimmed);
            if (lastSpace > 0)
            {
                var left = trimmed[..lastSpace].Trim();
                var right = trimmed[(lastSpace + 1)..].Trim();
                // Handle "ByRef" or "ref"/"out"/"in" modifiers cleanly.
                if (left is "ref" or "out" or "in")
                {
                    result.Add(new ParsedParam(right + "&", string.Empty));
                }
                else
                {
                    result.Add(new ParsedParam(left, right));
                }
            }
            else
            {
                result.Add(new ParsedParam(trimmed, string.Empty));
            }
        }

        return result;
    }

    private static int FindLastTopLevelSpace(string text)
    {
        var bracketDepth = 0;
        var angleDepth = 0;
        for (var i = text.Length - 1; i >= 0; i--)
        {
            var ch = text[i];
            if (ch == ']') bracketDepth++;
            else if (ch == '[') bracketDepth--;
            else if (ch == '>') angleDepth++;
            else if (ch == '<') angleDepth--;
            else if (ch == ' ' && bracketDepth == 0 && angleDepth == 0)
                return i;
        }
        return -1;
    }

    private static List<string> SplitTopLevel(string text, char separator)
    {
        var parts = new List<string>();
        var bracketDepth = 0;
        var angleDepth = 0;
        var parenDepth = 0;
        var start = 0;

        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (ch == '[') bracketDepth++;
            else if (ch == ']') bracketDepth = Math.Max(0, bracketDepth - 1);
            else if (ch == '<') angleDepth++;
            else if (ch == '>') angleDepth = Math.Max(0, angleDepth - 1);
            else if (ch == '(') parenDepth++;
            else if (ch == ')') parenDepth = Math.Max(0, parenDepth - 1);
            else if (ch == separator && bracketDepth == 0 && angleDepth == 0 && parenDepth == 0)
            {
                parts.Add(text[start..i]);
                start = i + 1;
            }
        }

        if (start <= text.Length)
            parts.Add(text[start..]);

        return parts;
    }

    private static string StripGenericArguments(string typeExpr)
    {
        var sb = new StringBuilder(typeExpr.Length);
        var bracketDepth = 0;
        var angleDepth = 0;
        for (var i = 0; i < typeExpr.Length; i++)
        {
            var ch = typeExpr[i];
            if (ch == '[')
            {
                // Preserve array brackets [] / [,]
                if (i + 1 < typeExpr.Length && (typeExpr[i + 1] == ']' || typeExpr[i + 1] == ','))
                {
                    sb.Append(ch);
                    continue;
                }
                bracketDepth++;
                continue;
            }
            if (ch == ']' && bracketDepth > 0)
            {
                bracketDepth--;
                continue;
            }
            // Preserve compiler-generated angle names like <DoAsync>d__4 when not followed by generic closing at end.
            if (ch == '<' && i > 0 && typeExpr[i - 1] != '+' && typeExpr[i - 1] != '.' && typeExpr[i - 1] != '/')
            {
                angleDepth++;
                continue;
            }
            if (ch == '>' && angleDepth > 0)
            {
                angleDepth--;
                continue;
            }

            if (bracketDepth == 0 && angleDepth == 0)
                sb.Append(ch);
        }

        return sb.ToString();
    }

    private static string ReplaceBaseType(string originalExpr, string newBaseType)
    {
        var genIdx = FindGenericArgStart(originalExpr);
        return genIdx >= 0 ? newBaseType + originalExpr[genIdx..] : newBaseType;
    }

    private static int FindGenericArgStart(string expr)
    {
        for (var i = 0; i < expr.Length; i++)
        {
            if (expr[i] == '[' && i + 1 < expr.Length && expr[i + 1] != ']' && expr[i + 1] != ',')
                return i;
        }
        return -1;
    }

    private static string NormalizeTypeForComparison(string typeName)
    {
        var t = typeName.Trim();
        var suffix = new StringBuilder();
        while (t.EndsWith("&", StringComparison.Ordinal) ||
               t.EndsWith("*", StringComparison.Ordinal) ||
               t.EndsWith("[]", StringComparison.Ordinal))
        {
            if (t.EndsWith("[]", StringComparison.Ordinal))
            {
                suffix.Insert(0, "[]");
                t = t[..^2].TrimEnd();
            }
            else
            {
                suffix.Insert(0, t[^1]);
                t = t[..^1].TrimEnd();
            }
        }

        if (t.EndsWith(" ByRef", StringComparison.OrdinalIgnoreCase))
        {
            suffix.Insert(0, '&');
            t = t[..^6].TrimEnd();
        }

        t = StripGenericArguments(t).Replace('/', '+');
        if (PrimitiveAliases.TryGetValue(t, out var canonical))
            t = canonical;

        return t + suffix;
    }

    private static string SimpleTypeName(string typeName)
    {
        var t = NormalizeTypeForComparison(typeName);
        var suffixIdx = t.IndexOfAny(['[', '&', '*']);
        var core = suffixIdx >= 0 ? t[..suffixIdx] : t;
        var tail = suffixIdx >= 0 ? t[suffixIdx..] : string.Empty;

        var sep = Math.Max(core.LastIndexOf('.'), core.LastIndexOf('+'));
        var simple = sep >= 0 ? core[(sep + 1)..] : core;
        if (PrimitiveAliases.TryGetValue(simple, out var canonical))
        {
            var cSep = canonical.LastIndexOf('.');
            simple = cSep >= 0 ? canonical[(cSep + 1)..] : canonical;
        }
        return simple + tail;
    }

    private static bool TryExtractIlOffset(string tail, out int ilOffset)
    {
        ilOffset = 0;
        var m = IlOffsetRegex.Match(tail);
        return m.Success && int.TryParse(m.Groups["hex"].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ilOffset);
    }

    private static List<string> ExpandMapFiles(IEnumerable<string> paths)
    {
        var files = new List<string>();
        foreach (var path in paths)
        {
            if (string.IsNullOrWhiteSpace(path))
                continue;

            if (Directory.Exists(path))
            {
                files.AddRange(Directory.EnumerateFiles(path, "*.json", SearchOption.TopDirectoryOnly)
                    .OrderBy(static f => f, StringComparer.OrdinalIgnoreCase));
            }
            else
            {
                files.Add(path);
            }
        }
        return files;
    }

    private static bool TryGetSymbolMapProperty(JsonElement root, out JsonElement symbolMap)
    {
        foreach (var prop in root.EnumerateObject())
        {
            if (prop.Name.Equals("symbolMap", StringComparison.OrdinalIgnoreCase) &&
                prop.Value.ValueKind == JsonValueKind.Object)
            {
                symbolMap = prop.Value;
                return true;
            }
        }

        symbolMap = default;
        return false;
    }

    private readonly record struct ParsedParam(string TypeName, string ParamName);

    private sealed record MethodCandidate(
        string OriginalTypeRuntimeName,
        string OriginalMethodName,
        IReadOnlyList<string> OriginalParamFullNames,
        IReadOnlyList<string> OriginalParamShortNames,
        IReadOnlyList<string> ObfuscatedParamFullNames,
        IReadOnlyList<string> ObfuscatedParamShortNames);

    private sealed class ReverseSymbolIndex
    {
        private readonly Dictionary<string, string> _obfTypeToOrig = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _obfSimpleTypeToOrig = new(StringComparer.Ordinal);
        private readonly HashSet<string> _ambiguousSimpleTypes = new(StringComparer.Ordinal);
        private readonly Dictionary<(string ObfType, string ObfMethod), List<MethodCandidate>> _reverseMethods = new();

        public static ReverseSymbolIndex Build(IReadOnlyDictionary<string, string> symbolMap)
        {
            var idx = new ReverseSymbolIndex();
            var nsForward = new Dictionary<string, string>(StringComparer.Ordinal);
            var nsByModule = new Dictionary<(string Module, string Name), string>();
            var typeSimpleForward = new Dictionary<string, string>(StringComparer.Ordinal);
            var typeEntries = new List<(string? Module, string OrigType, string ObfSimple)>();
            var typeByModule = new Dictionary<(string Module, string OrigType), string>();

            foreach (var (key, value) in symbolMap)
            {
                if (key.StartsWith("Namespace:", StringComparison.Ordinal))
                {
                    var nsBody = Utilities.SymbolMapMerger.StripModulePrefix(key["Namespace:".Length..], out var mod);
                    if (mod is not null)
                        nsByModule[(mod, nsBody)] = value;
                    nsForward[nsBody] = value;
                }
                else if (key.StartsWith("Type:", StringComparison.Ordinal))
                {
                    var typeBody = Utilities.SymbolMapMerger.StripModulePrefix(key["Type:".Length..], out var mod);
                    if (mod is not null)
                        typeByModule[(mod, typeBody)] = value;
                    typeSimpleForward[typeBody] = value;
                    typeEntries.Add((mod, typeBody, value));
                }
            }

            // Compute obfuscated CLR runtime full name for every renamed type (respecting optional module scope).
            var origTypeToObfRuntime = new Dictionary<(string? Module, string OrigType), string>();
            string ComputeObfTypeRuntimeNameFor(string origDnlibFullName, string? moduleLabel)
            {
                var cacheKey = (moduleLabel, origDnlibFullName);
                if (origTypeToObfRuntime.TryGetValue(cacheKey, out var cached))
                    return cached;

                bool TryLookupType(string fullName, out string obf)
                {
                    if (moduleLabel is not null && typeByModule.TryGetValue((moduleLabel, fullName), out obf!))
                        return true;
                    return typeSimpleForward.TryGetValue(fullName, out obf!);
                }

                bool TryLookupNs(string ns, out string obf)
                {
                    if (moduleLabel is not null && nsByModule.TryGetValue((moduleLabel, ns), out obf!))
                        return true;
                    return nsForward.TryGetValue(ns, out obf!);
                }

                // Nested type: Outer/Inner
                var slash = origDnlibFullName.LastIndexOf('/');
                string obfRuntime;
                if (slash > 0)
                {
                    var parentOrig = origDnlibFullName[..slash];
                    var nestedSimpleOrig = origDnlibFullName[(slash + 1)..];
                    var parentObf = ComputeObfTypeRuntimeNameFor(parentOrig, moduleLabel);
                    var nestedObf = TryLookupType(origDnlibFullName, out var renamedNested)
                        ? renamedNested
                        : nestedSimpleOrig;
                    obfRuntime = parentObf + "+" + nestedObf;
                }
                else
                {
                    var dot = origDnlibFullName.LastIndexOf('.');
                    var origNs = dot > 0 ? origDnlibFullName[..dot] : string.Empty;
                    var origSimple = dot > 0 ? origDnlibFullName[(dot + 1)..] : origDnlibFullName;
                    var obfNs = !string.IsNullOrEmpty(origNs) && TryLookupNs(origNs, out var renamedNs)
                        ? renamedNs
                        : origNs;
                    var obfSimple = TryLookupType(origDnlibFullName, out var renamedType)
                        ? renamedType
                        : origSimple;
                    obfRuntime = string.IsNullOrEmpty(obfNs) ? obfSimple : $"{obfNs}.{obfSimple}";
                }

                origTypeToObfRuntime[cacheKey] = obfRuntime;
                return obfRuntime;
            }

            string ComputeObfTypeRuntimeName(string origDnlibFullName) =>
                ComputeObfTypeRuntimeNameFor(origDnlibFullName, null);

            foreach (var (moduleLabel, origDnlibType, _) in typeEntries)
            {
                var obfRuntime = ComputeObfTypeRuntimeNameFor(origDnlibType, moduleLabel);
                var origRuntime = origDnlibType.Replace('/', '+');
                idx._obfTypeToOrig[obfRuntime] = origRuntime;
                // Also index dot-separated nested form (some tools/frameworks format nested types with '.')
                if (obfRuntime.Contains('+', StringComparison.Ordinal))
                    idx._obfTypeToOrig.TryAdd(obfRuntime.Replace('+', '.'), origRuntime);

                // Track unambiguous simple obfuscated names (for stack trace parameter types printed without namespace).
                var obfSimple = SimpleTypeName(obfRuntime);
                var origSimple = SimpleTypeName(origRuntime);
                if (!idx._ambiguousSimpleTypes.Contains(obfSimple))
                {
                    if (idx._obfSimpleTypeToOrig.TryGetValue(obfSimple, out var existing) &&
                        !existing.Equals(origSimple, StringComparison.Ordinal))
                    {
                        idx._obfSimpleTypeToOrig.Remove(obfSimple);
                        idx._ambiguousSimpleTypes.Add(obfSimple);
                    }
                    else
                    {
                        idx._obfSimpleTypeToOrig[obfSimple] = origSimple;
                    }
                }
            }

            // Parse methods, plus synthesize get_/set_ and add_/remove_ accessors from Property:/Event: entries.
            var parsedKeys = SymbolMapKey.ParseAll(symbolMap.Keys);
            var seenMethodEntries = new HashSet<(string, string, string)>(
                EqualityComparer<(string, string, string)>.Default);

            foreach (var entry in parsedKeys)
            {
                if (!symbolMap.TryGetValue(entry.Key, out var obfName) || string.IsNullOrEmpty(entry.TypeFullName))
                    continue;

                var colon = entry.Key.IndexOf(':');
                var rawKeyBody = colon > 0 && colon < entry.Key.Length - 1 ? entry.Key[(colon + 1)..] : string.Empty;
                Utilities.SymbolMapMerger.StripModulePrefix(rawKeyBody, out var entryModule);

                var obfTypeRuntime = ComputeObfTypeRuntimeNameFor(entry.TypeFullName, entryModule);
                var origTypeRuntime = entry.TypeFullName.Replace('/', '+');

                if (entry.Kind == SymbolMapKey.MethodKind)
                {
                    ParseMethodDisplay(entry.DisplayName, out var origMethodName, out var origParams);
                    var obfParamFull = origParams.Select(p => MapOrigParamToObf(p, ComputeObfTypeRuntimeName, typeSimpleForward, nsForward)).ToList();
                    var obfParamShort = obfParamFull.Select(SimpleTypeName).ToList();
                    var origParamShort = origParams.Select(SimpleTypeName).ToList();

                    var candidate = new MethodCandidate(
                        origTypeRuntime,
                        origMethodName,
                        origParams,
                        origParamShort,
                        obfParamFull,
                        obfParamShort);

                    idx.AddMethod(obfTypeRuntime, obfName, candidate);
                    seenMethodEntries.Add((obfTypeRuntime, obfName, string.Join(",", origParams)));
                }
                else if (entry.Kind == SymbolMapKey.PropertyKind)
                {
                    var getObf = "get_" + obfName;
                    var getOrig = "get_" + entry.DisplayName;
                    if (seenMethodEntries.Add((obfTypeRuntime, getObf, string.Empty)))
                    {
                        idx.AddMethod(obfTypeRuntime, getObf, new MethodCandidate(
                            origTypeRuntime, getOrig,
                            Array.Empty<string>(), Array.Empty<string>(),
                            Array.Empty<string>(), Array.Empty<string>()));
                    }

                    var setObf = "set_" + obfName;
                    var setOrig = "set_" + entry.DisplayName;
                    if (seenMethodEntries.Add((obfTypeRuntime, setObf, "*")))
                    {
                        idx.AddMethod(obfTypeRuntime, setObf, new MethodCandidate(
                            origTypeRuntime, setOrig,
                            ["System.Object"], ["Object"],
                            ["System.Object"], ["Object"]));
                    }
                }
                else if (entry.Kind == SymbolMapKey.EventKind)
                {
                    foreach (var prefix in new[] { "add_", "remove_" })
                    {
                        var accObf = prefix + obfName;
                        var accOrig = prefix + entry.DisplayName;
                        if (seenMethodEntries.Add((obfTypeRuntime, accObf, "*")))
                        {
                            idx.AddMethod(obfTypeRuntime, accObf, new MethodCandidate(
                                origTypeRuntime, accOrig,
                                ["System.Delegate"], ["Delegate"],
                                ["System.Delegate"], ["Delegate"]));
                        }
                    }
                }
            }

            return idx;
        }

        private void AddMethod(string obfTypeRuntime, string obfMethodName, MethodCandidate candidate)
        {
            void Insert(string typeKey)
            {
                var k = (typeKey, obfMethodName);
                if (!_reverseMethods.TryGetValue(k, out var list))
                {
                    list = new List<MethodCandidate>();
                    _reverseMethods[k] = list;
                }
                list.Add(candidate);
            }

            Insert(obfTypeRuntime);
            if (obfTypeRuntime.Contains('+', StringComparison.Ordinal))
                Insert(obfTypeRuntime.Replace('+', '.'));
        }

        public List<MethodCandidate> FindMethods(string obfTypeBase, string obfMethodName)
        {
            if (_reverseMethods.TryGetValue((obfTypeBase, obfMethodName), out var direct))
                return direct;

            var normalized = obfTypeBase.Replace('/', '+');
            if (_reverseMethods.TryGetValue((normalized, obfMethodName), out var plus))
                return plus;

            // Strip generic arity mismatch fallback if needed (e.g. Type`1 vs Type).
            var tick = normalized.IndexOf('`');
            if (tick > 0 && _reverseMethods.TryGetValue((normalized[..tick], obfMethodName), out var noTick))
                return noTick;

            return [];
        }

        public string DecodeTypeExpression(string expr, out bool changed)
        {
            changed = false;
            if (string.IsNullOrWhiteSpace(expr))
                return expr;

            var trimmed = expr.Trim();
            var suffix = new StringBuilder();
            while (trimmed.EndsWith("&", StringComparison.Ordinal) ||
                   trimmed.EndsWith("*", StringComparison.Ordinal) ||
                   trimmed.EndsWith("[]", StringComparison.Ordinal))
            {
                if (trimmed.EndsWith("[]", StringComparison.Ordinal))
                {
                    suffix.Insert(0, "[]");
                    trimmed = trimmed[..^2];
                }
                else
                {
                    suffix.Insert(0, trimmed[^1]);
                    trimmed = trimmed[..^1];
                }
            }

            // Handle generic arguments like Outer`1[Arg1,Arg2]
            var genStart = FindGenericArgStart(trimmed);
            string basePart;
            string decodedGenPart = string.Empty;
            if (genStart >= 0 && trimmed[^1] == ']')
            {
                basePart = trimmed[..genStart];
                var inner = trimmed[(genStart + 1)..^1];
                var argStrings = SplitTopLevel(inner, ',');
                var decodedArgs = new string[argStrings.Count];
                for (var i = 0; i < argStrings.Count; i++)
                {
                    decodedArgs[i] = DecodeTypeExpression(argStrings[i], out var argChanged);
                    if (argChanged)
                        changed = true;
                }
                decodedGenPart = "[" + string.Join(",", decodedArgs) + "]";
            }
            else
            {
                basePart = trimmed;
            }

            var lookupKey = basePart.Replace('/', '+');
            if (_obfTypeToOrig.TryGetValue(lookupKey, out var origFull))
            {
                changed = true;
                return origFull + decodedGenPart + suffix;
            }

            // Check unambiguous simple type name (common in CLR stack trace parameter lists like "(a x, b y)").
            if (!lookupKey.Contains('.', StringComparison.Ordinal) &&
                !lookupKey.Contains('+', StringComparison.Ordinal) &&
                _obfSimpleTypeToOrig.TryGetValue(lookupKey, out var origSimple))
            {
                changed = true;
                return origSimple + decodedGenPart + suffix;
            }

            return basePart + decodedGenPart + suffix;
        }

        private static void ParseMethodDisplay(string displayName, out string methodName, out List<string> paramTypes)
        {
            paramTypes = new List<string>();
            var firstParen = displayName.IndexOf('(');
            if (firstParen < 0)
            {
                methodName = displayName;
                return;
            }

            methodName = displayName[..firstParen];
            // displayName looks like: Name(System.Int32 (System.String,System.Int32))
            var sig = displayName[(firstParen + 1)..];
            if (sig.EndsWith(')'))
                sig = sig[..^1];

            var innerOpen = sig.IndexOf('(');
            var innerClose = sig.LastIndexOf(')');
            if (innerOpen < 0 || innerClose <= innerOpen)
                return;

            var paramSection = sig[(innerOpen + 1)..innerClose];
            if (string.IsNullOrWhiteSpace(paramSection))
                return;

            foreach (var p in SplitTopLevel(paramSection, ','))
            {
                var pt = p.Trim();
                if (pt.Length > 0)
                    paramTypes.Add(pt);
            }
        }

        private static string MapOrigParamToObf(
            string origParam,
            Func<string, string> computeObfType,
            IReadOnlyDictionary<string, string> typeForward,
            IReadOnlyDictionary<string, string> nsForward)
        {
            var trimmed = origParam.Trim();
            var suffix = new StringBuilder();
            while (trimmed.EndsWith("&", StringComparison.Ordinal) ||
                   trimmed.EndsWith("*", StringComparison.Ordinal) ||
                   trimmed.EndsWith("[]", StringComparison.Ordinal))
            {
                if (trimmed.EndsWith("[]", StringComparison.Ordinal))
                {
                    suffix.Insert(0, "[]");
                    trimmed = trimmed[..^2];
                }
                else
                {
                    suffix.Insert(0, trimmed[^1]);
                    trimmed = trimmed[..^1];
                }
            }

            var dnlibKey = trimmed.Replace('+', '/');
            if (typeForward.ContainsKey(dnlibKey))
                return computeObfType(dnlibKey) + suffix;

            var dot = dnlibKey.LastIndexOf('.');
            if (dot > 0)
            {
                var ns = dnlibKey[..dot];
                if (nsForward.TryGetValue(ns, out var obfNs))
                    return (string.IsNullOrEmpty(obfNs) ? dnlibKey[(dot + 1)..] : $"{obfNs}.{dnlibKey[(dot + 1)..]}") + suffix;
            }

            return origParam;
        }
    }

    /// <summary>
    /// Reads Portable PDB sequence points via <see cref="MetadataReaderProvider"/> to enrich IL-offset stack frames
    /// with original source file and line numbers when private PDBs are provided.
    /// </summary>
    private sealed class PdbLineLookup : IDisposable
    {
        private static readonly Regex MethodTokenRegex = new(
            @"\b0x(?<tok>06[0-9A-Fa-f]{6})\b",
            RegexOptions.Compiled | RegexOptions.CultureInvariant,
            TimeSpan.FromSeconds(1));

        private readonly List<MetadataReaderProvider> _providers = new();
        private readonly Dictionary<int, List<(int IlOffset, string Document, int Line)>> _byMethodRow = new();

        public bool HasEntries => _byMethodRow.Count > 0;

        public static PdbLineLookup Load(IReadOnlyList<string>? pdbPaths)
        {
            var lookup = new PdbLineLookup();
            if (pdbPaths is null || pdbPaths.Count == 0)
                return lookup;

            foreach (var path in pdbPaths)
            {
                if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                    continue;

                var bytes = File.ReadAllBytes(path);
                var provider = MetadataReaderProvider.FromPortablePdbImage(
                    System.Collections.Immutable.ImmutableArray.Create(bytes));
                lookup._providers.Add(provider);
                var reader = provider.GetMetadataReader();

                var row = 0;
                foreach (var handle in reader.MethodDebugInformation)
                {
                    row++;
                    var info = reader.GetMethodDebugInformation(handle);
                    if (info.SequencePointsBlob.IsNil)
                        continue;

                    var points = new List<(int IlOffset, string Document, int Line)>();
                    foreach (var sp in info.GetSequencePoints())
                    {
                        if (sp.IsHidden)
                            continue;
                        var doc = reader.GetDocument(sp.Document);
                        var docName = reader.GetString(doc.Name);
                        points.Add((sp.Offset, docName, sp.StartLine));
                    }

                    if (points.Count > 0)
                    {
                        points.Sort(static (a, b) => a.IlOffset.CompareTo(b.IlOffset));
                        lookup._byMethodRow[row] = points;
                    }
                }
            }

            return lookup;
        }

        public bool TryResolveLocation(string tail, int ilOffset, out string file, out int line)
        {
            file = string.Empty;
            line = 0;

            var tokMatch = MethodTokenRegex.Match(tail);
            if (!tokMatch.Success ||
                !int.TryParse(tokMatch.Groups["tok"].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var token))
            {
                return false;
            }

            var row = token & 0x00FFFFFF;
            if (!_byMethodRow.TryGetValue(row, out var points) || points.Count == 0)
                return false;

            (int IlOffset, string Document, int Line)? best = null;
            foreach (var pt in points)
            {
                if (pt.IlOffset <= ilOffset)
                    best = pt;
                else
                    break;
            }

            best ??= points[0];
            file = best.Value.Document;
            line = best.Value.Line;
            return true;
        }

        public void Dispose()
        {
            foreach (var p in _providers)
                p.Dispose();
            _providers.Clear();
        }
    }
}
