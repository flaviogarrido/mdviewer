using MDViewer.Models;
using MDViewer.Services;

namespace MDViewer.Tests;

/// <summary>The Reversa status page (feature 017): state.json read and laid out.</summary>
public sealed class ReversaStatusServiceTests : IDisposable
{
    private readonly TempFolder _tmp = new();

    public void Dispose() => _tmp.Dispose();

    private ReversaStatus Read(string json)
    {
        _tmp.File(".reversa/state.json", json);
        return ReversaStatusService.Read(_tmp.Root);
    }

    // Shaped like a finished extraction (ElektroCar, Reversa 1.3.11), trimmed.
    private const string Finished = """
        {
          "version": "1.3.11", "project": "ElektroCar", "package": "@flaviogarrido/reversa",
          "user_name": "Driver", "chat_language": "pt-br", "doc_level": "completo", "autonomous": true,
          "output_folder": "_reversa_sdd", "phase": "revisao",
          "completed": ["reconhecimento", "escavacao", "interpretacao", "geracao", "revisao"],
          "pending": [],
          "checkpoints": {
            "reviewer": { "completed_at": "2026-11-20T00:00:00Z", "cross_review": false,
                          "files": ["_reversa_sdd/gaps.md"] },
            "scout": { "completed_at": "2026-11-20T00:00:00Z",
                       "files": ["_reversa_sdd/inventory.md", ".reversa/context/surface.json"],
                       "modules": ["app-init", "native-libs", "ui"] },
            "archaeologist": { "completed_at": "2026-11-20T00:00:00Z",
                               "modules_analyzed": ["app-init", "native-libs"], "modules_pending": ["ui"],
                               "files": ["_reversa_sdd/flowcharts/"] },
            "writer": { "completed_at": "2026-11-20T14:30:00Z", "units": 11,
                        "files": ["_reversa_sdd/<unit>/requirements.md|design.md", "_reversa_sdd/gone.md"] }
          },
          "engines": ["claude-code"],
          "agents": ["reversa", "reversa-scout", "impeccable"],
          "created_files": [".claude\\skills\\reversa", "CLAUDE.md"],
          "specs_choice": "auto",
          "brand_new_key": "kept"
        }
        """;

    [Fact]
    public void Reads_a_finished_extraction()
    {
        _tmp.File(".reversa/version", "1.3.11\n");
        var status = Read(Finished);

        Assert.True(status.IsReadable);
        Assert.Equal("ElektroCar", status.Project);
        Assert.Equal("1.3.11", status.Version);
        Assert.Equal("1.3.11", status.InstalledVersion);
        Assert.Equal("@flaviogarrido/reversa", status.Package);
        Assert.Equal(5, status.Phases.Count);
        Assert.All(status.Phases, p => Assert.Equal(StatusPhaseState.Done, p.State));
        Assert.True(status.DiscoveryComplete);
        Assert.Equal(new[] { "claude-code" }, status.Engines);
        Assert.Equal(3, status.Agents.Count);
        Assert.Equal(".claude/skills/reversa", status.CreatedFiles[0]);
    }

    [Fact]
    public void Orders_checkpoints_by_the_pipeline()
    {
        var status = Read(Finished);

        Assert.Equal(new[] { "scout", "archaeologist", "writer", "reviewer" }, status.Checkpoints.Select(c => c.Agent));
        Assert.Equal("Scout", status.Checkpoints[0].Label);
        Assert.Equal("reconhecimento", status.Checkpoints[0].PhaseKey);
        Assert.Equal(new DateTimeOffset(2026, 11, 20, 0, 0, 0, TimeSpan.Zero), status.Checkpoints[0].CompletedAt);
    }

    [Fact]
    public void Keeps_the_other_checkpoint_values_as_facts()
    {
        var status = Read(Finished);

        var writer = status.Checkpoints.Single(c => c.Agent == "writer");
        var reviewer = status.Checkpoints.Single(c => c.Agent == "reviewer");
        Assert.Contains(new StatusFact("Units", "11"), writer.Facts);
        Assert.Contains(new StatusFact("Cross review", "No"), reviewer.Facts);
        Assert.DoesNotContain(writer.Facts, f => f.Label is "Files" or "Completed at");
    }

    [Fact]
    public void Combines_discovered_analyzed_and_pending_modules()
    {
        var status = Read(Finished);

        Assert.Equal(
            new[] { ("app-init", StatusModuleState.Analyzed), ("native-libs", StatusModuleState.Analyzed), ("ui", StatusModuleState.Pending) },
            status.Modules.Select(m => (m.Name, m.State)));
        Assert.Equal(2, status.ModulesAnalyzed);
    }

    [Fact]
    public void Classifies_the_checkpoint_files()
    {
        _tmp.File("_reversa_sdd/inventory.md");
        _tmp.File(".reversa/context/surface.json", "{}");
        _tmp.File("_reversa_sdd/flowcharts/a.md");
        _tmp.File("_reversa_sdd/flowcharts/sub/b.md");
        var status = Read(Finished);

        var files = status.Checkpoints.SelectMany(c => c.Files).ToDictionary(f => f.Path);
        Assert.Equal(StatusFileKind.Document, files["_reversa_sdd/inventory.md"].Kind);
        Assert.Equal(StatusFileKind.File, files[".reversa/context/surface.json"].Kind);
        Assert.Equal(StatusFileKind.Folder, files["_reversa_sdd/flowcharts/"].Kind);
        Assert.Equal(2, files["_reversa_sdd/flowcharts/"].DocumentCount);
        Assert.Equal(StatusFileKind.Pattern, files["_reversa_sdd/<unit>/requirements.md|design.md"].Kind);
        Assert.Equal(StatusFileKind.Missing, files["_reversa_sdd/gone.md"].Kind);
        Assert.Equal(StatusFileKind.Missing, files["_reversa_sdd/gaps.md"].Kind);

        var doc = files["_reversa_sdd/inventory.md"];
        Assert.Equal(_tmp.PathOf("_reversa_sdd/inventory.md"), status.Documents[doc.DocumentIndex!.Value]);
        Assert.Single(status.Documents);
    }

