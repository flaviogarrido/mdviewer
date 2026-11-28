using System.IO;
using System.IO.Compression;
using System.Text.Json;
using MDViewer.Models;
using MDViewer.Services;

namespace MDViewer.Tests;

/// <summary>Flow export (feature 018): the ZIP layout, the rewritten links and the offline index.</summary>
public sealed class FlowExportServiceTests : IDisposable
{
    private readonly TempFolder _tmp = new();
    private readonly TempFolder _out = new();

    public void Dispose()
    {
        _tmp.Dispose();
        _out.Dispose();
    }

    private ReversaProject Project()
    {
        if (!File.Exists(_tmp.PathOf(".reversa/state.json")))
            _tmp.File(".reversa/state.json", """{"version":"1.3.11","project":"Demo"}""");
        return ReversaProjectService.Detect(_tmp.Root)!;
    }

    private string ExportZip(ReversaProject? project = null)
    {
        var zip = Path.Combine(_out.Root, "flow.zip");
        FlowExportService.Export(project ?? Project(), zip);
        return zip;
    }

    private static string Entry(string zipPath, string name)
    {
        using var zip = ZipFile.OpenRead(zipPath);
        var entry = zip.GetEntry(name) ?? throw new Xunit.Sdk.XunitException($"missing entry {name}");
        using var reader = new StreamReader(entry.Open());
        return reader.ReadToEnd();
    }

    private static List<string> Entries(string zipPath)
    {
        using var zip = ZipFile.OpenRead(zipPath);
        return zip.Entries.Select(e => e.FullName).ToList();
    }

    /// <summary>The JSON model embedded in index.html.</summary>
    private static JsonElement Data(string zipPath)
    {
        var html = Entry(zipPath, "index.html");
        const string open = "<script type=\"application/json\" id=\"flow-data\">";
        var start = html.IndexOf(open, StringComparison.Ordinal) + open.Length;
        var end = html.IndexOf("</script>", start, StringComparison.Ordinal);
        return JsonDocument.Parse(html[start..end]).RootElement;
    }

    private static JsonElement Doc(JsonElement data, string path) =>
        data.GetProperty("docs").EnumerateArray().Single(d => d.GetProperty("path").GetString() == path);

    [Fact]
    public void Plan_mirrors_the_flow_stages_and_order()
    {
        _tmp.File("_reversa_sdd/inventory.md");
        _tmp.File("_reversa_sdd/flowcharts/login.md");
        _tmp.File("_reversa_sdd/domain.md");
        var project = Project();

        var plan = FlowExportService.Plan(project.Flow);

        Assert.Equal(
            new[] { "02-reconnaissance/inventory.md", "03-excavation/flowcharts/login.md", "04-interpretation/domain.md" },
            plan.Documents.Select(d => d.ZipPath));
        Assert.Equal(project.FlowDocuments, plan.Documents.Select(d => d.SourcePath));
        Assert.Equal(new[] { "Excavation", "flowcharts" }, plan.Documents[1].Trail);
        var architecture = plan.Stages.Single(s => s.Name == "Architecture");
        Assert.Equal(FlowExportService.ExportNodeKind.PendingStage, architecture.Kind);
    }

    [Fact]
    public void Plan_keeps_the_addenda_folder_of_a_feature()
    {
        _tmp.File("_reversa_forward/001-login/requirements.md");
        _tmp.File("_reversa_sdd/addenda/001-login-note.md");

        var plan = FlowExportService.Plan(Project().Flow);

        Assert.Contains("08-evolution/001-login/requirements.md", plan.Documents.Select(d => d.ZipPath));
        Assert.Contains("08-evolution/001-login/addenda/001-login-note.md", plan.Documents.Select(d => d.ZipPath));
    }

