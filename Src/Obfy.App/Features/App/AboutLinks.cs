namespace Obfy.App.Features.App;

/// <summary>
/// The only external addresses the page can make the host open from the About panel. The page sends a link id; the
/// address is built here from constants, so the page never names a URL. To change the links, edit <see cref="Links"/> only.
/// </summary>
public static class AboutLinks
{
    /// <summary>Link id the page may send, mapped to the absolute <c>https</c> address it opens.</summary>
    public static readonly IReadOnlyDictionary<string, string> Links = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["repository"] = "https://github.com/mortenbrudvik/Obfy",
        ["issues"] = "https://github.com/mortenbrudvik/Obfy/issues",
        ["homepage"] = "https://brudvik.com",
    };

    /// <summary>The address for <paramref name="linkId"/> when it is in <see cref="Links"/>, else <c>null</c>.</summary>
    public static Uri? Resolve(string? linkId) =>
        linkId is not null && Links.TryGetValue(linkId, out var url) ? new Uri(url) : null;
}
