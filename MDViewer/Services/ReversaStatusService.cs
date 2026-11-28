using System.Globalization;
using System.IO;
using System.Net;
using System.Text;
using System.Text.Json;
using MDViewer.Models;

namespace MDViewer.Services;

/// <summary>
/// The Reversa status page (feature 017): reads <c>.reversa/state.json</c>
/// into a <see cref="ReversaStatus"/> and lays it out as a page (phases,
/// checkpoints, modules, settings, installation) instead of the raw JSON.
/// Read-only: the folder is only inspected. Every read failure falls back to
/// "absent". The phase table is fixed for Reversa 1.3.x; phases, checkpoints
/// and top-level values it does not know are still shown.
/// </summary>
public static class ReversaStatusService
{
    private const int MaxFolderDocuments = 9999;

    private sealed record PhaseDef(string Key, string Label, string Summary, string[] Agents);

    private static readonly PhaseDef[] Pipeline =
    {
        new("reconhecimento", "Reconnaissance", "Maps the surface: structure, technologies, entry points", new[] { "scout" }),
        new("escavacao", "Excavation", "Analyzes the code module by module", new[] { "archaeologist" }),
        new("interpretacao", "Interpretation", "Business rules, decisions and architecture", new[] { "detective", "architect" }),
        new("geracao", "Generation", "Writes the specifications", new[] { "writer" }),
        new("revisao", "Review", "Validates the specs and lists the gaps", new[] { "reviewer" }),
    };

    private static readonly Dictionary<string, string> AgentLabels = new(StringComparer.OrdinalIgnoreCase)
    {
        ["scout"] = "Scout",
        ["archaeologist"] = "Archaeologist",
        ["detective"] = "Detective",
        ["architect"] = "Architect",
        ["writer"] = "Writer",
        ["reviewer"] = "Reviewer",
    };

    // Top-level settings, in display order.
    private static readonly (string Key, string Label)[] SettingKeys =
    {
        ("user_name", "User"),
        ("chat_language", "Chat language"),
        ("doc_language", "Document language"),
        ("doc_level", "Documentation level"),
        ("answer_mode", "Answer mode"),
        ("specs_choice", "Specs organization"),
        ("autonomous", "Autonomous mode"),
        ("output_folder", "Extraction folder"),
        ("forward_folder", "Forward folder"),
    };

    private static readonly HashSet<string> KnownKeys = new(StringComparer.Ordinal)
    {
        "version", "project", "package", "phase", "completed", "pending", "checkpoints",
        "engines", "agents", "created_files",
    };

    // Checkpoint values shown in their own place, not as facts.
    private static readonly HashSet<string> CheckpointKeys = new(StringComparer.Ordinal)
    {
        "completed_at", "files", "modules", "modules_analyzed", "modules_pending",
    };

    static ReversaStatusService()
    {
        foreach (var (key, _) in SettingKeys) KnownKeys.Add(key);
    }

    #region Reading