    [Theory]
    [InlineData("a:b?.md", "a_b_.md")]
    [InlineData("name. ", "name")]
    [InlineData("..", "_")]
    [InlineData("con.md", "_con.md")]
    [InlineData("ok name.md", "ok name.md")]
    public void SafeSegment_gives_portable_names(string name, string expected)
    {
        Assert.Equal(expected, FlowExportService.SafeSegment(name));
    }

    [Fact]
    public void Unique_numbers_repeated_names_case_insensitively()
    {
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Assert.Equal("a.md", FlowExportService.Unique(used, "a.md"));
        Assert.Equal("A-2.md", FlowExportService.Unique(used, "A.md"));
        Assert.Equal("a-3.md", FlowExportService.Unique(used, "a.md"));
    }

    [Fact]
    public void Zip_has_the_index_the_viewer_script_and_the_original_files()
    {
        var original = "# Inventário\n\nção ✓\n";
        _tmp.File("_reversa_sdd/inventory.md", original);

        var zip = ExportZip();

        Assert.Contains("index.html", Entries(zip));
        Assert.Contains("assets/mermaid.min.js", Entries(zip));
        Assert.Equal(original, Entry(zip, "docs/02-reconnaissance/inventory.md"));
        var doc = Doc(Data(zip), "02-reconnaissance/inventory.md");
        Assert.Equal("Inventário", doc.GetProperty("title").GetString());
        Assert.Contains("<h1", doc.GetProperty("html").GetString());
    }

    [Fact]
    public void Links_to_exported_documents_become_routes()
    {
        _tmp.File("_reversa_sdd/inventory.md", "[domain](domain.md#rules) [flow](./flowcharts/my%20flow.md) [self](#top)");
        _tmp.File("_reversa_sdd/domain.md");
        _tmp.File("_reversa_sdd/flowcharts/my flow.md");

        var html = Doc(Data(ExportZip()), "02-reconnaissance/inventory.md").GetProperty("html").GetString()!;

        Assert.Contains("href=\"#/04-interpretation/domain.md::rules\"", html);
        Assert.Contains("href=\"#/03-excavation/flowcharts/my%20flow.md\"", html);
        Assert.Contains("href=\"#top\"", html);
    }

    [Fact]
    public void Images_in_the_folder_are_copied()
    {
        _tmp.File("_reversa_sdd/inventory.md", "![diagram](img/c4.png)");
        _tmp.File("_reversa_sdd/img/c4.png", "PNG");

        var zip = ExportZip();

        Assert.Equal("PNG", Entry(zip, "assets/files/c4.png"));
        var html = Doc(Data(zip), "02-reconnaissance/inventory.md").GetProperty("html").GetString()!;
        Assert.Contains("src=\"assets/files/c4.png\"", html);
    }

    [Theory]
    [InlineData("[x](../../outside.md)")]
    [InlineData("[x](C:/Windows/win.ini)")]
    [InlineData("[x](javascript:alert(1))")]
    [InlineData("[x](file:///C:/secret.md)")]
    [InlineData("[x](src/Program.cs)")]
    public void Other_local_links_are_marked_not_included(string markdown)
    {
        _tmp.File("_reversa_sdd/inventory.md", markdown);

        var zip = ExportZip();

        var html = Doc(Data(zip), "02-reconnaissance/inventory.md").GetProperty("html").GetString()!;
        Assert.Contains("ex-missing", html);
        Assert.Contains("href=\"#\"", html);
        Assert.DoesNotContain("javascript:", html.Replace("Not included in the export: javascript:", ""));
        Assert.DoesNotContain(Entries(zip), e => e.Contains("outside") || e.Contains("win.ini") || e.Contains("Program.cs"));
    }

    [Fact]
    public void Web_links_open_in_a_new_tab()
    {
        _tmp.File("_reversa_sdd/inventory.md", "[site](https://example.com) <https://example.org>");

        var html = Doc(Data(ExportZip()), "02-reconnaissance/inventory.md").GetProperty("html").GetString()!;

        Assert.Contains("href=\"https://example.com\" target=\"_blank\" rel=\"noopener noreferrer\"", html);
        Assert.Contains("href=\"https://example.org\" target=\"_blank\"", html);
    }