    [Theory]
    [InlineData("../outside.md")]
    [InlineData("_reversa_sdd/../../outside.md")]
    [InlineData("C:/Windows/win.ini")]
    [InlineData("\\\\server\\share\\x.md")]
    public void Never_resolves_a_path_outside_the_root(string entry)
    {
        var documents = new List<string>();

        var file = ReversaStatusService.ResolveFile(_tmp.Root, entry, documents);

        Assert.Equal(StatusFileKind.Missing, file.Kind);
        Assert.Empty(documents);
    }

    [Fact]
    public void Marks_the_current_phase_and_the_pending_ones()
    {
        var status = Read("""{"phase":"interpretacao","completed":["reconhecimento","escavacao"],"pending":["detective"]}""");

        Assert.Equal(
            new[] { StatusPhaseState.Done, StatusPhaseState.Done, StatusPhaseState.Current, StatusPhaseState.Pending, StatusPhaseState.Pending },
            status.Phases.Select(p => p.State));
        Assert.False(status.DiscoveryComplete);
        Assert.Equal(new[] { "detective" }, status.Pending);
    }

    [Fact]
    public void Shows_what_a_newer_Reversa_adds()
    {
        var status = Read("""
            {"phase":"publicacao","completed":["reconhecimento"],
             "checkpoints":{"publisher":{"completed_at":"2026-11-21","files":[]}},
             "brand_new_key":"kept","nested":{"a":1,"b":2}}
            """);

        Assert.Equal("Publicacao", status.Phases.Last().Label);
        Assert.Equal(StatusPhaseState.Current, status.Phases.Last().State);
        Assert.Equal("Publisher", status.Checkpoints.Single().Label);
        Assert.Null(status.Checkpoints.Single().PhaseKey);
        Assert.Contains(new StatusFact("Brand new key", "kept"), status.Other);
        Assert.Contains(new StatusFact("Nested", "2 fields"), status.Other);
    }

    [Fact]
    public void Reads_the_settings_in_display_order()
    {
        var status = Read(Finished);

        Assert.Equal(
            new[] { "User", "Chat language", "Documentation level", "Specs organization", "Autonomous mode", "Extraction folder" },
            status.Settings.Select(s => s.Label));
        Assert.Contains(new StatusFact("Autonomous mode", "Yes"), status.Settings);
        Assert.Equal(new[] { new StatusFact("Brand new key", "kept") }, status.Other);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[1, 2]")]
    public void An_unreadable_state_gives_an_alert_page(string json)
    {
        var status = Read(json);

        Assert.False(status.IsReadable);
        var html = ReversaStatusService.ToHtml(status, map: null);
        Assert.Contains("st-alert", html);
        Assert.Contains("could not be read", html);
    }

    [Fact]
    public void Encodes_every_text_of_the_folder()
    {
        var status = Read("""
            {"project":"<script>alert(1)</script>","phase":"revisao",
             "checkpoints":{"scout":{"files":["_reversa_sdd/\"onmouseover=x.md"]}},
             "agents":["<img src=x>"],"weird":"<i>"}
            """);

        var html = ReversaStatusService.ToHtml(status, map: null);

        Assert.DoesNotContain("<script>alert", html);
        Assert.DoesNotContain("<img src=x>", html);
        Assert.DoesNotContain("<i>", html);
        Assert.DoesNotContain("\"onmouseover", html);
        Assert.Contains("&lt;script&gt;", html);
    }

    [Fact]
    public void The_page_links_documents_by_index_only()
    {
        _tmp.File("_reversa_sdd/inventory.md");
        var status = Read(Finished);

        var html = ReversaStatusService.ToHtml(status, map: null);

        Assert.Contains("data-doc=\"0\"", html);
        Assert.DoesNotContain(_tmp.Root, html.Replace(status.StatePath, ""));
    }

    [Fact]
    public void Detect_builds_the_status_with_the_project()
    {
        _tmp.File(".reversa/state.json", Finished);

        var project = ReversaProjectService.Detect(_tmp.Root);

        Assert.NotNull(project?.Status);
        Assert.Equal("ElektroCar", project!.Status!.Project);
        Assert.Same(project.Status, project.WithArchive(ArchiveStatus.None).Status);
    }

    [Fact]
    public void Reading_changes_nothing_in_the_folder()
    {
        _tmp.File("_reversa_sdd/inventory.md");
        _tmp.File("_reversa_sdd/flowcharts/a.md");
        _tmp.File(".reversa/state.json", Finished);
        var before = _tmp.Snapshot();

        ReversaStatusService.ToHtml(ReversaStatusService.Read(_tmp.Root), map: null);

        Assert.Equal(before, _tmp.Snapshot());
    }

    [Theory]
    [InlineData("2026-11-20T00:00:00Z", "Nov 20, 2026")]
    [InlineData("2026-11-20T14:30:00Z", "Nov 20, 2026 14:30 UTC")]
    [InlineData("2026-11-20T10:00:00-03:00", "Nov 20, 2026 13:00 UTC")]
    public void Formats_dates_in_utc(string value, string expected)
    {
        Assert.Equal(expected, ReversaStatusService.FormatDate(DateTimeOffset.Parse(value, System.Globalization.CultureInfo.InvariantCulture)));
    }
}
