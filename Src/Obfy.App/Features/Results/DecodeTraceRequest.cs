using Mediator;
using Obfy.App.Sessions;
using Obfy.Core.Services;

namespace Obfy.App.Features.Results;

/// <summary>
/// De-obfuscates a pasted .NET stack trace (<c>results.decodeTrace</c>) using either the current run's in-memory
/// symbol map or an external map JSON file chosen by the user.
/// </summary>
public record DecodeTraceRequest(string StackTrace, string? MapPath = null) : IRequest<DecodeTraceResponse>;

public sealed record DecodeTraceResponse(
    string DecodedText,
    int TotalFrames,
    int ResolvedFrames,
    int AmbiguousFrames,
    int UnmappedFrames,
    string MapSource);

public sealed class DecodeTraceRequestHandler(
    ResultsStore results,
    IStackTraceDecoder decoder) : IRequestHandler<DecodeTraceRequest, DecodeTraceResponse>
{
    public async ValueTask<DecodeTraceResponse> Handle(DecodeTraceRequest request, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.StackTrace))
            throw new ObfyApiException("invalid_input", "Paste a stack trace to decode.");

        IReadOnlyDictionary<string, string> symbolMap;
        string mapSource;

        if (!string.IsNullOrWhiteSpace(request.MapPath))
        {
            var trimmed = request.MapPath.Trim();
            try
            {
                symbolMap = await decoder.LoadSymbolMapsAsync([trimmed], cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is FileNotFoundException or InvalidDataException or IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
            {
                throw new ObfyApiException("map_read_failed", $"Could not read symbol map: {ex.Message}");
            }

            mapSource = Path.GetFileName(trimmed);
        }
        else
        {
            symbolMap = results.GetSymbolMap();
            mapSource = "Current run";
        }

        if (symbolMap.Count == 0)
            throw new ObfyApiException("no_symbol_map", "No symbol map entries are available. Choose a saved symbol map file or run with renaming enabled.");

        var decoded = await Task.Run(
            () => decoder.Decode(request.StackTrace, symbolMap),
            cancellationToken).ConfigureAwait(false);

        return new DecodeTraceResponse(
            decoded.DecodedText,
            decoded.TotalFrames,
            decoded.ResolvedFrames,
            decoded.AmbiguousFrames,
            decoded.UnmappedFrames,
            mapSource);
    }
}