    [Fact]
    public void Document_content_cannot_break_out_of_the_data_block()
    {
        _tmp.File("_reversa_sdd/inventory.md", "</script><script>alert(1)</script>\n\n{{NONCE}} {{DATA}}\n");

        var index = Entry(ExportZip(), "index.html");

        Assert.DoesNotContain("<script>alert(1)", index);
        Assert.Equal(4, CountOf(index, "<script"));   // theme, data, mermaid, app
        var html = Doc(Data(ExportZip()), "02-reconnaissance/inventory.md").GetProperty("html").GetString()!;
        Assert.Contains("{{NONCE}} {{DATA}}", html);
    }

    private static int CountOf(string text, string value)
    {
        var count = 0;
        for (var i = text.IndexOf(value, StringComparison.Ordinal); i >= 0; i = text.IndexOf(value, i + 1, StringComparison.Ordinal))
            count++;
        return count;
    }

    [Fact]
    public void Index_lists_stages_with_pending_ones()
    {
        _tmp.File("_reversa_sdd/inventory.md");

        var data = Data(ExportZip());

        Assert.Equal("Demo", data.GetProperty("project").GetString());
        Assert.Equal("1.3.11", data.GetProperty("version").GetString());
        var stages = data.GetProperty("stages").EnumerateArray().ToList();
        Assert.Equal("Reconnaissance", stages[0].GetProperty("name").GetString());
        Assert.Equal(2, stages[0].GetProperty("number").GetInt32());
        Assert.False(stages[0].GetProperty("pending").GetBoolean());
        Assert.Equal(0, stages[0].GetProperty("children")[0].GetProperty("doc").GetInt32());
        Assert.Contains(stages, s => s.GetProperty("name").GetString() == "Review" && s.GetProperty("pending").GetBoolean());
    }

    [Fact]
    public void Export_reads_the_folder_and_writes_only_the_zip()
    {
        _tmp.File("_reversa_sdd/inventory.md", "![x](img/a.png)");
        _tmp.File("_reversa_sdd/img/a.png", "PNG");
        var project = Project();
        var before = _tmp.Snapshot();

        var zip = ExportZip(project);

        Assert.Equal(before, _tmp.Snapshot());
        Assert.Equal(new[] { zip }, Directory.GetFiles(_out.Root));
    }

    [Fact]
    public void Export_replaces_an_existing_zip()
    {
        _tmp.File("_reversa_sdd/inventory.md");
        var zip = Path.Combine(_out.Root, "flow.zip");
        File.WriteAllText(zip, "old");

        FlowExportService.Export(Project(), zip);

        Assert.Contains("index.html", Entries(zip));
        Assert.Single(Directory.GetFiles(_out.Root));
    }

    [Fact]
    public void A_document_removed_after_the_scan_becomes_an_error_page()
    {
        _tmp.File("_reversa_sdd/inventory.md");
        var gone = _tmp.File("_reversa_sdd/domain.md");
        var project = Project();
        File.Delete(gone);

        var zip = Path.Combine(_out.Root, "flow.zip");
        var result = FlowExportService.Export(project, zip);

        Assert.Equal(2, result.Documents);
        Assert.Equal(1, result.Unreadable);
        var doc = Doc(Data(zip), "04-interpretation/domain.md");
        Assert.Equal(JsonValueKind.Null, doc.GetProperty("html").ValueKind);
        Assert.False(string.IsNullOrEmpty(doc.GetProperty("error").GetString()));
    }

    [Fact]
    public void Default_file_name_uses_the_project_and_date()
    {
        _tmp.File("_reversa_sdd/inventory.md");
        Assert.Equal("Demo-reversa-flow-2026-11-28.zip",
            FlowExportService.DefaultFileName(Project(), new DateTime(2026, 11, 28)));
    }
}
