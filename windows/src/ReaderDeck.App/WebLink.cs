namespace ReaderDeck.App;

/// <summary>Which addresses in a PDF may be opened, and how they are shown before that.</summary>
public static class WebLink
{
    /// <summary>
    /// The address to open, or null when it is not a web page or an e-mail address. A PDF can name any
    /// protocol a program has registered, or a file on this PC; those are never opened.
    /// </summary>
    public static string? Allowed(string? address)
    {
        var a = (address ?? "").Trim();
        if (a.StartsWith("www.", StringComparison.OrdinalIgnoreCase)) a = "http://" + a;
        if (a.Length > 4000 || a.Any(char.IsControl) || !Uri.TryCreate(a, UriKind.Absolute, out var uri)) return null;
        if (uri.Scheme == Uri.UriSchemeMailto) return uri.AbsoluteUri;
        if ((uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) || uri.Host.Length == 0) return null;
        // xn-- form of the host, so a name with look-alike letters cannot pass for another site
        return new UriBuilder(uri) { Host = uri.IdnHost }.Uri.AbsoluteUri;
    }

    public static bool IsMail(string allowed) => allowed.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase);
}
