using MDViewer.Services;

namespace MDViewer.Models;

public enum StatusPhaseState
{
    Pending,
    /// <summary><c>state.json#phase</c> and not yet in <c>completed</c>.</summary>
    Current,
    Done
}

/// <summary>A discovery phase of the pipeline, in pipeline order.</summary>
/// <param name="Key">The <c>state.json</c> name, e.g. <c>escavacao</c>.</param>
/// <param name="Agents">Checkpoint keys of the agents of the phase, e.g. <c>archaeologist</c>.</param>
public sealed record StatusPhase(string Key, string Label, string Summary, StatusPhaseState State, IReadOnlyList<string> Agents);

public enum StatusFileKind
{
    /// <summary>An existing Markdown file: the page can open it.</summary>
    Document,
    /// <summary>An existing file of another type.</summary>
    File,
    /// <summary>An existing folder (the entry ends with a slash).</summary>
    Folder,
    /// <summary>Listed by the checkpoint but not on disk.</summary>
    Missing,
    /// <summary>A template such as <c>_reversa_sdd/&lt;unit&gt;/design.md</c>, not a real path.</summary>
    Pattern
}

/// <summary>A file a checkpoint says it produced.</summary>
/// <param name="Path">As written in <c>state.json</c>, with forward slashes.</param>
/// <param name="DocumentIndex">Index in <see cref="ReversaStatus.Documents"/> for a <see cref="StatusFileKind.Document"/>.</param>
/// <param name="DocumentCount">Markdown files inside a <see cref="StatusFileKind.Folder"/>.</param>
public sealed record StatusFile(string Path, StatusFileKind Kind, int? DocumentIndex = null, int DocumentCount = 0);

/// <summary>A label and its value, ready to show.</summary>
public sealed record StatusFact(string Label, string Value);

/// <summary>The checkpoint an agent wrote when it finished (<c>state.json#checkpoints</c>).</summary>
/// <param name="Agent">The checkpoint key, e.g. <c>scout</c>.</param>
/// <param name="PhaseKey">The phase of the agent; null for an agent outside the pipeline table.</param>
/// <param name="Facts">The other values of the checkpoint (units, cross review...).</param>
public sealed record StatusCheckpoint(
    string Agent, string Label, string? PhaseKey, DateTimeOffset? CompletedAt,
    IReadOnlyList<StatusFile> Files, IReadOnlyList<StatusFact> Facts);

public enum StatusModuleState
{
    /// <summary>Found by the reconnaissance, not tracked by the excavation.</summary>
    Discovered,
    Pending,
    Analyzed
}

public sealed record StatusModule(string Name, StatusModuleState State);

/// <summary>
/// The Reversa state of a project (feature 017), read from
/// <c>.reversa/state.json</c> by <see cref="ReversaStatusService"/> and shown
/// as a page in the document area. Read-only snapshot, rebuilt with the
/// <see cref="ReversaProject"/> on every folder open and refresh.
/// </summary>
/// <param name="IsReadable">False when state.json is not a JSON object: only <see cref="StatePath"/> is meaningful.</param>
/// <param name="InstalledVersion">The <c>.reversa/version</c> file; the page flags it when it differs from <see cref="Version"/>.</param>
/// <param name="Documents">Full paths of every openable document of the page, indexed by <see cref="StatusFile.DocumentIndex"/>.</param>
/// <param name="Other">Top-level values the page does not know, so that a newer Reversa still shows them.</param>
public sealed record ReversaStatus(
    bool IsReadable, string StatePath,
    string? Project, string? Version, string? InstalledVersion, string? Package,
    string? Phase, IReadOnlyList<StatusPhase> Phases, IReadOnlyList<string> Pending,
    IReadOnlyList<StatusCheckpoint> Checkpoints, IReadOnlyList<StatusModule> Modules,
    IReadOnlyList<StatusFact> Settings, IReadOnlyList<string> Engines,
    IReadOnlyList<string> Agents, IReadOnlyList<string> CreatedFiles,
    IReadOnlyList<StatusFact> Other, IReadOnlyList<string> Documents)
{
    public int PhasesDone => Phases.Count(p => p.State == StatusPhaseState.Done);

    public bool DiscoveryComplete => Phases.Count > 0 && PhasesDone == Phases.Count && Pending.Count == 0;

    public int ModulesAnalyzed => Modules.Count(m => m.State == StatusModuleState.Analyzed);

    /// <summary>Real files and folders listed by the checkpoints (patterns excluded).</summary>
    public IEnumerable<StatusFile> Outputs =>
        Checkpoints.SelectMany(c => c.Files).Where(f => f.Kind != StatusFileKind.Pattern);

    public static ReversaStatus Unreadable(string statePath) => new(
        false, statePath, null, null, null, null, null,
        Array.Empty<StatusPhase>(), Array.Empty<string>(), Array.Empty<StatusCheckpoint>(),
        Array.Empty<StatusModule>(), Array.Empty<StatusFact>(), Array.Empty<string>(),
        Array.Empty<string>(), Array.Empty<string>(), Array.Empty<StatusFact>(), Array.Empty<string>());
}
