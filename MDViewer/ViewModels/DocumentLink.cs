namespace MDViewer.ViewModels;

/// <summary>
/// A relative link of a document, as the page sends it (the raw href
/// attribute): a path and an optional "#anchor".
/// </summary>
public readonly record struct DocumentLink(string Path, string RawPath, string? Anchor)
{
    /// <summary>
    /// Splits off the anchor and percent-decodes the path, so that
    /// "my%20file.md" (or "&lt;my file.md&gt;", which Markdig encodes) names the
    /// file "my file.md". <see cref="RawPath"/> keeps the undecoded text for a
    /// file whose name really contains "%20". Invalid escapes ("100%.md") are
    /// kept as they are.
    /// The anchor is left undecoded on purpose: it is placed into a script by
    /// the host, and decoding it waits for the escaping fix (see docs/estado-atual.md).
    /// </summary>
    public static DocumentLink Parse(string href)
    {
        string? anchor = null;
        var hashIndex = href.IndexOf('#');
        if (hashIndex >= 0)
        {
            anchor = href[(hashIndex + 1)..];
            href = href[..hashIndex];
        }

        return new DocumentLink(
            Uri.UnescapeDataString(href),
            href,
            string.IsNullOrEmpty(anchor) ? null : anchor);
    }
}
