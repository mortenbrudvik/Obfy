using System.Text.RegularExpressions;

namespace Obfy.Diagnostics;

/// <summary>
/// Sentry crash-telemetry bridge: de-obfuscates raw stack traces and rewrites Sentry JSON
/// event payloads (<c>module</c>, <c>function</c>, and <c>type</c> fields) in-place.
/// </summary>
public sealed class ObfySentryBridge
{
    private static readonly Regex FrameFunctionRegex = new(
        "\"function\"\\s*:\\s*\"(?<fn>(?:\\\\.|[^\"])*)\"",
        RegexOptions.Compiled);

    private static readonly Regex FrameModuleRegex = new(
        "\"module\"\\s*:\\s*\"(?<mod>(?:\\\\.|[^\"])*)\"",
        RegexOptions.Compiled);

    private static readonly Regex ExceptionTypeRegex = new(
        "\"type\"\\s*:\\s*\"(?<ty>(?:\\\\.|[^\"])*)\"",
        RegexOptions.Compiled);

    private readonly ObfyCrashDeobfuscator _deobfuscator;

    public ObfySentryBridge(ObfyCrashDeobfuscator deobfuscator)
    {
        _deobfuscator = deobfuscator ?? throw new ArgumentNullException(nameof(deobfuscator));
    }

    public ObfyDecodedTraceResult DeobfuscateStackTrace(string stackTrace) =>
        _deobfuscator.DeobfuscateStackTrace(stackTrace);

    /// <summary>
    /// Rewrites obfuscated type, module, and function names inside a Sentry event JSON payload.
    /// </summary>
    public string ProcessEventJson(string sentryEventJson)
    {
        if (string.IsNullOrEmpty(sentryEventJson))
            return sentryEventJson;

        var output = ExceptionTypeRegex.Replace(sentryEventJson, m =>
        {
            var raw = m.Groups["ty"].Value;
            var decoded = _deobfuscator.DecodeTypeName(raw);
            return string.Equals(decoded, raw, StringComparison.Ordinal)
                ? m.Value
                : $"\"type\":\"{EscapeJson(decoded)}\"";
        });

        output = FrameModuleRegex.Replace(output, m =>
        {
            var raw = m.Groups["mod"].Value;
            var decoded = _deobfuscator.DecodeTypeName(raw);
            return string.Equals(decoded, raw, StringComparison.Ordinal)
                ? m.Value
                : $"\"module\":\"{EscapeJson(decoded)}\"";
        });

        output = FrameFunctionRegex.Replace(output, m =>
        {
            var raw = m.Groups["fn"].Value;
            var decoded = _deobfuscator.DecodeQualifiedMethod(raw);
            return string.Equals(decoded, raw, StringComparison.Ordinal)
                ? m.Value
                : $"\"function\":\"{EscapeJson(decoded)}\"";
        });

        return output;
    }

    private static string EscapeJson(string value) =>
        value.Replace("\\", "\\\\").Replace("\"", "\\\"");
}

/// <summary>
/// Azure Application Insights telemetry bridge: enriches exception telemetry property bags
/// with de-obfuscated exception type names and full decoded stack traces.
/// </summary>
public sealed class ObfyAppInsightsBridge
{
    private readonly ObfyCrashDeobfuscator _deobfuscator;

    public ObfyAppInsightsBridge(ObfyCrashDeobfuscator deobfuscator)
    {
        _deobfuscator = deobfuscator ?? throw new ArgumentNullException(nameof(deobfuscator));
    }

    public ObfyDecodedTraceResult EnrichTelemetryProperties(
        Exception exception,
        IDictionary<string, string> properties)
    {
        if (exception is null)
            throw new ArgumentNullException(nameof(exception));
        if (properties is null)
            throw new ArgumentNullException(nameof(properties));

        var result = _deobfuscator.DeobfuscateException(exception);
        var rawType = exception.GetType().FullName ?? exception.GetType().Name;
        properties["obfy.deobfuscated"] = result.FramesDecoded > 0 ? "true" : "false";
        properties["obfy.deobfuscated.type"] = _deobfuscator.DecodeTypeName(rawType);
        properties["obfy.deobfuscated.stack"] = result.DecodedStackTrace;
        properties["obfy.deobfuscated.frames"] = result.FramesDecoded.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (!string.IsNullOrEmpty(_deobfuscator.Map.MapVersion))
            properties["obfy.symbol_map.version"] = _deobfuscator.Map.MapVersion!;
        return result;
    }
}

/// <summary>
/// Datadog APM / Error Tracking bridge: rewrites standard <c>error.type</c> and <c>error.stack</c>
/// attributes using an Obfy symbol map.
/// </summary>
public sealed class ObfyDatadogBridge
{
    private readonly ObfyCrashDeobfuscator _deobfuscator;

    public ObfyDatadogBridge(ObfyCrashDeobfuscator deobfuscator)
    {
        _deobfuscator = deobfuscator ?? throw new ArgumentNullException(nameof(deobfuscator));
    }

    public ObfyDecodedTraceResult EnrichErrorAttributes(
        string rawStackTrace,
        string? rawErrorType,
        IDictionary<string, object?> attributes)
    {
        if (attributes is null)
            throw new ArgumentNullException(nameof(attributes));

        var result = _deobfuscator.DeobfuscateStackTrace(rawStackTrace ?? string.Empty);
        attributes["error.stack"] = result.DecodedStackTrace;
        if (!string.IsNullOrWhiteSpace(rawErrorType))
            attributes["error.type"] = _deobfuscator.DecodeTypeName(rawErrorType!);
        attributes["obfy.deobfuscated"] = result.FramesDecoded > 0;
        attributes["obfy.deobfuscated.frames"] = result.FramesDecoded;
        return result;
    }
}

/// <summary>
/// OpenTelemetry span/activity exception enricher emitting OTel semantic convention tags
/// (<c>exception.type</c>, <c>exception.message</c>, <c>exception.stacktrace</c>, <c>obfy.deobfuscated</c>).
/// </summary>
public sealed class ObfyOpenTelemetryBridge
{
    private readonly ObfyCrashDeobfuscator _deobfuscator;

    public ObfyOpenTelemetryBridge(ObfyCrashDeobfuscator deobfuscator)
    {
        _deobfuscator = deobfuscator ?? throw new ArgumentNullException(nameof(deobfuscator));
    }

    public ObfyDecodedTraceResult EnrichSpan(Exception exception, Action<string, object?> setTag)
    {
        if (exception is null)
            throw new ArgumentNullException(nameof(exception));
        if (setTag is null)
            throw new ArgumentNullException(nameof(setTag));

        var result = _deobfuscator.DeobfuscateException(exception);
        var rawType = exception.GetType().FullName ?? exception.GetType().Name;
        setTag("exception.type", _deobfuscator.DecodeTypeName(rawType));
        setTag("exception.message", exception.Message);
        setTag("exception.stacktrace", result.DecodedStackTrace);
        setTag("obfy.deobfuscated", result.FramesDecoded > 0);
        setTag("obfy.deobfuscated.frames", result.FramesDecoded);
        if (!string.IsNullOrEmpty(_deobfuscator.Map.MapVersion))
            setTag("obfy.symbol_map.version", _deobfuscator.Map.MapVersion!);
        return result;
    }
}