    /// <summary>Reads the state of the Reversa folder <paramref name="root"/>. Runs on a background thread.</summary>
    public static ReversaStatus Read(string root)
    {
        var reversaDir = Path.Combine(root, ".reversa");
        var statePath = Path.Combine(reversaDir, "state.json");
        using var state = ReversaProjectService.ReadJson(statePath);
        if (state?.RootElement.ValueKind != JsonValueKind.Object)
            return ReversaStatus.Unreadable(statePath);

        var json = state.RootElement;
        var phase = Text(json, "phase");
        var completed = Strings(json, "completed");
        var documents = new List<string>();

        var checkpoints = new List<StatusCheckpoint>();
        var scoutModules = new List<string>();
        var analyzed = new List<string>();
        var pendingModules = new List<string>();
        if (json.TryGetProperty("checkpoints", out var cps) && cps.ValueKind == JsonValueKind.Object)
        {
            foreach (var cp in cps.EnumerateObject())
            {
                if (cp.Value.ValueKind != JsonValueKind.Object) continue;
                checkpoints.Add(ReadCheckpoint(root, cp.Name, cp.Value, documents));
                scoutModules.AddRange(Strings(cp.Value, "modules"));
                analyzed.AddRange(Strings(cp.Value, "modules_analyzed"));
                pendingModules.AddRange(Strings(cp.Value, "modules_pending"));
            }
        }

        var order = Pipeline.SelectMany(p => p.Agents).ToList();
        var sorted = checkpoints
            .Select((c, i) => (c, Rank: order.IndexOf(c.Agent.ToLowerInvariant()) is var r and >= 0 ? r : order.Count + i))
            .OrderBy(x => x.Rank)
            .Select(x => x.c)
            .ToList();

        return new ReversaStatus(
            IsReadable: true,
            StatePath: statePath,
            Project: Text(json, "project"),
            Version: Text(json, "version"),
            InstalledVersion: ReadVersionFile(Path.Combine(reversaDir, "version")),
            Package: Text(json, "package"),
            Phase: phase,
            Phases: BuildPhases(phase, completed),
            Pending: Strings(json, "pending"),
            Checkpoints: sorted,
            Modules: BuildModules(scoutModules, analyzed, pendingModules),
            Settings: SettingKeys
                .Where(s => json.TryGetProperty(s.Key, out _))
                .Select(s => new StatusFact(s.Label, Format(json.GetProperty(s.Key))))
                .ToList(),
            Engines: Strings(json, "engines"),
            Agents: Strings(json, "agents"),
            CreatedFiles: Strings(json, "created_files").Select(f => f.Replace('\\', '/')).ToList(),
            Other: json.EnumerateObject()
                .Where(p => !KnownKeys.Contains(p.Name))
                .Select(p => new StatusFact(Humanize(p.Name), Format(p.Value)))
                .ToList(),
            Documents: documents);
    }

    private static List<StatusPhase> BuildPhases(string? phase, IReadOnlyList<string> completed)
    {
        bool Is(string a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

        StatusPhaseState StateOf(string key) =>
            completed.Any(c => Is(c, key)) ? StatusPhaseState.Done
            : Is(key, phase) ? StatusPhaseState.Current
            : StatusPhaseState.Pending;

        var phases = Pipeline
            .Select(p => new StatusPhase(p.Key, p.Label, p.Summary, StateOf(p.Key), p.Agents))
            .ToList();

        // Phases of a newer Reversa: after the known ones, in the order the state lists them.
        var extra = completed.Append(phase ?? "")
            .Where(k => !string.IsNullOrWhiteSpace(k) && !Pipeline.Any(p => Is(p.Key, k)))
            .Distinct(StringComparer.OrdinalIgnoreCase);
        phases.AddRange(extra.Select(k => new StatusPhase(k, Humanize(k), "", StateOf(k), Array.Empty<string>())));
        return phases;
    }

    private static List<StatusModule> BuildModules(List<string> discovered, List<string> analyzed, List<string> pending)
    {
        var names = discovered.Concat(analyzed).Concat(pending).Distinct(StringComparer.OrdinalIgnoreCase);
        return names.Select(n => new StatusModule(n,
                analyzed.Contains(n, StringComparer.OrdinalIgnoreCase) ? StatusModuleState.Analyzed
                : pending.Contains(n, StringComparer.OrdinalIgnoreCase) ? StatusModuleState.Pending
                : StatusModuleState.Discovered))
            .ToList();
    }

    private static StatusCheckpoint ReadCheckpoint(string root, string agent, JsonElement cp, List<string> documents)
    {
        DateTimeOffset? completedAt = Text(cp, "completed_at") is { } at
            && DateTimeOffset.TryParse(at, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)
            ? parsed
            : null;

        var files = Strings(cp, "files").Select(f => ResolveFile(root, f, documents)).ToList();
        var facts = cp.EnumerateObject()
            .Where(p => !CheckpointKeys.Contains(p.Name))
            .Select(p => new StatusFact(Humanize(p.Name), Format(p.Value)))
            .ToList();

        var phase = Pipeline.FirstOrDefault(p => p.Agents.Contains(agent, StringComparer.OrdinalIgnoreCase))?.Key;
        var label = AgentLabels.TryGetValue(agent, out var known) ? known : Humanize(agent);
        return new StatusCheckpoint(agent, label, phase, completedAt, files, facts);
    }

    /// <summary>
    /// Classifies a path listed by a checkpoint. Only relative paths that stay
    /// inside the root are looked up; anything else counts as missing.
    /// </summary>
    internal static StatusFile ResolveFile(string root, string entry, List<string> documents)
    {
        var path = entry.Replace('\\', '/').Trim();
        if (path.IndexOfAny(new[] { '<', '>', '|', '*', '?' }) >= 0)
            return new StatusFile(path, StatusFileKind.Pattern);

        try
        {
            if (path.Length == 0 || Path.IsPathRooted(path) || path.Split('/').Contains(".."))
                return new StatusFile(path, StatusFileKind.Missing);

            var full = Path.GetFullPath(Path.Combine(root, path.TrimEnd('/')));
            var rootFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)) + Path.DirectorySeparatorChar;
            if (!full.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase))
                return new StatusFile(path, StatusFileKind.Missing);

