using System.Text;
using System.Text.RegularExpressions;

namespace Obfy.Diagnostics;

/// <summary>
/// Result of de-obfuscating a stack trace or exception.
/// </summary>
public sealed class ObfyDecodedTraceResult
{
    public string DecodedStackTrace { get; }
    public int FramesDecoded { get; }
    public int TotalFrames { get; }

    public ObfyDecodedTraceResult(string decodedStackTrace, int framesDecoded, int totalFrames)
    {
        DecodedStackTrace = decodedStackTrace;
        FramesDecoded = framesDecoded;
        TotalFrames = totalFrames;
    }
}

/// <summary>
/// Zero-dependency runtime stack-trace and exception de-obfuscator backed by an <see cref="ObfySymbolMap"/>.
/// Designed to plug cleanly into Sentry, Azure Application Insights, Datadog, and OpenTelemetry pipelines.
/// </summary>
public sealed class ObfyCrashDeobfuscator
{
    private static readonly Regex StackFrameRegex = new(
        @"^(?<prefix>\s*at\s+)(?<member>[^\(\r\n]+)(?<args>\([^\r\n]*\))(?<suffix>.*)$",
        RegexOptions.Compiled);

    public ObfySymbolMap Map { get; }

    public ObfyCrashDeobfuscator(ObfySymbolMap map)
    {
        Map = map ?? throw new ArgumentNullException(nameof(map));
    }

    public string DecodeTypeName(string obfuscatedTypeName)
    {
        if (string.IsNullOrWhiteSpace(obfuscatedTypeName))
            return obfuscatedTypeName;

        if (Map.ObfuscatedToOriginalTypes.TryGetValue(obfuscatedTypeName, out var exact))
            return exact;

        var plusNorm = obfuscatedTypeName.Replace('/', '+');
        if (Map.ObfuscatedToOriginalTypes.TryGetValue(plusNorm, out var mappedPlus))
            return mappedPlus;

        return obfuscatedTypeName;
    }

    public string DecodeQualifiedMethod(string obfuscatedQualifiedMember)
    {
        if (string.IsNullOrWhiteSpace(obfuscatedQualifiedMember))
            return obfuscatedQualifiedMember;

        if (Map.ObfuscatedToOriginalMethods.TryGetValue(obfuscatedQualifiedMember, out var candidates) &&
            candidates.Count > 0)
        {
            return candidates.Count == 1
                ? StripSignature(candidates[0])
                : $"{StripSignature(candidates[0])} /* +{candidates.Count - 1} overload(s) */";
        }

        var lastDot = obfuscatedQualifiedMember.LastIndexOf('.');
        if (lastDot > 0)
        {
            var typePart = obfuscatedQualifiedMember.Substring(0, lastDot);
            var methodPart = obfuscatedQualifiedMember.Substring(lastDot + 1);
            var decodedType = DecodeTypeName(typePart);
            if (!string.Equals(decodedType, typePart, StringComparison.Ordinal))
            {
                if (Map.ObfuscatedToOriginalMethods.TryGetValue(methodPart, out var methodCandidates) &&
                    methodCandidates.Count == 1)
                {
                    return $"{decodedType}.{StripSignature(methodCandidates[0])}";
                }

                return $"{decodedType}.{methodPart}";
            }
        }

        return obfuscatedQualifiedMember;
    }

    public ObfyDecodedTraceResult DeobfuscateStackTrace(string stackTrace)
    {
        if (string.IsNullOrEmpty(stackTrace))
            return new ObfyDecodedTraceResult(string.Empty, 0, 0);

        var sb = new StringBuilder(stackTrace.Length + 128);
        var totalFrames = 0;
        var decodedFrames = 0;

        var lines = stackTrace.Replace("\r\n", "\n").Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            if (i > 0)
                sb.AppendLine();

            var line = lines[i];
            var match = StackFrameRegex.Match(line);
            if (!match.Success)
            {
                // Also decode exception header type name: "ObfType: message"
                var colonIdx = line.IndexOf(": ", StringComparison.Ordinal);
                if (colonIdx > 0)
                {
                    var headType = line.Substring(0, colonIdx).Trim();
                    var decodedHead = DecodeTypeName(headType);
                    if (!string.Equals(decodedHead, headType, StringComparison.Ordinal))
                    {
                        sb.Append(decodedHead).Append(line.Substring(colonIdx));
                        continue;
                    }
                }

                sb.Append(line);
                continue;
            }

            totalFrames++;
            var member = match.Groups["member"].Value.Trim();
            var decoded = DecodeQualifiedMethod(member);
            if (!string.Equals(decoded, member, StringComparison.Ordinal))
                decodedFrames++;

            sb.Append(match.Groups["prefix"].Value)
              .Append(decoded)
              .Append(match.Groups["args"].Value)
              .Append(match.Groups["suffix"].Value);
        }

        return new ObfyDecodedTraceResult(sb.ToString(), decodedFrames, totalFrames);
    }

    public ObfyDecodedTraceResult DeobfuscateException(Exception exception)
    {
        if (exception is null)
            throw new ArgumentNullException(nameof(exception));
        return DeobfuscateStackTrace(exception.ToString());
    }

    private static string StripSignature(string value)
    {
        var idx = value.IndexOf('(');
        return idx > 0 ? value.Substring(0, idx) : value;
    }
}
