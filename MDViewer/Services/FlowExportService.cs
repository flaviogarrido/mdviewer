using System.IO;
using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using Markdig;
using Markdig.Renderers;
using Markdig.Renderers.Html;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using MDViewer.Models;
using MDViewer.ViewModels;

namespace MDViewer.Services;

/// <summary>
/// Flow export (feature 018): the Reversa Flow documents in a ZIP, one folder
/// per stage in Flow order, plus an <c>index.html</c> that navigates them
/// offline. The pages are rendered here and embedded in the index, so it
/// works from <c>file:</c> without a server. The opened folder is only read;
/// the one file written is the ZIP the user chose.
/// </summary>
public static class FlowExportService
{
    public const string IndexFile = "index.html";
    public const string DocsFolder = "docs";
    internal const string MermaidEntry = "assets/mermaid.min.js";
    internal const string FilesFolder = "assets/files";
    internal const long MaxAssetBytes = 20 * 1024 * 1024;

    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".gif", ".svg", ".webp", ".bmp", ".ico", ".avif"
    };

    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder().UseAdvancedExtensions().Build();

    #region Plan

    internal enum ExportNodeKind { Stage, PendingStage, Folder, Document }

    /// <summary>A node of the exported tree; <see cref="Document"/> indexes <see cref="ExportPlan.Documents"/>.</summary>
    /// <param name="Number">The stage number of the Flow (1 = Conception); null below the stages.</param>
    internal sealed record ExportNode(
        string Name, ExportNodeKind Kind, string? Description, int? Document, IReadOnlyList<ExportNode> Children,
        int? Number = null);

    /// <param name="ZipPath">Path below <see cref="DocsFolder"/>, with "/" separators.</param>
    /// <param name="Trail">Stage and folder names above the document.</param>
    internal sealed record ExportDocument(
        string SourcePath, string ZipPath, string Name, int Stage, IReadOnlyList<string> Trail);

    internal sealed record ExportPlan(IReadOnlyList<ExportNode> Stages, IReadOnlyList<ExportDocument> Documents);

    /// <summary>
    /// The ZIP layout of the Flow: stage folders "NN-name", then the Flow's
    /// own folders and files. Names are made safe for any file system and
    /// unique (case-insensitive) inside their folder. Documents keep the Flow
    /// order, so previous/next in the index matches the app.
    /// </summary>
    internal static ExportPlan Plan(FolderTree flow)
    {
        var documents = new List<ExportDocument>();
        var stages = new List<ExportNode>();
        var used = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);

        foreach (var stage in flow.Nodes.Where(n => n.IsGroup))
        {
            var name = stage.IsPending && stage.Name.EndsWith(" (pending)", StringComparison.Ordinal)
                ? stage.Name[..^" (pending)".Length]
                : stage.Name;
            var key = stage.FullPath.StartsWith("reversa:flow/", StringComparison.Ordinal)
                ? stage.FullPath["reversa:flow/".Length..]
                : name;
            int? number = Regex.Match(key, @"^\d+") is { Success: true } m ? int.Parse(m.Value, System.Globalization.CultureInfo.InvariantCulture) : null;
            if (stage.IsPending)
            {
                stages.Add(new ExportNode(name, ExportNodeKind.PendingStage, stage.Description, null, Array.Empty<ExportNode>(), number));
                continue;
            }

            var folder = Claim(used, "", SafeSegment(key));
            var children = PlanChildren(stage.Children, folder, new[] { name }, stages.Count, documents, used);
            stages.Add(new ExportNode(name, ExportNodeKind.Stage, stage.Description, null, children, number));
        }

        return new ExportPlan(stages, documents);
    }

    private static List<ExportNode> PlanChildren(
        IEnumerable<FileTreeNode> nodes, string folder, IReadOnlyList<string> trail, int stage,
        List<ExportDocument> documents, Dictionary<string, HashSet<string>> used)
    {
        var result = new List<ExportNode>();
        foreach (var node in nodes)
        {
            if (node.IsDirectory)
            {
                var segment = SafeSegment(Path.GetFileName(Path.TrimEndingDirectorySeparator(node.FullPath)));
                var path = Claim(used, folder, segment);
                var children = PlanChildren(node.Children, path, trail.Append(node.Name).ToList(), stage, documents, used);
                if (children.Count > 0)
                    result.Add(new ExportNode(node.Name, ExportNodeKind.Folder, null, null, children));
            }
            else
            {
                // A display name may carry a folder ("addenda/001-x.md"): it stays a sub folder.
                var parts = node.Name.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(SafeSegment).ToList();
                if (parts.Count == 0) parts.Add(SafeSegment(Path.GetFileName(node.FullPath)));
                var parent = parts.Count == 1 ? folder : $"{folder}/{string.Join("/", parts.Take(parts.Count - 1))}";
                var zipPath = Claim(used, parent, parts[^1]);

                documents.Add(new ExportDocument(node.FullPath, zipPath, node.Name, stage, trail));
                result.Add(new ExportNode(node.Name, ExportNodeKind.Document, null, documents.Count - 1, Array.Empty<ExportNode>()));
            }
        }
        return result;
    }

    /// <summary>A unique name in <paramref name="folder"/> (case-insensitive); returns the full "folder/name" path.</summary>
    private static string Claim(Dictionary<string, HashSet<string>> used, string folder, string name)
    {
        if (!used.TryGetValue(folder, out var names))
            used[folder] = names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var unique = Unique(names, name);
        return folder.Length == 0 ? unique : $"{folder}/{unique}";
    }

    /// <summary>"name.md", then "name-2.md", "name-3.md"… The chosen name is added to <paramref name="used"/>.</summary>
    internal static string Unique(HashSet<string> used, string name)
    {
        if (used.Add(name)) return name;
        var ext = Path.GetExtension(name);
        var stem = name[..^ext.Length];
        for (var i = 2; ; i++)
        {
            var candidate = $"{stem}-{i}{ext}";
            if (used.Add(candidate)) return candidate;
        }
    }

    /// <summary>A file or folder name valid on Windows and inside a ZIP: no separators, reserved characters, trailing dots or spaces.</summary>
    internal static string SafeSegment(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = name.Select(c => invalid.Contains(c) || c is '<' or '>' or ':' or '"' or '/' or '\\' or '|' or '?' or '*' ? '_' : c);
        var safe = new string(chars.ToArray()).Trim().TrimEnd('.', ' ');
        if (safe.Length == 0 || safe is "." or "..") return "_";
        return Regex.IsMatch(safe, @"^(con|prn|aux|nul|com\d|lpt\d)(\..*)?$", RegexOptions.IgnoreCase) ? "_" + safe : safe;
    }

    /// <summary>"&lt;project&gt;-reversa-flow-&lt;yyyy-MM-dd&gt;.zip".</summary>
    public static string DefaultFileName(ReversaProject project, DateTime date) =>
        $"{SafeSegment(ProjectName(project))}-reversa-flow-{date:yyyy-MM-dd}.zip";

    private static string ProjectName(ReversaProject project) =>
        project.Status?.Project is { Length: > 0 } name ? name : Path.GetFileName(project.RootPath);

    #endregion

    #region Export

    public sealed record ExportResult(int Documents, int Files, int Unreadable);

    /// <summary>
    /// Writes the ZIP to <paramref name="zipPath"/> (replaced if it exists).
    /// The ZIP is built in a temporary file next to it and moved into place
    /// at the end, so a failure never leaves a half-written archive.
    /// Runs on a background thread.
    /// </summary>
    public static ExportResult Export(ReversaProject project, string zipPath, DateTimeOffset? now = null)
    {
        var plan = Plan(project.Flow);
        var target = Path.GetFullPath(zipPath);
        var temp = Path.Combine(Path.GetDirectoryName(target)!, $".{Path.GetFileName(target)}.{Guid.NewGuid():N}.tmp");

        try
        {
            ExportResult result;
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write))
            using (var zip = new ZipArchive(stream, ZipArchiveMode.Create))
            {
                result = Write(zip, project, plan, now ?? DateTimeOffset.UtcNow);
            }
            File.Move(temp, target, overwrite: true);
            return result;
        }
        finally
        {
            try { File.Delete(temp); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* best effort */ }
        }
    }

    private static ExportResult Write(ZipArchive zip, ReversaProject project, ExportPlan plan, DateTimeOffset now)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(project.RootPath));
        var byPath = new Dictionary<string, ExportDocument>(StringComparer.OrdinalIgnoreCase);
        foreach (var doc in plan.Documents)
            byPath.TryAdd(Path.GetFullPath(doc.SourcePath), doc);

        var assets = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var assetNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pages = new List<object>();
        var unreadable = 0;

        foreach (var doc in plan.Documents)
        {
            string? html = null, title = null, error = null;
            try
            {
                var bytes = File.ReadAllBytes(doc.SourcePath);
                var entry = zip.CreateEntry($"{DocsFolder}/{doc.ZipPath}", CompressionLevel.Optimal);
                entry.LastWriteTime = File.GetLastWriteTime(doc.SourcePath);
                using (var s = entry.Open()) s.Write(bytes);

                using var reader = new StreamReader(new MemoryStream(bytes), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                var markdown = reader.ReadToEnd();
                (html, title) = Render(markdown, doc.SourcePath, root, byPath, path =>
                {
                    if (assets.TryGetValue(path, out var existing)) return existing;
                    var name = $"{FilesFolder}/{Unique(assetNames, SafeSegment(Path.GetFileName(path)))}";
                    var asset = zip.CreateEntry(name, CompressionLevel.Optimal);
                    using (var input = File.OpenRead(path))
                    using (var output = asset.Open())
                        input.CopyTo(output);
                    assets[path] = name;
                    return name;
                });
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                unreadable++;
                error = ex.Message;
            }

            pages.Add(new
            {
                path = doc.ZipPath,
                name = doc.Name,
                title,
                stage = doc.Stage,
                trail = doc.Trail,
                html,
                error
            });
        }

        using (var mermaid = typeof(FlowExportService).Assembly.GetManifestResourceStream("MDViewer.Assets.mermaid.min.js"))
        {
            if (mermaid != null)
            {
                using var output = zip.CreateEntry(MermaidEntry, CompressionLevel.Optimal).Open();
                mermaid.CopyTo(output);
            }
        }

        var data = new
        {
            project = ProjectName(project),
            version = project.Version,
            exported = now.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture),
            docsFolder = DocsFolder,
            stages = plan.Stages.Select(ToJson).ToList(),
            docs = pages
        };
        var index = zip.CreateEntry(IndexFile, CompressionLevel.Optimal);
        using (var writer = new StreamWriter(index.Open(), new UTF8Encoding(false)))
            writer.Write(BuildIndex(ProjectName(project), data));

        return new ExportResult(plan.Documents.Count, assets.Count, unreadable);
    }

    private static object ToJson(ExportNode node) => node.Kind switch
    {
        ExportNodeKind.Document => new { name = node.Name, doc = node.Document },
        ExportNodeKind.Folder => new { name = node.Name, children = node.Children.Select(ToJson).ToList() },
        _ => (object)new
        {
            name = node.Name,
            number = node.Number,
            pending = node.Kind == ExportNodeKind.PendingStage,
            help = node.Description,
            children = node.Children.Select(ToJson).ToList()
        }
    };

    // Default encoder: '<', '>', '&', quotes and non-ASCII become \uXXXX, so the
    // JSON can never close its <script> element or open a tag.
    private static readonly JsonSerializerOptions JsonOptions = new() { Encoder = JavaScriptEncoder.Default };

    internal static string BuildIndex(string project, object data)
    {
        var template = LoadResource("MDViewer.Assets.flow-export.html");
        var nonce = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(18));
        // Placeholders first, data last: document text that looks like a placeholder is never replaced.
        return template
            .Replace("{{DOC_STYLE}}", DocumentStyle())
            .Replace("{{TITLE}}", WebUtility.HtmlEncode($"{project} · Reversa flow").Replace("{", "&#123;"))
            .Replace("{{NONCE}}", nonce)
            .Replace("{{DATA}}", JsonSerializer.Serialize(data, JsonOptions));
    }

    /// <summary>The viewer's document style (template.html), so pages look the same as in the app.</summary>
    private static string DocumentStyle()
    {
        var template = LoadResource("MDViewer.Assets.template.html");
        var start = template.IndexOf("<style>", StringComparison.Ordinal);
        var end = template.IndexOf("</style>", StringComparison.Ordinal);
        return start >= 0 && end > start ? template[(start + "<style>".Length)..end] : "";
    }

    private static string LoadResource(string name)
    {
        using var stream = typeof(FlowExportService).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"Embedded resource '{name}' not found.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    #endregion

    #region Render

    /// <summary>
    /// The document as HTML with its links rewritten for the index: a link to
    /// another exported document becomes "#/&lt;zip path&gt;[::anchor]", an
    /// image inside the folder is copied by <paramref name="addAsset"/>, and
    /// any other local link is marked as not included. Web and mailto links
    /// open in a new tab; other schemes are dropped. Also returns the first
    /// level-1 heading as the title.
    /// </summary>
    internal static (string Html, string? Title) Render(
        string markdown, string documentPath, string root,
        IReadOnlyDictionary<string, ExportDocument> documents, Func<string, string> addAsset)
    {
        var ast = Markdown.Parse(markdown, Pipeline);
        foreach (var link in ast.Descendants<LinkInline>())
            Rewrite(link, documentPath, root, documents, addAsset);
        foreach (var autolink in ast.Descendants<AutolinkInline>())
        {
            if (!IsWebLink(autolink.Url)) autolink.Url = "#";
            else NewTab(autolink.GetAttributes());
        }

        using var writer = new StringWriter();
        var renderer = new HtmlRenderer(writer);
        Pipeline.Setup(renderer);
        renderer.Render(ast);
        writer.Flush();

        var heading = ast.Descendants<HeadingBlock>().FirstOrDefault(h => h.Level == 1);
        var title = heading?.Inline is { } inline ? PlainText(inline).Trim() : null;
        return (writer.ToString(), string.IsNullOrEmpty(title) ? null : title);
    }

    private static void Rewrite(
        LinkInline link, string documentPath, string root,
        IReadOnlyDictionary<string, ExportDocument> documents, Func<string, string> addAsset)
    {
        var url = link.Url?.Trim();
        if (string.IsNullOrEmpty(url) || url.StartsWith('#')) return;

        if (IsWebLink(url))
        {
            if (!link.IsImage) NewTab(link.GetAttributes());
            return;
        }
        if (Regex.IsMatch(url, @"^[a-zA-Z][a-zA-Z0-9+.-]*:") && !Regex.IsMatch(url, @"^[a-zA-Z]:[\\/]"))
        {
            // javascript:, file:, data:… never leave the page.
            Missing(link, url);
            return;
        }

        var parsed = DocumentLink.Parse(url.Split('?')[0]);
        var resolved = Resolve(parsed.Path, documentPath, root) ?? Resolve(parsed.RawPath, documentPath, root);

        if (resolved != null && documents.TryGetValue(resolved, out var target))
        {
            var route = "#/" + string.Join("/", target.ZipPath.Split('/').Select(Uri.EscapeDataString));
            link.Url = parsed.Anchor == null ? route : $"{route}::{parsed.Anchor}";
            return;
        }

        if (resolved != null && ImageExtensions.Contains(Path.GetExtension(resolved))
            && new FileInfo(resolved) is { Exists: true, Length: <= MaxAssetBytes })
        {
            try
            {
                link.Url = string.Join("/", addAsset(resolved).Split('/').Select(Uri.EscapeDataString));
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // falls through to "not included"
            }
        }

        Missing(link, url);
    }

    /// <summary>Full path of a relative link inside the root; null outside it or when invalid.</summary>
    private static string? Resolve(string path, string documentPath, string root)
    {
        if (path.Length == 0) return null;
        try
        {
            var normalized = path.Replace('/', Path.DirectorySeparatorChar);
            string full;
            if (normalized.StartsWith(Path.DirectorySeparatorChar) && !normalized.StartsWith(@"\\"))
                full = Path.GetFullPath(Path.Combine(root, normalized.TrimStart(Path.DirectorySeparatorChar)));
            else if (Path.IsPathRooted(normalized))
                return null;
            else
                full = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(documentPath)!, normalized));

            return full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ? full : null;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    private static bool IsWebLink(string url) =>
        url.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
        || url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
        || url.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase);

    private static void NewTab(HtmlAttributes attributes)
    {
        attributes.AddPropertyIfNotExist("target", "_blank");
        attributes.AddPropertyIfNotExist("rel", "noopener noreferrer");
    }

    private static void Missing(LinkInline link, string url)
    {
        link.Url = link.IsImage ? "" : "#";
        var attributes = link.GetAttributes();
        attributes.AddClass("ex-missing");
        attributes.AddPropertyIfNotExist("title", $"Not included in the export: {url}");
    }

    private static string PlainText(ContainerInline container)
    {
        var text = new StringBuilder();
        foreach (var inline in container)
        {
            switch (inline)
            {
                case LiteralInline literal: text.Append(literal.Content.ToString()); break;
                case CodeInline code: text.Append(code.Content); break;
                case ContainerInline inner: text.Append(PlainText(inner)); break;
            }
        }
        return text.ToString();
    }

    #endregion
}