            if (Directory.Exists(full))
            {
                var count = Directory.EnumerateFiles(full, "*.md", SearchOption.AllDirectories)
                    .Take(MaxFolderDocuments).Count();
                return new StatusFile(path, StatusFileKind.Folder, DocumentCount: count);
            }

            if (!File.Exists(full)) return new StatusFile(path, StatusFileKind.Missing);

            var ext = Path.GetExtension(full);
            if (ext.Equals(".md", StringComparison.OrdinalIgnoreCase) || ext.Equals(".markdown", StringComparison.OrdinalIgnoreCase))
            {
                documents.Add(full);
                return new StatusFile(path, StatusFileKind.Document, DocumentIndex: documents.Count - 1);
            }
            return new StatusFile(path, StatusFileKind.File);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                                       or NotSupportedException)
        {
            return new StatusFile(path, StatusFileKind.Missing);
        }
    }

    private static string? ReadVersionFile(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length > 256) return null;
            var text = File.ReadAllText(path).Trim();
            return text.Length == 0 ? null : text;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string? Text(JsonElement obj, string property)
    {
        var value = ReversaProjectService.GetString(obj, property);
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }

    private static List<string> Strings(JsonElement obj, string property) =>
        obj.TryGetProperty(property, out var array) && array.ValueKind == JsonValueKind.Array
            ? array.EnumerateArray()
                .Where(e => e.ValueKind == JsonValueKind.String)
                .Select(e => e.GetString()!)
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .ToList()
            : new List<string>();

    /// <summary>A JSON value as short display text.</summary>
    internal static string Format(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.True => "Yes",
        JsonValueKind.False => "No",
        JsonValueKind.String => value.GetString() is { Length: > 0 } s ? s : "—",
        JsonValueKind.Number => value.GetRawText(),
        JsonValueKind.Array when value.GetArrayLength() == 0 => "None",
        JsonValueKind.Array when value.GetArrayLength() <= 6
                                 && value.EnumerateArray().All(e => e.ValueKind == JsonValueKind.String)
            => string.Join(", ", value.EnumerateArray().Select(e => e.GetString())),
        JsonValueKind.Array => Count(value.GetArrayLength(), "item"),
        JsonValueKind.Object => Count(value.EnumerateObject().Count(), "field"),
        _ => "—",
    };

    /// <summary><c>cross_review</c> → "Cross review".</summary>
    internal static string Humanize(string key)
    {
        var words = key.Replace('_', ' ').Replace('-', ' ').Trim();
        return words.Length == 0 ? key : char.ToUpperInvariant(words[0]) + words[1..];
    }

    private static string Count(int n, string noun) => n == 1 ? $"1 {noun}" : $"{n} {noun}s";

    #endregion

    #region Page

    private const string IconCheck =
        "<svg viewBox=\"0 0 16 16\" aria-hidden=\"true\"><path d=\"M3.5 8.5l3 3 6-7\" fill=\"none\" stroke=\"currentColor\" stroke-width=\"2\" stroke-linecap=\"round\" stroke-linejoin=\"round\"/></svg>";

    private const string IconDoc =
        "<svg viewBox=\"0 0 16 16\" aria-hidden=\"true\"><path d=\"M4 1.5h5.5L13 5v9.5H4z M9.5 1.5V5H13\" fill=\"none\" stroke=\"currentColor\" stroke-width=\"1.3\" stroke-linejoin=\"round\"/></svg>";

    private const string IconFolder =
        "<svg viewBox=\"0 0 16 16\" aria-hidden=\"true\"><path d=\"M1.5 4V13h13V5.5H7.5L6 4z\" fill=\"none\" stroke=\"currentColor\" stroke-width=\"1.3\" stroke-linejoin=\"round\"/></svg>";

    private const string IconWarn =
        "<svg viewBox=\"0 0 16 16\" aria-hidden=\"true\"><path d=\"M8 1.8l6.5 12H1.5z\" fill=\"none\" stroke=\"currentColor\" stroke-width=\"1.3\" stroke-linejoin=\"round\"/><path d=\"M8 6v3.5M8 11.5v.5\" stroke=\"currentColor\" stroke-width=\"1.5\" stroke-linecap=\"round\"/></svg>";

    private const string IconPattern =
        "<svg viewBox=\"0 0 16 16\" aria-hidden=\"true\"><path d=\"M4 1.5h5.5L13 5v9.5H4z\" fill=\"none\" stroke=\"currentColor\" stroke-width=\"1.3\" stroke-dasharray=\"2 1.6\"/></svg>";

    /// <summary>
    /// The status as page content for the document template. Every text from
    /// the folder is encoded. Documents carry <c>data-doc</c> (an index into
    /// <see cref="ReversaStatus.Documents"/>); the next command carries
    /// <c>data-skill</c>/<c>data-copy</c> like the map. The host answers them
    /// only while this page is shown.
    /// </summary>
    /// <param name="map">The map of the same scan: next step and skill links; null leaves them out.</param>
    public static string ToHtml(ReversaStatus status, ReversaMap? map)
    {
        var html = new StringBuilder();
        html.Append("<div class=\"st\">");

        if (!status.IsReadable)
        {
            html.Append("<h1>Reversa status</h1><section class=\"st-alert\" role=\"alert\">")
                .Append("<span class=\"st-ico st-bad\">").Append(IconWarn).Append("</span><div>")
                .Append("<div class=\"st-alert-title\">The Reversa state could not be read</div>")
                .Append("<div class=\"st-muted\"><code>").Append(Encode(status.StatePath))
                .Append("</code> is missing, too large or not a JSON object. Press F5 to read it again.</div></div></section></div>");
            return html.ToString();
        }

        AppendHeader(html, status);
        AppendHero(html, status, map);
        AppendKpis(html, status);
        AppendPipeline(html, status, map);
        AppendCheckpoints(html, status, map);
        AppendModules(html, status);
        AppendSettings(html, status);
        AppendInstallation(html, status);

        html.Append("<p class=\"st-foot\">Read from <code>").Append(Encode(status.StatePath))
            .Append("</code>. Nothing in the folder is changed. Press F5 to refresh.</p></div>");
        return html.ToString();
    }

    private static void AppendHeader(StringBuilder html, ReversaStatus status)
    {
        html.Append("<header class=\"st-header\"><div class=\"st-eyebrow\">Reversa status</div>")
            .Append("<h1>").Append(Encode(status.Project ?? "Unnamed project")).Append("</h1><div class=\"st-meta\">");
        if (status.Version != null)
            html.Append("<span class=\"st-chip\">Reversa ").Append(Encode(status.Version)).Append("</span>");
        if (status.InstalledVersion != null && !string.Equals(status.InstalledVersion, status.Version, StringComparison.OrdinalIgnoreCase))
            html.Append("<span class=\"st-chip st-chip-warn\" title=\".reversa/version differs from state.json\">Installed ")
                .Append(Encode(status.InstalledVersion)).Append("</span>");
        if (status.Package != null)
            html.Append("<span class=\"st-chip st-chip-quiet\">").Append(Encode(status.Package)).Append("</span>");
        foreach (var engine in status.Engines)
            html.Append("<span class=\"st-chip st-chip-quiet\">").Append(Encode(engine)).Append("</span>");
        html.Append("</div></header>");
    }

    private static void AppendHero(StringBuilder html, ReversaStatus status, ReversaMap? map)
    {
        var current = status.Phases.FirstOrDefault(p => p.State == StatusPhaseState.Current);
        string tone, headline, detail;
        if (status.DiscoveryComplete)
        {
            tone = "st-ok";
            headline = "Discovery complete";
            detail = $"All {status.Phases.Count} phases are done.";
        }
        else if (status.PhasesDone == 0 && current == null)
        {
            tone = "st-idle";
            headline = "Discovery not started";
            detail = "No phase has been completed yet.";
        }
        else
        {
            tone = "st-run";
            headline = current != null ? $"Discovery in progress: {current.Label}" : "Discovery in progress";
            detail = $"{status.PhasesDone} of {status.Phases.Count} phases done"
                     + (status.Pending.Count > 0 ? $", {Count(status.Pending.Count, "pending item")}." : ".");
        }

        html.Append("<section class=\"st-hero ").Append(tone).Append("\" aria-label=\"Overall status\">")
            .Append("<div class=\"st-hero-main\"><span class=\"st-pulse\" aria-hidden=\"true\"></span><div>")
            .Append("<div class=\"st-hero-title\">").Append(Encode(headline)).Append("</div>")
            .Append("<div class=\"st-muted\">").Append(Encode(detail)).Append("</div></div></div>");

        if (map != null)
        {
            html.Append("<div class=\"st-hero-next\"><div class=\"st-label\" title=\"The guide also reads plan.md, the active feature and the side folders\">Guide suggestion</div>")
                .Append("<div class=\"st-hero-guide\">").Append(Encode(map.Title)).Append("</div>")
                .Append("<div class=\"st-muted\">").Append(Encode(map.Detail)).Append("</div>");
            if (map.Next is { } next)
            {
                html.Append("<div class=\"rv-next st-next\"><span>Next step:</span> ");
                ReversaMapService.AppendCommand(html, next);
                html.Append("</div>");
            }
            html.Append("</div>");
        }

        if (status.Pending.Count > 0)
        {
            html.Append("<div class=\"st-hero-pending\"><div class=\"st-label\">Pending</div><ul class=\"st-bullets\">");
            foreach (var item in status.Pending) html.Append("<li>").Append(Encode(item)).Append("</li>");
            html.Append("</ul></div>");
        }
        html.Append("</section>");
    }

    private static void AppendKpis(StringBuilder html, ReversaStatus status)
    {
        var outputs = status.Outputs.ToList();
        var present = outputs.Count(f => f.Kind != StatusFileKind.Missing);
        var documents = outputs.Sum(f => f.Kind == StatusFileKind.Folder ? f.DocumentCount : f.Kind == StatusFileKind.Document ? 1 : 0);

        html.Append("<section class=\"st-kpis\" aria-label=\"Summary\">");
        Kpi(html, "Phases", status.PhasesDone, status.Phases.Count, "done");
        if (status.Modules.Count > 0)
            Kpi(html, "Modules", status.ModulesAnalyzed, status.Modules.Count, "analyzed");
        Kpi(html, "Outputs", present, outputs.Count, "on disk");
        html.Append("<div class=\"st-kpi\"><div class=\"st-label\">Documents</div><div class=\"st-kpi-value\">")
            .Append(documents.ToString(CultureInfo.InvariantCulture))
            .Append("</div><div class=\"st-muted st-small\">Markdown files in the outputs</div></div>");
        html.Append("</section>");
    }

    private static void Kpi(StringBuilder html, string label, int value, int total, string unit)
    {
        var percent = total == 0 ? 0 : (int)Math.Round(100.0 * value / total);
        var tone = total > 0 && value == total ? "st-ok" : value == 0 ? "st-idle" : "st-run";
        html.Append("<div class=\"st-kpi ").Append(tone).Append("\"><div class=\"st-label\">").Append(Encode(label)).Append("</div>")
            .Append("<div class=\"st-kpi-value\">").Append(value.ToString(CultureInfo.InvariantCulture))
            .Append("<span class=\"st-kpi-total\"> / ").Append(total.ToString(CultureInfo.InvariantCulture)).Append("</span></div>")
            .Append("<div class=\"st-bar\" role=\"progressbar\" aria-label=\"").Append(Encode(label))
            .Append("\" aria-valuemin=\"0\" aria-valuemax=\"100\" aria-valuenow=\"").Append(percent.ToString(CultureInfo.InvariantCulture))
            .Append("\"><span style=\"width:").Append(percent.ToString(CultureInfo.InvariantCulture)).Append("%\"></span></div>")
            .Append("<div class=\"st-muted st-small\">").Append(percent.ToString(CultureInfo.InvariantCulture)).Append("% ").Append(Encode(unit)).Append("</div></div>");
    }

    private static void AppendPipeline(StringBuilder html, ReversaStatus status, ReversaMap? map)
    {
        html.Append("<h2>Discovery pipeline</h2><ol class=\"st-pipeline\">");
        var number = 0;
        foreach (var phase in status.Phases)
        {
            number++;
            var (cls, stateText) = phase.State switch
            {
                StatusPhaseState.Done => ("st-done", "Done"),
                StatusPhaseState.Current => ("st-current", "In progress"),
                _ => ("st-todo", "Not started"),
            };
            html.Append("<li class=\"st-phase ").Append(cls).Append("\" aria-label=\"")
                .Append(Encode($"Phase {number}: {phase.Label}, {stateText}")).Append("\" title=\"")
                .Append(Encode(phase.Summary.Length > 0 ? phase.Summary : phase.Label)).Append("\">")
                .Append("<div class=\"st-node\" aria-hidden=\"true\">")
                .Append(phase.State == StatusPhaseState.Done ? IconCheck : number.ToString(CultureInfo.InvariantCulture))
                .Append("</div><div class=\"st-phase-body\"><div class=\"st-phase-title\">").Append(Encode(phase.Label)).Append("</div>")
                .Append("<div class=\"st-state\">").Append(stateText).Append("</div>");

            var agents = phase.Agents
                .Select(a => status.Checkpoints.FirstOrDefault(c => string.Equals(c.Agent, a, StringComparison.OrdinalIgnoreCase)))
                .ToList();
            if (phase.Agents.Count > 0)
            {
                html.Append("<div class=\"st-phase-agents\">");
                for (var i = 0; i < phase.Agents.Count; i++)
                {
                    var cp = agents[i];
                    var label = cp?.Label ?? (AgentLabels.TryGetValue(phase.Agents[i], out var l) ? l : Humanize(phase.Agents[i]));
                    html.Append("<span class=\"st-agent").Append(cp != null ? " st-agent-done" : "").Append("\">");
                    AppendAgentName(html, phase.Agents[i], label, map);
                    if (cp?.CompletedAt is { } at)
                        html.Append("<span class=\"st-when\">").Append(Encode(FormatDate(at))).Append("</span>");
                    html.Append("</span>");
                }
                html.Append("</div>");
            }
            html.Append("</div></li>");
        }
        html.Append("</ol>");
    }

    private static void AppendCheckpoints(StringBuilder html, ReversaStatus status, ReversaMap? map)
    {
        if (status.Checkpoints.Count == 0) return;

        html.Append("<h2>Checkpoints <span class=\"st-count\">").Append(status.Checkpoints.Count.ToString(CultureInfo.InvariantCulture))
            .Append("</span></h2><p class=\"st-muted st-intro\">What each agent recorded when it finished, and whether its outputs are on disk.</p>")
            .Append("<div class=\"st-grid\">");
        foreach (var cp in status.Checkpoints)
        {
            var phase = status.Phases.FirstOrDefault(p => p.Key == cp.PhaseKey);
            html.Append("<section class=\"st-card\" aria-label=\"").Append(Encode(cp.Label)).Append("\"><div class=\"st-card-head\">")
                .Append("<span class=\"st-ico st-ok\">").Append(IconCheck).Append("</span><span class=\"st-card-title\">");
            AppendAgentName(html, cp.Agent, cp.Label, map);
            html.Append("</span>");
            if (phase != null)
                html.Append("<span class=\"st-tag\">").Append(Encode(phase.Label)).Append("</span>");
            html.Append("</div>");

            html.Append("<dl class=\"st-facts\">");
            if (cp.CompletedAt is { } at)
                html.Append("<dt>Completed</dt><dd>").Append(Encode(FormatDate(at))).Append("</dd>");
            foreach (var fact in cp.Facts)
                html.Append("<dt>").Append(Encode(fact.Label)).Append("</dt><dd>").Append(Encode(fact.Value)).Append("</dd>");
            html.Append("</dl>");

            if (cp.Files.Count > 0)
            {
                html.Append("<ul class=\"st-files\">");
                foreach (var file in cp.Files) AppendFile(html, file);
                html.Append("</ul>");
            }
            html.Append("</section>");
        }
        html.Append("</div>");
    }

    private static void AppendFile(StringBuilder html, StatusFile file)
    {
        var path = Encode(file.Path);
        switch (file.Kind)
        {
            case StatusFileKind.Document:
                html.Append("<li class=\"st-file\"><span class=\"st-ico\">").Append(IconDoc).Append("</span>")
                    .Append("<a href=\"#\" data-doc=\"").Append(file.DocumentIndex!.Value.ToString(CultureInfo.InvariantCulture))
                    .Append("\" title=\"Open ").Append(path).Append("\">").Append(path).Append("</a></li>");
                break;
            case StatusFileKind.Folder:
                html.Append("<li class=\"st-file\"><span class=\"st-ico\">").Append(IconFolder).Append("</span><span>")
                    .Append(path).Append("</span><span class=\"st-badge\">").Append(Encode(Count(file.DocumentCount, "doc")))
                    .Append("</span></li>");
                break;
            case StatusFileKind.File:
                html.Append("<li class=\"st-file\"><span class=\"st-ico\">").Append(IconDoc).Append("</span><span>")
                    .Append(path).Append("</span></li>");
                break;
            case StatusFileKind.Pattern:
                html.Append("<li class=\"st-file st-file-pattern\" title=\"A naming pattern, not a single file\"><span class=\"st-ico\">")
                    .Append(IconPattern).Append("</span><span>").Append(path).Append("</span><span class=\"st-badge\">pattern</span></li>");
                break;
            default:
                html.Append("<li class=\"st-file st-file-missing\" title=\"Not found in the folder\"><span class=\"st-ico st-bad\">")
                    .Append(IconWarn).Append("</span><span>").Append(path).Append("</span><span class=\"st-badge st-badge-bad\">missing</span></li>");
                break;
        }
    }

    private static void AppendModules(StringBuilder html, ReversaStatus status)
    {
        if (status.Modules.Count == 0) return;

        html.Append("<h2>Modules <span class=\"st-count\">").Append(status.Modules.Count.ToString(CultureInfo.InvariantCulture))
            .Append("</span></h2><p class=\"st-muted st-intro\">Found by the reconnaissance; analyzed by the excavation.</p>")
            .Append("<ol class=\"st-modules\">");
        foreach (var module in status.Modules)
        {
            var (cls, text) = module.State switch
            {
                StatusModuleState.Analyzed => ("st-ok", "Analyzed"),
                StatusModuleState.Pending => ("st-run", "Pending"),
                _ => ("st-idle", "Discovered"),
            };
            html.Append("<li class=\"st-module ").Append(cls).Append("\"><span class=\"st-dot\" aria-hidden=\"true\"></span>")
                .Append("<code>").Append(Encode(module.Name)).Append("</code><span class=\"st-module-state\">").Append(text).Append("</span></li>");
        }
        html.Append("</ol>");
    }

    private static void AppendSettings(StringBuilder html, ReversaStatus status)
    {
        if (status.Settings.Count == 0 && status.Other.Count == 0) return;

        html.Append("<h2>Configuration</h2><div class=\"st-grid st-grid-wide\">");
        if (status.Settings.Count > 0)
        {
            html.Append("<section class=\"st-card\" aria-label=\"Settings\"><div class=\"st-card-head\"><span class=\"st-card-title\">Settings</span></div><dl class=\"st-facts\">");
            foreach (var fact in status.Settings)
                html.Append("<dt>").Append(Encode(fact.Label)).Append("</dt><dd>").Append(Encode(fact.Value)).Append("</dd>");
            html.Append("</dl></section>");
        }
        if (status.Other.Count > 0)
        {
            html.Append("<section class=\"st-card\" aria-label=\"Other values\"><div class=\"st-card-head\"><span class=\"st-card-title\">Other values</span>")
                .Append("<span class=\"st-tag\">not known to this viewer</span></div><dl class=\"st-facts\">");
            foreach (var fact in status.Other)
                html.Append("<dt>").Append(Encode(fact.Label)).Append("</dt><dd>").Append(Encode(fact.Value)).Append("</dd>");
            html.Append("</dl></section>");
        }
        html.Append("</div>");
    }

    private static void AppendInstallation(StringBuilder html, ReversaStatus status)
    {
        if (status.Agents.Count == 0 && status.CreatedFiles.Count == 0) return;

        html.Append("<h2>Installation</h2>");
        if (status.Agents.Count > 0)
        {
            var groups = status.Agents
                .GroupBy(a => a.StartsWith("reversa", StringComparison.OrdinalIgnoreCase) ? "Reversa" : "Other")
                .OrderBy(g => g.Key == "Reversa" ? 0 : 1);
            html.Append("<details class=\"st-details\"><summary>Installed agents <span class=\"st-count\">")
                .Append(status.Agents.Count.ToString(CultureInfo.InvariantCulture)).Append("</span></summary>");
            foreach (var group in groups)
            {
                html.Append("<div class=\"st-label\">").Append(Encode(group.Key)).Append("</div><div class=\"st-chips\">");
                foreach (var agent in group.OrderBy(a => a, StringComparer.OrdinalIgnoreCase))
                    html.Append("<span class=\"st-chip st-chip-quiet\">").Append(Encode(agent)).Append("</span>");
                html.Append("</div>");
            }
            html.Append("</details>");
        }
        if (status.CreatedFiles.Count > 0)
        {
            html.Append("<details class=\"st-details\"><summary>Files created by the installer <span class=\"st-count\">")
                .Append(status.CreatedFiles.Count.ToString(CultureInfo.InvariantCulture)).Append("</span></summary><ul class=\"st-plain\">");
            foreach (var file in status.CreatedFiles)
                html.Append("<li><code>").Append(Encode(file)).Append("</code></li>");
            html.Append("</ul></details>");
        }
    }

    /// <summary>The agent name, linked to its skill when the map knows it (<c>reversa-&lt;agent&gt;</c>).</summary>
    private static void AppendAgentName(StringBuilder html, string agent, string label, ReversaMap? map)
    {
        var step = map?.Find("reversa-" + agent);
        if (step?.SkillPath != null)
            html.Append("<a href=\"#\" data-skill=\"").Append(Encode(step.Skill)).Append("\" title=\"Open the ")
                .Append(Encode(step.Command)).Append(" skill\">").Append(Encode(label)).Append("</a>");
        else
            html.Append(Encode(label));
    }

    /// <summary>The date in UTC; the time only when it is not midnight (Reversa often writes dates only).</summary>
    internal static string FormatDate(DateTimeOffset at)
    {
        var utc = at.ToUniversalTime();
        return utc.TimeOfDay == TimeSpan.Zero
            ? utc.ToString("MMM d, yyyy", CultureInfo.InvariantCulture)
            : utc.ToString("MMM d, yyyy HH:mm 'UTC'", CultureInfo.InvariantCulture);
    }

    private static string Encode(string text) => WebUtility.HtmlEncode(text);

    #endregion
}
