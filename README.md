# MDViewer

A lightweight Windows viewer for folders of Markdown files, with full **Mermaid diagram** support. Built with WPF, .NET 10 and WebView2.

![Platform](https://img.shields.io/badge/platform-Windows-blue)
![.NET](https://img.shields.io/badge/.NET-10.0-purple)
![License](https://img.shields.io/badge/license-MIT-green)

## Features

- **Folder mode**: open a folder and browse its Markdown files (`.md`, `.markdown`) and subfolders in a tree panel. Selecting a file shows it right away. Folders without Markdown are hidden, and dependency/build folders (`node_modules`, `bin`, `obj`, `.git`...) are skipped.
- **Picks up where you left off**: on startup the last folder and the last file are reopened. A folder or file passed on the command line takes precedence.
- **Markdown rendering**: CommonMark plus tables, task lists, emoji, auto-links and more, via [Markdig](https://github.com/xoofx/markdig).
- **Mermaid diagrams**: every Mermaid diagram type is rendered inline.
- **Links between documents**: a link to another `.md` file opens it in the viewer (`Alt+←` goes back). Web links open in the default browser. Other local files open only after a confirmation.
- **Auto-reload**: the open file is re-rendered when it changes on disk, keeping the scroll position.
- **Themes**: Light, Dark, or follow the Windows setting. The window, the title bar and the page all follow the theme.
- **Zoom**: 25% to 500%.
- **Fullscreen** reading mode.
- **Open in Browser**: shows the rendered document in the default browser.
- **Reversa projects**: a folder with `.reversa/state.json` gains the Skills and Flow views, the **Status** page (the state laid out: overall progress, discovery pipeline, agent checkpoints with their outputs, modules, settings and installation), the **Map** of scenarios and commands, a "next command" guide, Archive/Restore of the extraction, and **Export flow as ZIP** (in the "⋯" menu): the Flow documents in one folder per stage, plus an `index.html` that browses them offline — tree, search, previous/next, Mermaid diagrams, light/dark theme. Links between exported documents keep working and images in the folder are included.
- **Locked-down page**: a Content Security Policy blocks scripts embedded in documents, and Mermaid runs in strict mode.

## Getting Started

### Prerequisites

- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)
- [WebView2 Runtime](https://developer.microsoft.com/en-us/microsoft-edge/webview2/) (included with Windows 11; install it separately on Windows 10)

### Build, test & run

```bash
dotnet build MDViewer.slnx -c Release -warnaserror
dotnet test MDViewer.slnx -c Release --no-build
dotnet run --project MDViewer
```

To open a specific folder or file:

```bash
dotnet run --project MDViewer -- "path\to\folder-or-file"
```

### Publish as a single-file EXE

```bash
dotnet publish MDViewer/MDViewer.csproj -p:PublishProfile=SingleFile
```

The output is `MDViewer\bin\publish\MDViewer.exe`, a self-contained executable (win-x64) that needs no .NET runtime on the target machine. Tagged releases (`v*`) publish the same EXE through GitHub Actions.

## Usage

| Action | Shortcut |
|--------|----------|
| Open folder | `Ctrl+O` |
| Open a single file | `Ctrl+Shift+O` |
| Refresh the tree | `F5` |
| Back | `Alt+←` |
| Previous / next step (Reversa Flow view) | `Alt+PgUp` / `Alt+PgDn` |
| Open in browser | `Ctrl+Shift+B` |
| Fullscreen | `F11` (`Esc` leaves) |
| Zoom in / out / reset | `Ctrl+Plus` / `Ctrl+Minus` / `Ctrl+0` |

- **Open a folder** with File > Open Folder or by dragging a folder onto the window. The tree is rebuilt and its first file is shown.
- **Open a single file** with File > Open File or by dragging it onto the window. A file outside the open folder is listed under **Open files** in the tree.
- **Tree panel**: it sits on the right by default. **⇄** moves it to the other side, and the splitter sets its width. Side and width are remembered.

Preferences are stored in the registry under `HKCU\Software\MDViewer`.

### Mermaid Diagrams

Standard Mermaid fenced code blocks are rendered automatically:

````markdown
```mermaid
graph TD
    A[Start] --> B{Decision}
    B -->|Yes| C[Done]
    B -->|No| D[Try Again]
    D --> B
```
````

All [Mermaid diagram types](https://mermaid.js.org/intro/) are supported: flowcharts, sequence diagrams, class diagrams, state diagrams, Gantt charts, pie charts, and more.

## Project Structure

```
MDViewer.slnx                          — Solution (app + tests)
MDViewer/
├── App.xaml / App.xaml.cs             — Entry point: theme, WebView2 check, cleanup of old versions
├── MainWindow.xaml / .cs              — Main window: WebView2, menu/toolbar, tree panel, navigation
├── RestoreArchiveWindow.xaml / .cs    — Restore dialog for archived Reversa extractions
├── ViewModels/                        — UI logic without WPF controls (folder, history, zoom, placement...)
├── Services/                          — Rendering, folder scan, Reversa, settings, theme
├── Models/                            — Tree nodes and Reversa records
├── Themes/                            — Light/Dark resource dictionaries and control styles
├── Assets/
│   ├── template.html                  — HTML page template (CSP, theme, Mermaid bootstrap)
│   ├── mermaid.min.js                 — Bundled Mermaid.js library
│   └── app.ico                        — Application icon
└── Properties/PublishProfiles/
    └── SingleFile.pubxml              — Single-file publish configuration
MDViewer.Tests/                        — xUnit tests
```

## Technology

| Component | Technology |
|-----------|-----------|
| UI Framework | WPF (.NET 10) |
| Markdown Parser | [Markdig](https://github.com/xoofx/markdig) |
| Diagram Renderer | [Mermaid.js](https://mermaid.js.org/) |
| Browser Control | [WebView2](https://developer.microsoft.com/en-us/microsoft-edge/webview2/) |
| Tests | [xUnit](https://xunit.net/) |

## License

This project is licensed under the MIT License.
