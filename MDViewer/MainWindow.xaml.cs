using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using MDViewer.Models;
using MDViewer.Services;
using MDViewer.ViewModels;
using Microsoft.Web.WebView2.Core;

namespace MDViewer;

public partial class MainWindow : Window
{
    private readonly MarkdownRenderService _renderService;
    private readonly ThemeService _themeService;
    private FileSystemWatcher? _fileWatcher;
    private string? _currentFilePath;
    private string? _assetsFolder;
    private bool _webViewReady;
    private bool _renderComplete;
    private readonly ZoomLevel _zoom = new();
    private readonly FullscreenLayout _fullscreen = new();
    private double? _pendingScrollRatio;
    // Anchor of a link to another document ("other.md#section"): applied on
    // "render-complete", when the new page exists (before, the script ran on
    // the page being replaced and nothing scrolled).
    private string? _pendingAnchor;
    private System.Timers.Timer? _debounceTimer;
    private readonly NavigationHistory _history = new();

    // Navigations the app itself started (NavigateHost) and that have not yet
    // reached NavigationStarting. Any other navigation is cancelled.
    private int _hostNavigationsPending;

    // Root folder, tree, Reversa views and the "Open files" section.
    private readonly FolderViewModel _folder = new();
    private bool _treeOnLeft;
    private string? _placeholderMarkdown;

    // A page built by the app for a Reversa folder is shown instead of a
    // file: the map (feature 013) or the status (feature 017). Like a
    // placeholder, a page without a file; in the history, a fixed entry.
    private enum ReversaPage { None, Map, Status }
    private ReversaPage _reversaPage;
    private const string MapHistoryEntry = "reversa:map";
    private const string StatusHistoryEntry = "reversa:status";

    // An archive or restore is running (feature 011): one at a time.
    private bool _archiveOperationRunning;

    private const double TreeMinWidth = 150;
    private const double ViewerMinWidth = 300;

    private const string WelcomeMarkdown =
        "# MDViewer\n\nNo folder open.\n\n" +
        "Click **📁 Open Folder** (Ctrl+O) to choose a folder containing Markdown files.";

    private const string NoFileSelectedMarkdown =
        "# No file selected\n\n" +
        "The document that was open has been deleted, renamed or moved.\n\n" +
        "Choose a file in the tree.";

    private const string ChooseFileMarkdown = "# No file selected\n\nChoose a file in the tree.";

    // Virtual host used to resolve relative resource paths (e.g. images)
    // referenced by the currently open document.
    private const string DocumentVirtualHost = "mddoc.local";

    public MainWindow()
    {
        InitializeComponent();
        _renderService = new MarkdownRenderService();
        _themeService = new ThemeService();
        _themeService.ThemeChanged += OnThemeChanged;

        ApplyTreeLayout(SettingsService.TreeOnLeft, SettingsService.TreeWidth);
        FolderTreeView.ItemsSource = _folder.Items;

        Loaded += MainWindow_Loaded;
    }

    /// <summary>
    /// Places the window before it is shown: the XAML size, shrunk to the work
    /// area of the monitor under the cursor and centered in it (see
    /// <see cref="WindowPlacement"/>). Runs once the handle exists, so the
    /// work area (device pixels) can be converted with the window's own DPI.
    /// </summary>
    private void Window_SourceInitialized(object? sender, EventArgs e)
    {
        var workArea = SystemParameters.WorkArea; // primary monitor, DIPs: the fallback
        try
        {
            if (NativeMethods.GetCursorPos(out var cursor)
                && NativeMethods.MonitorFromPoint(cursor, NativeMethods.MONITOR_DEFAULTTONEAREST) is var monitor
                && monitor != IntPtr.Zero)
            {
                var info = new NativeMethods.MONITORINFO
                {
                    cbSize = System.Runtime.InteropServices.Marshal.SizeOf<NativeMethods.MONITORINFO>()
                };
                if (NativeMethods.GetMonitorInfo(monitor, ref info)
                    && PresentationSource.FromVisual(this)?.CompositionTarget is { } target)
                {
                    var fromDevice = target.TransformFromDevice;
                    var topLeft = fromDevice.Transform(new Point(info.rcWork.Left, info.rcWork.Top));
                    var bottomRight = fromDevice.Transform(new Point(info.rcWork.Right, info.rcWork.Bottom));
                    workArea = new Rect(topLeft, bottomRight);
                }
            }
        }
        catch
        {
            // Placement is best-effort; keep the primary work area.
        }

        var bounds = WindowPlacement.FitAndCenter(workArea, Width, Height);
        Width = bounds.Width;
        Height = bounds.Height;
        Left = bounds.Left;
        Top = bounds.Top;
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        await InitializeWebView();

        var (folder, file) = ResolveStartupTarget();
        if (folder != null)
            await OpenFolder(folder, file);
        else
            ShowPlaceholder(WelcomeMarkdown);
    }

    /// <summary>
    /// Decides which folder/file to open at startup: a folder or file passed on
    /// the command line (e.g. Explorer's "Open with") wins; otherwise the last
    /// opened folder and file are restored.
    /// </summary>
    private static (string? Folder, string? File) ResolveStartupTarget()
    {
        var lastFolder = SettingsService.LastFolder;
        if (lastFolder != null && !Directory.Exists(lastFolder))
            lastFolder = null;

        var args = Environment.GetCommandLineArgs();
        if (args.Length > 1)
        {
            try
            {
                var arg = Path.GetFullPath(args[1]);
                if (Directory.Exists(arg))
                    return (arg, null);

                if (File.Exists(arg))
                {
                    // Keep the last folder if the file lives inside it,
                    // otherwise use the file's own folder.
                    var folder = lastFolder != null && IsUnderFolder(arg, lastFolder)
                        ? lastFolder
                        : Path.GetDirectoryName(arg);
                    return (folder, arg);
                }
            }
            catch { /* invalid path — fall through */ }
        }

        return (lastFolder, lastFolder != null ? SettingsService.LastFile : null);
    }

    private static bool IsUnderFolder(string filePath, string folder)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)) + Path.DirectorySeparatorChar;
        return Path.GetFullPath(filePath).StartsWith(root, StringComparison.OrdinalIgnoreCase);
    }

    private async Task InitializeWebView()
    {
        try
        {
            StatusLabel.Text = "Initializing viewer...";

            // Prepare assets folder with mermaid.js
            _assetsFolder = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(), "MDViewer_Assets");
            Directory.CreateDirectory(_assetsFolder);

            // Always refresh the copy, so an old or damaged mermaid.min.js left in
            // %TEMP% by another version never wins over the embedded one.
            var mermaidPath = System.IO.Path.Combine(_assetsFolder, "mermaid.min.js");
            var mermaidStale = !await TryRefreshMermaid(mermaidPath);

            await WebView.EnsureCoreWebView2Async();

            // The viewer only reads: no browser context menu (Print, Save as...)
            // and no browser-only shortcuts (Ctrl+P, Ctrl+S, Ctrl+F, F12...).
            // Text editing keys such as Ctrl+C and Ctrl+A keep working, and the
            // app's own shortcuts still reach Window_KeyDown.
            WebView.CoreWebView2.Settings.AreDefaultContextMenusEnabled = false;
            WebView.CoreWebView2.Settings.AreBrowserAcceleratorKeysEnabled = false;

            ApplyWebViewColorScheme(_themeService.IsDarkTheme);

            // Map virtual host to assets folder so template can reference mermaid.js
            WebView.CoreWebView2.SetVirtualHostNameToFolderMapping(
                "assets.local", _assetsFolder,
                CoreWebView2HostResourceAccessKind.Allow);

            _webViewReady = true;

            // Handle messages from the WebView (Mermaid completion and link navigation)
            WebView.CoreWebView2.WebMessageReceived += async (_, args) =>
            {
                var message = args.TryGetWebMessageAsString();
                if (message == "render-complete")
                {
                    _renderComplete = true;
                    if (_pendingAnchor is string anchor)
                    {
                        _pendingAnchor = null;
                        _pendingScrollRatio = null;
                        // Same escaping as before the move (known gap, see
                        // docs/estado-atual.md: anchor escaping).
                        var escaped = anchor.Replace("'", "\\'");
                        await WebView.ExecuteScriptAsync(
                            $"document.getElementById('{escaped}')?.scrollIntoView()");
                    }
                    else if (_pendingScrollRatio is double ratio)
                    {
                        _pendingScrollRatio = null;
                        var ratioStr = ratio.ToString(System.Globalization.CultureInfo.InvariantCulture);
                        await WebView.ExecuteScriptAsync(
                            "(function(){var h=document.documentElement.scrollHeight-window.innerHeight;" +
                            "if(h>0){window.scrollTo(0,h*" + ratioStr + ");}})()");
                    }
                    return;
                }

                // Only the parsing is guarded: a failure while navigating must
                // surface, not be mistaken for a malformed message.
                string? type = null, href = null, dir = null, name = null;
                try
                {
                    using var json = JsonDocument.Parse(message);
                    if (json.RootElement.ValueKind != JsonValueKind.Object) return;
                    type = ReadString(json.RootElement, "type");
                    href = ReadString(json.RootElement, "href");
                    dir = ReadString(json.RootElement, "dir");
                    name = ReadString(json.RootElement, "name");
                }
                catch (JsonException) { return; /* Not JSON — ignore */ }

                if (type == "navigate" && href != null)
                    await HandleLinkNavigation(href);
                else if (type == "flow" && dir != null)
                    await HandleFlowMessage(dir);
                else if (type is "skill" or "copy" && name != null)
                    await HandleMapMessage(type, name);
                else if (type == "doc" && name != null)
                    await HandleStatusDocument(name);
            };

            WebView.CoreWebView2.NewWindowRequested += (_, args) =>
            {
                args.Handled = true;
                if (TryGetDroppedPath(args.Uri) is { } droppedPath)
                    _ = Dispatcher.InvokeAsync(() => OpenDroppedPath(droppedPath));
            };

            WebView.CoreWebView2.NavigationStarting += (_, args) =>
            {
                // Files dropped on the document are handled by the browser, not
                // by the window: they surface as a navigation to a file:// URL,
                // which the viewer never starts itself. Cancel it and open the
                // dropped item like a drop on the window (unsupported types: nothing).
                if (TryGetDroppedPath(args.Uri) is { } droppedPath)
                {
                    args.Cancel = true;
                    _ = Dispatcher.InvokeAsync(() => OpenDroppedPath(droppedPath));
                    return;
                }

                // Only the app's own NavigateToString calls may change the page;
                // navigations started by the content (location.href, forms,
                // <meta refresh>, reload/back) are cancelled.
                if (_hostNavigationsPending > 0 && IsHostDocumentUri(args.Uri))
                {
                    _hostNavigationsPending--;
                    return;
                }

                args.Cancel = true;
                StatusLabel.Text = "Navigation blocked";
            };

            EnableControls(true);
            UpdateZoom(); // a level chosen by keyboard before the viewer was ready
            StatusLabel.Text = mermaidStale
                ? "Ready — could not update mermaid.min.js, using the existing copy"
                : "Ready";
        }
        catch (Exception ex)
        {
            StatusLabel.Text = "WebView2 initialization failed";
            MessageBox.Show(
                $"Failed to initialize WebView2. Please ensure the WebView2 Runtime is installed.\n\n{ex.Message}",
                "MDViewer - Error",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private static string? ReadString(JsonElement obj, string property) =>
        obj.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    /// <summary>
    /// Shows HTML generated by the app. The only way the viewer changes the
    /// page: NavigationStarting lets through just the navigations started here.
    /// </summary>
    private void NavigateHost(string html)
    {
        _hostNavigationsPending++;
        WebView.NavigateToString(html);
    }

    /// <summary>URI that NavigateToString produces (a data: URL or about:blank).</summary>
    private static bool IsHostDocumentUri(string? uri) =>
        uri != null
        && (uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase)
            || uri.StartsWith("about:blank", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Writes the embedded Mermaid over the copy in the assets folder (via a temp
    /// file, so a failure never leaves it half written). Returns false when the
    /// copy could not be replaced (e.g. in use by another instance) but an older
    /// one exists; throws when there is no copy at all.
    /// </summary>
    private static async Task<bool> TryRefreshMermaid(string mermaidPath)
    {
        var tempPath = $"{mermaidPath}.{Environment.ProcessId}.tmp";
        try
        {
            await ExtractEmbeddedResource("MDViewer.Assets.mermaid.min.js", tempPath);
            File.Move(tempPath, mermaidPath, overwrite: true);
            return true;
        }
        catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && File.Exists(mermaidPath))
        {
            try { File.Delete(tempPath); } catch { /* best effort */ }
            return false;
        }
    }

    private static async Task ExtractEmbeddedResource(string resourceName, string outputPath)
    {
        var assembly = typeof(MainWindow).Assembly;
        await using var stream = assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"Resource '{resourceName}' not found.");
        await using var fileStream = File.Create(outputPath);
        await stream.CopyToAsync(fileStream);
    }

    private void EnableControls(bool enabled)
    {
        ZoomInButton.IsEnabled = enabled;
        ZoomOutButton.IsEnabled = enabled;
        ZoomResetButton.IsEnabled = enabled;
    }

    /// <param name="anchor">Element id to scroll to once the page is rendered.</param>
    public async Task OpenMarkdownFile(string filePath, string? anchor = null)
    {
        if (!_webViewReady) return;
        _pendingAnchor = anchor;

        try
        {
            // If reloading the same file, capture the current scroll position
            // so we can restore it after re-render.
            if (_currentFilePath != null
                && string.Equals(_currentFilePath, filePath, StringComparison.OrdinalIgnoreCase)
                && _renderComplete)
            {
                _pendingScrollRatio = await GetScrollRatioAsync();
            }
            else
            {
                _pendingScrollRatio = null;
            }

            _currentFilePath = filePath;
            _placeholderMarkdown = null;
            _reversaPage = ReversaPage.None;
            UpdateOpenInBrowser();
            _folder.SyncSelection(filePath);
            if (_folder.RootFolder is { } root && IsUnderFolder(filePath, root))
                SettingsService.LastFile = filePath;

            var fileName = System.IO.Path.GetFileName(filePath);
            Title = $"{fileName} — MDViewer";
            FileNameLabel.Text = filePath;
            StatusLabel.Text = $"Loading {fileName}...";

            var markdown = await File.ReadAllTextAsync(filePath);
            var baseHref = MapDocumentFolder(filePath);
            (string? PrevLabel, string? NextLabel)? footer = IsFlowFooterActive ? _folder.BuildFlowFooter(filePath) : null;
            var html = _renderService.RenderToHtml(markdown, _themeService.IsDarkTheme, baseHref, footer);

            _renderComplete = false;
            NavigateHost(html);
            UpdateFlowNavigation();
            StatusLabel.Text = $"Loaded — {fileName}";

            SetupFileWatcher(filePath);
        }
        catch (Exception ex)
        {
            StatusLabel.Text = "Error loading file";
            MessageBox.Show($"Failed to load file:\n{ex.Message}",
                "MDViewer - Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    /// <summary>
    /// Relative reading position of the page (0 = top, 1 = bottom), or null
    /// when it cannot be read.
    /// </summary>
    private async Task<double?> GetScrollRatioAsync()
    {
        try
        {
            var result = await WebView.ExecuteScriptAsync(
                "(function(){var h=document.documentElement.scrollHeight-window.innerHeight;" +
                "return h>0?(window.scrollY/h):0;})()");
            if (double.TryParse(result, System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var ratio))
                return Math.Clamp(ratio, 0.0, 1.0);
        }
        catch { /* ignore — fall back to top of document */ }
        return null;
    }

    /// <summary>
    /// Maps the folder containing <paramref name="filePath"/> to a WebView2 virtual
    /// host so that relative resource paths (such as images) resolve correctly when
    /// the rendered HTML is loaded via NavigateToString (which has no file base URL).
    /// Returns the base href to embed in the document, or null if unavailable.
    /// </summary>
    private string? MapDocumentFolder(string filePath)
    {
        var directory = System.IO.Path.GetDirectoryName(filePath);
        if (string.IsNullOrEmpty(directory))
            return null;

        WebView.CoreWebView2.SetVirtualHostNameToFolderMapping(
            DocumentVirtualHost, directory,
            CoreWebView2HostResourceAccessKind.Allow);

        return $"https://{DocumentVirtualHost}/";
    }

    private void SetupFileWatcher(string filePath)
    {
        _fileWatcher?.Dispose();
        _debounceTimer?.Dispose();

        var directory = System.IO.Path.GetDirectoryName(filePath);
        var fileName = System.IO.Path.GetFileName(filePath);

        if (directory == null) return;

        var debounceTimer = new System.Timers.Timer(300) { AutoReset = false };
        debounceTimer.Elapsed += async (_, _) =>
        {
            await Dispatcher.InvokeAsync(async () =>
            {
                // Ignore a tick from a timer that was replaced or disposed meanwhile.
                if (!ReferenceEquals(debounceTimer, _debounceTimer) || _currentFilePath == null)
                    return;

                // Decide by existence at the end of the debounce window: an atomic
                // save (temp file + rename, or delete + create) leaves the file in
                // place and reloads; a delete, rename or move empties the page.
                if (File.Exists(_currentFilePath))
                {
                    StatusLabel.Text = "Reloading...";
                    await OpenMarkdownFile(_currentFilePath);
                }
                else
                {
                    ShowEmptyDocument();
                }
            });
        };
        _debounceTimer = debounceTimer;

        _fileWatcher = new FileSystemWatcher(directory, fileName)
        {
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName
        };

        void Restart(object sender, FileSystemEventArgs e)
        {
            try
            {
                debounceTimer.Stop();
                debounceTimer.Start();
            }
            catch (ObjectDisposedException) { /* watcher being replaced */ }
        }

        _fileWatcher.Changed += Restart;
        _fileWatcher.Created += Restart;
        _fileWatcher.Deleted += Restart;
        _fileWatcher.Renamed += (s, e) => Restart(s, e);
        _fileWatcher.EnableRaisingEvents = true;
    }

    /// <summary>
    /// The open document no longer exists: back to the "no file selected" state,
    /// keeping the root folder and the tree.
    /// </summary>
    private void ShowEmptyDocument()
    {
        // A deleted file from the "Open files" section leaves the section too.
        if (_currentFilePath != null)
            _folder.RemoveOpenFile(_currentFilePath);

        ShowPlaceholder(NoFileSelectedMarkdown);
        StatusLabel.Text = "File no longer exists";
    }

    #region Navigation

    private async Task HandleLinkNavigation(string href)
    {
        // External URLs and mailto — open in default browser/app
        if (href.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || href.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            || href.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase))
        {
            try { Process.Start(new ProcessStartInfo(href) { UseShellExecute = true }); }
            catch { /* silently ignore */ }
            return;
        }

        if (_currentFilePath == null) return;

        var currentDir = Path.GetDirectoryName(_currentFilePath);
        if (currentDir == null) return;

        // Split off any fragment ("file.md#section") and decode "%20" & co.
        var link = DocumentLink.Parse(href);

        // If only an anchor was provided, there's no file to navigate to
        if (string.IsNullOrEmpty(link.RawPath)) return;

        var targetPath = Path.GetFullPath(Path.Combine(currentDir, link.Path));
        // A file whose name really contains "%20" is still found.
        if (!File.Exists(targetPath) && link.RawPath != link.Path)
        {
            var rawTarget = Path.GetFullPath(Path.Combine(currentDir, link.RawPath));
            if (File.Exists(rawTarget)) targetPath = rawTarget;
        }
        var ext = Path.GetExtension(targetPath).ToLowerInvariant();

        if ((ext is ".md" or ".markdown") && File.Exists(targetPath))
        {
            PushHistory();
            // Targets outside the tree join the "Open files" section; the
            // anchor is applied when the new page reports "render-complete".
            await OpenStandaloneFile(targetPath, link.Anchor);
        }
        else if (File.Exists(targetPath))
        {
            // Non-markdown files — open with the default handler, but only after
            // an explicit "Yes": the request may come from a script in the document.
            if (!ConfirmOpenExternalFile(targetPath)) return;
            try { Process.Start(new ProcessStartInfo(targetPath) { UseShellExecute = true }); }
            catch { /* silently ignore */ }
        }
    }

    /// <summary>
    /// Asks before opening a local non-Markdown file with the Windows default
    /// app. Always asks (no "remember"), one confirmation per request; the
    /// default button is No.
    /// </summary>
    private bool ConfirmOpenExternalFile(string path)
    {
        var fileName = Path.GetFileName(path);
        var result = MessageBox.Show(this,
            "The document wants to open a file with its default Windows application:\n\n" +
            $"{fileName}\n\n{path}\n\n" +
            "Only open files you trust. Open this file?",
            "MDViewer — Open file",
            MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);

        if (result == MessageBoxResult.Yes) return true;
        StatusLabel.Text = $"Opening cancelled — {fileName}";
        return false;
    }

    private async void NavigateBack_Click(object sender, RoutedEventArgs e)
    {
        if (_history.GoBack() is not { } previousFile) return;

        BackButton.IsEnabled = _history.CanGoBack;
        if (previousFile == MapHistoryEntry)
        {
            if (!ShowMap()) StatusLabel.Text = "The Reversa map is no longer available";
            return;
        }
        if (previousFile == StatusHistoryEntry)
        {
            if (!ShowStatus()) StatusLabel.Text = "The Reversa status is no longer available";
            return;
        }
        await OpenMarkdownFile(previousFile);
    }

    private void PushHistory()
    {
        _history.Push(_reversaPage switch
        {
            ReversaPage.Map => MapHistoryEntry,
            ReversaPage.Status => StatusHistoryEntry,
            _ => _currentFilePath,
        });
        BackButton.IsEnabled = _history.CanGoBack;
    }

    #endregion

    #region Folder

    private async Task ShowOpenFolderDialog()
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "Open Folder" };
        if (_folder.RootFolder != null)
            dialog.InitialDirectory = _folder.RootFolder;

        if (dialog.ShowDialog(this) == true)
            await OpenFolder(dialog.FolderName);
    }

    private async void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        await ShowOpenFolderDialog();
    }

    private async Task ShowOpenFileDialog()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Open File",
            Filter = "Markdown files (*.md;*.markdown)|*.md;*.markdown",
            CheckFileExists = true
        };
        var initialDirectory = _currentFilePath != null ? Path.GetDirectoryName(_currentFilePath) : _folder.RootFolder;
        if (initialDirectory != null && Directory.Exists(initialDirectory))
            dialog.InitialDirectory = initialDirectory;

        if (dialog.ShowDialog(this) == true)
            await OpenUserFile(dialog.FileName);
    }

    private async void OpenFile_Click(object sender, RoutedEventArgs e)
    {
        await ShowOpenFileDialog();
    }

    /// <summary>
    /// Opens a Markdown file picked by the user (menu or drop): a navigation,
    /// so it enters the history, unless it is the document already shown.
    /// </summary>
    private async Task OpenUserFile(string filePath)
    {
        if (!_webViewReady) return;

        if (!string.Equals(Path.GetFullPath(filePath), _currentFilePath, StringComparison.OrdinalIgnoreCase))
            PushHistory();
        await OpenStandaloneFile(filePath);
    }

    /// <summary>
    /// Opens <paramref name="folder"/>: rebuilds the tree from scratch and shows
    /// <paramref name="preferredFile"/> if it exists, otherwise the first
    /// Markdown file of the tree.
    /// </summary>
    private async Task OpenFolder(string folder, string? preferredFile = null)
    {
        _folder.Open(folder);
        UpdateViewSelector();
        SettingsService.LastFolder = _folder.RootFolder;

        _history.Clear();
        BackButton.IsEnabled = false;

        await LoadFolderTree();

        string? target = null;
        if (preferredFile != null && File.Exists(preferredFile))
            target = Path.GetFullPath(preferredFile);
        target ??= _folder.FolderTree?.FirstFile()?.FullPath;

        if (target != null)
        {
            await OpenMarkdownFile(target);
        }
        else
        {
            SettingsService.LastFile = null;
            ShowPlaceholder(
                $"# No Markdown files\n\nThe folder `{_folder.RootFolder}` does not contain any Markdown (`.md`) files.");
        }
    }

    /// <summary>
    /// Scans the current root folder and (re)binds the tree, keeping folders
    /// that were expanded before expanded.
    /// </summary>
    private async Task LoadFolderTree()
    {
        var root = _folder.RootFolder;
        if (root == null) return;

        FolderNameLabel.Text = _folder.FolderDisplayName;
        FolderNameLabel.ToolTip = root;
        StatusLabel.Text = "Scanning folder...";

        FolderTree tree;
        ReversaProject? reversa;
        try
        {
            (tree, reversa) = await Task.Run(() => FolderViewModel.Scan(root));
        }
        catch (Exception ex)
        {
            StatusLabel.Text = "Failed to read folder";
            MessageBox.Show($"Failed to read folder:\n{ex.Message}",
                "MDViewer - Error", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        // Another folder was opened while scanning
        if (!_folder.ApplyScan(root, tree, reversa)) return;

        UpdateReversaBadge();
        UpdateViewSelector();
        UpdateFlowNavigation();
        StatusLabel.Text = "Ready";
        await RefreshShownReversaPage();
    }

    /// <summary>
    /// Single entry point to show a Markdown file chosen by the user (menu,
    /// drag and drop, link). A file of the folder tree is just shown (and
    /// selected in the tree); any other file is added to the "Open files"
    /// section and shown, keeping the root folder.
    /// </summary>
    private async Task OpenStandaloneFile(string filePath, string? anchor = null)
    {
        await OpenMarkdownFile(_folder.TrackOpenedFile(filePath), anchor);
    }

    private async Task RefreshFolderTree()
    {
        if (_folder.RootFolder is not { } root) return;

        if (!Directory.Exists(root))
        {
            MessageBox.Show($"The folder no longer exists:\n{root}",
                "MDViewer", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        await LoadFolderTree();
        _folder.SyncSelection(_currentFilePath);
    }

    private async void RefreshTree_Click(object sender, RoutedEventArgs e)
    {
        await RefreshFolderTree();
    }

    private async void FolderTreeView_SelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (e.NewValue is not FileTreeNode node) return;
        _folder.OnNodeSelected(node);

        if (node.IsDirectory || node.IsSection) return;
        if (string.Equals(node.FullPath, _currentFilePath, StringComparison.OrdinalIgnoreCase)) return;

        // A file of the "Open files" section that no longer exists is removed.
        if (_folder.IsOpenFile(node) && !File.Exists(node.FullPath))
        {
            MessageBox.Show($"The file no longer exists and was removed from \"Open files\":\n{node.FullPath}",
                "MDViewer", MessageBoxButton.OK, MessageBoxImage.Warning);

            // Leave the selection-change handler before touching the items.
            await Dispatcher.Yield(DispatcherPriority.Background);
            _folder.RemoveOpenFile(node.FullPath);
            _folder.SyncSelection(_currentFilePath);
            return;
        }

        PushHistory();
        await OpenMarkdownFile(node.FullPath);
    }

    private void TreeViewItem_Selected(object sender, RoutedEventArgs e)
    {
        // Selected bubbles through parent items; only scroll the item itself.
        if (sender is TreeViewItem item && ReferenceEquals(item, e.OriginalSource))
            item.BringIntoView();
    }

    /// <summary>Shows a static message instead of a document.</summary>
    private void ShowPlaceholder(string markdown)
    {
        _placeholderMarkdown = markdown;
        _reversaPage = ReversaPage.None;
        _currentFilePath = null;
        UpdateOpenInBrowser();
        _pendingScrollRatio = null;
        _pendingAnchor = null;
        _fileWatcher?.Dispose();
        _fileWatcher = null;
        _debounceTimer?.Dispose();
        _debounceTimer = null;
        _folder.SyncSelection(null);

        Title = "MDViewer";
        FileNameLabel.Text = _folder.RootFolder ?? "No folder open";
        StatusLabel.Text = "Ready";
        UpdateFlowNavigation();

        if (!_webViewReady) return;
        _renderComplete = false;
        NavigateHost(_renderService.RenderToHtml(markdown, _themeService.IsDarkTheme));
    }

    #endregion

    #region Reversa

    // Reversa views (feature 010): state and rules live in FolderViewModel;
    // this region only mirrors them on the badge, the view selector and the
    // Prev/Next buttons.

    /// <summary>Shows or hides the badge, the view selector and the "⋯" Reversa actions.</summary>
    private void UpdateReversaBadge()
    {
        UpdateReversaActions();
        UpdateGuide();
        if (_folder.Reversa is not { } project)
        {
            ReversaBadge.Visibility = Visibility.Collapsed;
            ViewSelector.Visibility = Visibility.Collapsed;
            return;
        }

        var label = project.Version is { Length: > 0 } version ? $"Reversa {version}" : "Reversa";
        ReversaBadgeLabel.Text = label;
        var statePath = Path.Combine(project.RootPath, ".reversa", "state.json");
        ReversaBadge.ToolTip = $"{label}\n{statePath}";
        System.Windows.Automation.AutomationProperties.SetName(ReversaBadgeLabel, $"{label} folder");
        System.Windows.Automation.AutomationProperties.SetHelpText(ReversaBadgeLabel, statePath);
        ViewSkillsButton.ToolTip = project.SkillCount == 1 ? "1 skill" : $"{project.SkillCount} skills";

        ReversaBadge.Visibility = Visibility.Visible;
        ViewSelector.Visibility = Visibility.Visible;
    }

    #region Reversa guide

    // "Where am I / next step" (feature 012): deduced by ReversaGuideService
    // during the folder scan; this region shows it, copies a command to the
    // clipboard and opens a skill document. Nothing is written or executed.

    /// <summary>Shows the guide of the last scan; hidden outside Reversa folders (RF-02, RF-08).</summary>
    private void UpdateGuide()
    {
        if (_folder.Reversa?.Guide is not { } guide)
        {
            GuidePanel.Visibility = Visibility.Collapsed;
            GuideSuggestions.ItemsSource = null;
            return;
        }

        GuideTitle.Text = guide.Title;
        GuideDetail.Text = guide.Detail;
        GuideSuggestions.ItemsSource = guide.Suggestions;
        GuideSuggestions.Visibility = guide.Suggestions.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        var summary = guide.Primary is { } primary
            ? $"{guide.Title}. {guide.Detail}. Next step: {primary.Command}"
            : $"{guide.Title}. {guide.Detail}";
        System.Windows.Automation.AutomationProperties.SetName(GuideTitle, summary);
        GuidePanel.Visibility = Visibility.Visible;
    }

    /// <summary>Copies exactly the command text; a busy clipboard only changes the status (RF-03, RF-11).</summary>
    private void GuideCopy_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not GuideSuggestion suggestion) return;

        CopyCommand(suggestion.Command);
    }

    private void CopyCommand(string command)
    {
        try
        {
            Clipboard.SetDataObject(command, copy: true);
            StatusLabel.Text = $"Copied {command}";
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            StatusLabel.Text = "Could not copy to the clipboard";
        }
    }

    /// <summary>Opens the skill document of a suggested command, like a tree selection (RF-10).</summary>
    private async void GuideCommand_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if ((sender as FrameworkElement)?.DataContext is not GuideSuggestion { SkillPath: { } path } suggestion) return;
            if (!_webViewReady) return;
            if (string.Equals(path, _currentFilePath, StringComparison.OrdinalIgnoreCase)) return;

            if (!File.Exists(path))
            {
                StatusLabel.Text = $"{suggestion.Command} skill no longer exists — press F5 to refresh";
                return;
            }

            PushHistory();
            await OpenMarkdownFile(path);
        }
        catch (Exception ex)
        {
            StatusLabel.Text = $"Could not open the skill — {ex.Message}";
        }
    }

    #endregion

    #region Reversa map

    // The usage map (feature 013): built by ReversaMapService during the
    // folder scan and shown in the document area as a page without a file.
    // The page asks to open a skill or to copy a command; both are answered
    // only while the map is shown and only for commands of the map.

    private void Map_Click(object sender, RoutedEventArgs e)
    {
        if (_reversaPage == ReversaPage.Map || !_webViewReady) return;

        PushHistory();
        if (!ShowMap()) StatusLabel.Text = "The Reversa map is not available";
    }

    /// <summary>Shows the map of the last scan; false outside Reversa folders.</summary>
    private bool ShowMap(double? scrollRatio = null)
    {
        if (!_webViewReady || _folder.Reversa?.Map is not { } map) return false;

        ShowReversaPage(ReversaPage.Map, "Reversa map", ReversaMapService.ToHtml(map), scrollRatio);
        return true;
    }

    /// <summary>Shows a page built by the app for the Reversa folder in place of a file.</summary>
    private void ShowReversaPage(ReversaPage page, string name, string html, double? scrollRatio)
    {
        _reversaPage = page;
        _placeholderMarkdown = null;
        _currentFilePath = null;
        UpdateOpenInBrowser();
        _pendingScrollRatio = scrollRatio;
        _pendingAnchor = null;
        _fileWatcher?.Dispose();
        _fileWatcher = null;
        _debounceTimer?.Dispose();
        _debounceTimer = null;
        _folder.SyncSelection(null);

        Title = $"{name} — MDViewer";
        FileNameLabel.Text = name;
        StatusLabel.Text = name;
        UpdateFlowNavigation();

        _renderComplete = false;
        NavigateHost(_renderService.RenderHtmlPage(html, _themeService.IsDarkTheme));
    }

    /// <summary>
    /// After a folder scan with the map or the status shown: the page again,
    /// with the new state and the same reading position, or "No file
    /// selected" when the folder is no longer a Reversa folder (RF-09, RF-11).
    /// </summary>
    private async Task RefreshShownReversaPage()
    {
        var page = _reversaPage;
        if (page == ReversaPage.None) return;

        var available = page == ReversaPage.Map ? _folder.Reversa?.Map != null : _folder.Reversa?.Status != null;
        if (!available)
        {
            ShowPlaceholder(NoFileSelectedMarkdown);
            return;
        }

        var ratio = _renderComplete ? await GetScrollRatioAsync() : null;
        if (_reversaPage != page) return;
        if (page == ReversaPage.Map) ShowMap(ratio);
        else ShowStatus(ratio);
    }

    /// <summary>
    /// "skill" or "copy" from the page. The name only selects a step of the
    /// map: the path opened and the text copied come from the model (RN-10).
    /// </summary>
    private async Task HandleMapMessage(string type, string name)
    {
        // The map and the status page both show map commands (feature 017).
        if (_reversaPage == ReversaPage.None || _folder.Reversa?.Map?.Find(name) is not { } step) return;

        if (type == "copy")
        {
            CopyCommand(step.Command);
            return;
        }

        if (step.SkillPath is not { } path) return;
        if (!File.Exists(path))
        {
            StatusLabel.Text = $"{step.Command} skill no longer exists — press F5 to refresh";
            return;
        }

        PushHistory();
        await OpenMarkdownFile(path);
    }

    #endregion

    #region Reversa status

    // The state of the Reversa folder (feature 017): .reversa/state.json read
    // by ReversaStatusService during the folder scan and laid out as a page
    // (phases, checkpoints, modules, settings) in the document area. Like the
    // map, only for Reversa folders. The page can open the documents the
    // checkpoints list and, through the map commands, a skill or a copy.

    private void Status_Click(object sender, RoutedEventArgs e)
    {
        if (_reversaPage == ReversaPage.Status || !_webViewReady) return;

        PushHistory();
        if (!ShowStatus()) StatusLabel.Text = "The Reversa status is not available";
    }

    /// <summary>Shows the status of the last scan; false outside Reversa folders.</summary>
    private bool ShowStatus(double? scrollRatio = null)
    {
        if (!_webViewReady || _folder.Reversa is not { Status: { } status } project) return false;

        ShowReversaPage(ReversaPage.Status, "Reversa status", ReversaStatusService.ToHtml(status, project.Map), scrollRatio);
        return true;
    }

    /// <summary>
    /// "doc" from the status page. The page sends only an index: the path
    /// opened comes from the model (RN-10), and only while the page is shown.
    /// </summary>
    private async Task HandleStatusDocument(string index)
    {
        if (_reversaPage != ReversaPage.Status
            || _folder.Reversa?.Status is not { } status
            || !int.TryParse(index, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var i)
            || i >= status.Documents.Count)
            return;

        var path = status.Documents[i];
        if (!File.Exists(path))
        {
            StatusLabel.Text = $"{Path.GetFileName(path)} no longer exists — press F5 to refresh";
            return;
        }

        PushHistory();
        await OpenStandaloneFile(path);
    }

    #endregion

    /// <summary>Checks the selector button of the current view.</summary>
    private void UpdateViewSelector()
    {
        var button = _folder.ViewMode switch
        {
            TreeViewMode.Skills => ViewSkillsButton,
            TreeViewMode.Flow => ViewFlowButton,
            _ => ViewFilesButton,
        };
        // Checked re-enters ViewToggle_Checked, which is a no-op for the current view.
        button.IsChecked = true;
    }

    private async void ViewToggle_Checked(object sender, RoutedEventArgs e)
    {
        if (sender is not RadioButton { Tag: string tag } || !Enum.TryParse<TreeViewMode>(tag, out var mode))
            return;
        await SwitchView(mode);
    }

    /// <summary>
    /// Shows another view of the same folder: same document, selection
    /// re-synced, and a re-render only when the Flow footer appears or goes.
    /// </summary>
    private async Task SwitchView(TreeViewMode mode)
    {
        var hadFooter = IsFlowFooterActive;
        if (!_folder.SwitchView(mode, _currentFilePath)) return;

        UpdateFlowNavigation();
        if (hadFooter != IsFlowFooterActive && _currentFilePath != null)
            await OpenMarkdownFile(_currentFilePath);
    }

    private bool IsFlowFooterActive => _folder.IsFlowActive(_currentFilePath);

    /// <summary>Prev/Next toolbar buttons: visible only in the Flow view on a Flow document.</summary>
    private void UpdateFlowNavigation()
    {
        var active = IsFlowFooterActive;
        var visibility = active ? Visibility.Visible : Visibility.Collapsed;
        FlowPrevButton.Visibility = visibility;
        FlowNextButton.Visibility = visibility;
        if (!active) return;

        var (prev, next) = _folder.FlowNeighbors(_currentFilePath);
        FlowPrevButton.IsEnabled = prev != null;
        FlowNextButton.IsEnabled = next != null;
        FlowPrevButton.ToolTip = prev != null ? $"Previous: {_folder.FlowLabel(prev)} (Alt+PgUp)" : "First document of the flow";
        FlowNextButton.ToolTip = next != null ? $"Next: {_folder.FlowLabel(next)} (Alt+PgDn)" : "Last document of the flow";
    }

    private async void FlowPrev_Click(object sender, RoutedEventArgs e) => await NavigateFlow(previous: true);

    private async void FlowNext_Click(object sender, RoutedEventArgs e) => await NavigateFlow(previous: false);

    /// <summary>Footer link of the page; anything but "prev"/"next" is ignored.</summary>
    private Task HandleFlowMessage(string dir) => dir switch
    {
        "prev" => NavigateFlow(previous: true),
        "next" => NavigateFlow(previous: false),
        _ => Task.CompletedTask,
    };

    /// <summary>Opens the neighbor in the Flow; a navigation, so it enters the history.</summary>
    private async Task NavigateFlow(bool previous)
    {
        if (!IsFlowFooterActive) return;

        var (prev, next) = _folder.FlowNeighbors(_currentFilePath);
        var target = previous ? prev : next;
        if (target == null) return;

        if (!File.Exists(target))
        {
            StatusLabel.Text = $"{Path.GetFileName(target)} no longer exists — press F5 to refresh";
            return;
        }

        PushHistory();
        await OpenMarkdownFile(target);
    }

    #endregion

    #region Reversa archive

    // Feature 011: "Archive extraction" and "Restore extraction". All disk
    // writes are in ReversaArchiveService; this region asks, releases the
    // open document, runs the service off the UI thread and applies the result.

    /// <summary>"⋯" visible only in Reversa folders; each item enabled by the last scan (RF-01, D-13, D-18).</summary>
    private void UpdateReversaActions()
    {
        if (_folder.Reversa is not { } project)
        {
            ReversaActionsButton.Visibility = Visibility.Collapsed;
            return;
        }

        ReversaActionsButton.Visibility = Visibility.Visible;
        ReversaActionsButton.IsEnabled = !_archiveOperationRunning;

        var flowCount = project.FlowDocuments.Count;
        ExportFlowItem.IsEnabled = flowCount > 0 && !_flowExportRunning;
        ExportFlowItem.ToolTip = _flowExportRunning ? "Export in progress"
            : flowCount == 0 ? "The flow has no documents"
            : $"{(flowCount == 1 ? "1 document" : $"{flowCount} documents")} in stage folders, with an index.html to browse them";

        var status = project.Archive;
        ArchiveExtractionItem.IsEnabled = status.CanArchive;
        ArchiveExtractionItem.ToolTip = status.CanArchive
            ? $"Move the current extraction to {ReversaArchiveService.ArchiveFolderName}/"
            : "No extraction to archive";
        RestoreExtractionItem.IsEnabled = status.ArchiveCount > 0;
        RestoreExtractionItem.ToolTip = status.ArchiveCount == 0
            ? "No archived extraction"
            : status.ValidArchiveCount == 1 ? "1 archive can be restored" : $"{status.ValidArchiveCount} archives can be restored";
    }

    private void ReversaActionsButton_Click(object sender, RoutedEventArgs e)
    {
        UpdateReversaActions();
        ReversaMenu.PlacementTarget = ReversaActionsButton;
        ReversaMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        ReversaMenu.IsOpen = true;
    }

    private async void ArchiveExtraction_Click(object sender, RoutedEventArgs e)
    {
        if (_archiveOperationRunning || _folder.Reversa == null || _folder.RootFolder is not { } root) return;

        ArchivePlan plan;
        try
        {
            var now = DateTime.Now;
            plan = await Task.Run(() => ReversaArchiveService.PlanArchive(root, now));
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Cannot archive: {ex.Message}", "MDViewer - Error",
                MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        if (plan.Error != null)
        {
            MessageBox.Show(this, plan.Error, "MDViewer — Archive extraction", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (!plan.HasExtraction)
        {
            MessageBox.Show(this, "No extraction to archive.", "MDViewer — Archive extraction",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        // OK/Cancel with Cancel as default: Enter and Esc both cancel (D-14).
        var answer = MessageBox.Show(this, BuildArchiveConfirmation(root, plan), "MDViewer — Archive extraction",
            MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel);
        if (answer != MessageBoxResult.OK)
        {
            StatusLabel.Text = "Archiving cancelled";
            return;
        }

        var previousFile = ReleaseDocumentForMove("Archiving…");
        ArchiveOutcome outcome;
        try
        {
            outcome = await Task.Run(() => ReversaArchiveService.Archive(root, DateTime.Now));
        }
        catch (Exception ex)
        {
            outcome = ArchiveOutcome.Failed($"Archiving failed: {ex.Message}");
        }
        await ApplyMoveOutcome(root, outcome, previousFile, archived: true);
    }

    private async void RestoreExtraction_Click(object sender, RoutedEventArgs e)
    {
        if (_archiveOperationRunning || _folder.Reversa == null || _folder.RootFolder is not { } root) return;

        IReadOnlyList<ArchiveEntry> archives;
        try
        {
            archives = await Task.Run(() => ReversaArchiveService.ListArchives(root));
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Cannot read {ReversaArchiveService.ArchiveFolderName}:\n{ex.Message}",
                "MDViewer - Error", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        var window = new RestoreArchiveWindow(root, archives) { Owner = this };
        if (window.ShowDialog() != true || window.SelectedArchive is not { } chosen)
        {
            StatusLabel.Text = "Restore cancelled";
            return;
        }

        var previousFile = ReleaseDocumentForMove("Restoring…");
        ArchiveOutcome outcome;
        try
        {
            outcome = await Task.Run(() => ReversaArchiveService.Restore(root, chosen.FullPath, DateTime.Now));
        }
        catch (Exception ex)
        {
            outcome = ArchiveOutcome.Failed($"Restoring failed: {ex.Message}");
        }
        await ApplyMoveOutcome(root, outcome, previousFile, archived: false);
    }

    /// <summary>RN-06: what moves, how many files, where to, and the effect on the next /reversa.</summary>
    private static string BuildArchiveConfirmation(string root, ArchivePlan plan)
    {
        var text = new StringBuilder("Archive the current extraction?\n\n");
        if (plan.Items.Count == 0)
        {
            text.AppendLine(ArchiveText.NoFoldersToMove);
            text.AppendLine($"Destination: {plan.Destination}");
        }
        else
        {
            text.AppendLine($"These items move to {plan.Destination} ({ArchiveText.Files(plan.FileCount)}):");
            text.Append(ArchiveText.ItemLines(root, plan.Items));
        }
        if (plan.IsUnfinished)
            text.AppendLine().AppendLine(ArchiveText.NotFinished);
        text.AppendLine();
        text.Append("Nothing is deleted. The extraction progress in .reversa/state.json is reset, " +
                    "so the next /reversa starts a new extraction from scratch.");
        return text.ToString();
    }

    /// <summary>
    /// Before moving: drops the file watcher and debounce timer (they hold the
    /// document's folder), disables "⋯" and shows the operation placeholder
    /// (D-16). Returns the document that was open.
    /// </summary>
    private string? ReleaseDocumentForMove(string placeholder)
    {
        var previousFile = _currentFilePath;
        _archiveOperationRunning = true;
        ReversaActionsButton.IsEnabled = false;

        ShowPlaceholder($"# {placeholder}\n\nPlease wait.");
        try { WebView.CoreWebView2?.ClearVirtualHostNameToFolderMapping(DocumentVirtualHost); }
        catch { /* not mapped yet */ }
        StatusLabel.Text = placeholder;
        return previousFile;
    }

    /// <summary>
    /// After the service ran (D-16, D-17). Success, in this order: remap the
    /// history, reload the tree (like F5), reopen the document at its new
    /// path, then status bar and message. Failure: reload, reopen the original
    /// document and show the error (with any stranded items).
    /// </summary>
    private async Task ApplyMoveOutcome(string root, ArchiveOutcome outcome, string? previousFile, bool archived)
    {
        try
        {
            // Another folder was opened meanwhile: only report.
            var sameRoot = string.Equals(_folder.RootFolder, root, StringComparison.OrdinalIgnoreCase);

            if (outcome.Success)
            {
                if (sameRoot)
                {
                    _history.Remap(p => ReversaArchiveService.MapPath(outcome.PathMap, p));
                    BackButton.IsEnabled = _history.CanGoBack;
                    await RefreshFolderTree();
                    await ReopenAfterMove(previousFile != null
                        ? ReversaArchiveService.MapPath(outcome.PathMap, previousFile)
                        : null);
                }
                StatusLabel.Text = archived ? "Extraction archived" : "Extraction restored";
                MessageBox.Show(this, BuildOutcomeText(root, outcome, archived), "MDViewer",
                    MessageBoxButton.OK, MessageBoxImage.Information);
            }
            else
            {
                if (sameRoot)
                {
                    await RefreshFolderTree();
                    await ReopenAfterMove(previousFile);
                }
                StatusLabel.Text = archived ? "Archiving failed" : "Restoring failed";
                MessageBox.Show(this, outcome.Error ?? "The operation failed.", "MDViewer - Error",
                    MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
        finally
        {
            _archiveOperationRunning = false;
            UpdateReversaActions();
        }
    }

    private async Task ReopenAfterMove(string? path)
    {
        if (path != null && File.Exists(path))
            await OpenMarkdownFile(path);
        else
            ShowPlaceholder(ChooseFileMarkdown);
    }

    private static string BuildOutcomeText(string root, ArchiveOutcome outcome, bool archived)
    {
        static string Rel(string root, string path) =>
            Path.GetRelativePath(root, path).Replace(Path.DirectorySeparatorChar, '/') + "/";

        var text = new StringBuilder();
        if (archived)
        {
            text.AppendLine("The extraction was archived to:");
            text.AppendLine(outcome.ArchivePath != null ? Rel(root, outcome.ArchivePath) : "?");
            text.AppendLine();
            text.Append("The next /reversa starts a new extraction from scratch.");
        }
        else
        {
            text.AppendLine("The extraction was restored from:");
            text.Append(outcome.ArchivePath != null ? Rel(root, outcome.ArchivePath) : "?");
            if (outcome.PreviousArchivePath != null)
            {
                text.AppendLine().AppendLine();
                text.AppendLine("The previous extraction was archived to:");
                text.Append(Rel(root, outcome.PreviousArchivePath));
            }
        }

        if (outcome.Warnings.Count > 0)
        {
            text.AppendLine().AppendLine();
            text.AppendLine("Warnings:");
            foreach (var warning in outcome.Warnings)
                text.AppendLine($"• {warning}");
        }
        return text.ToString().TrimEnd();
    }

    #endregion

    #region Drag and Drop

    /// <summary>First dropped item, when it is a folder or a Markdown file.</summary>
    private static string? GetDroppedItem(DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return null;
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] { Length: > 0 } items) return null;

        return IsSupportedDropPath(items[0]) ? items[0] : null;
    }

    private static bool IsSupportedDropPath(string path) =>
        Directory.Exists(path) || (FolderTreeService.IsMarkdownFile(path) && File.Exists(path));

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = GetDroppedItem(e) != null ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private async void Window_Drop(object sender, DragEventArgs e)
    {
        var item = GetDroppedItem(e);
        // Report Copy (never Move): a Move result can make the drag source
        // (e.g. Explorer) delete the original file.
        e.Effects = item != null ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
        if (item != null)
            await OpenDroppedPath(item);
    }

    /// <summary>A dropped folder opens as the root folder; a Markdown file as a document.</summary>
    private async Task OpenDroppedPath(string path)
    {
        Activate();
        if (Directory.Exists(path))
            await OpenFolder(path);
        else if (FolderTreeService.IsMarkdownFile(path) && File.Exists(path))
            await OpenUserFile(path);
    }

    /// <summary>
    /// Local path of a file:// URL (a file or folder dropped on the document),
    /// or null for any other URL.
    /// </summary>
    private static string? TryGetDroppedPath(string? uri)
    {
        if (uri == null || !uri.StartsWith("file:", StringComparison.OrdinalIgnoreCase)) return null;
        try
        {
            var u = new Uri(uri);
            return u.IsFile ? Path.GetFullPath(u.LocalPath) : null;
        }
        catch
        {
            return null;
        }
    }

    #endregion

    #region Tree Panel Layout

    private ColumnDefinition TreeColumn => _treeOnLeft ? LeftColumn : RightColumn;

    private void ApplyTreeLayout(bool treeOnLeft, double treeWidth)
    {
        _treeOnLeft = treeOnLeft;
        var treeColumn = treeOnLeft ? LeftColumn : RightColumn;
        var viewerColumn = treeOnLeft ? RightColumn : LeftColumn;

        treeColumn.Width = new GridLength(Math.Max(treeWidth, TreeMinWidth));
        treeColumn.MinWidth = TreeMinWidth;
        viewerColumn.Width = new GridLength(1, GridUnitType.Star);
        viewerColumn.MinWidth = ViewerMinWidth;

        Grid.SetColumn(TreePanel, treeOnLeft ? 0 : 2);
        Grid.SetColumn(WebView, treeOnLeft ? 2 : 0);

        MoveTreeButton.ToolTip = treeOnLeft ? "Move panel to the right" : "Move panel to the left";
    }

    private void MoveTree_Click(object sender, RoutedEventArgs e)
    {
        ApplyTreeLayout(!_treeOnLeft, TreeColumn.ActualWidth);
        SettingsService.TreeOnLeft = _treeOnLeft;
    }

    #endregion

    #region Flow export

    // Flow export (feature 018): the Flow documents in a ZIP with an offline
    // index.html. FlowExportService only reads the folder; the one file written
    // is the ZIP at the place the user picks.

    private bool _flowExportRunning;

    private async void ExportFlow_Click(object sender, RoutedEventArgs e)
    {
        if (_flowExportRunning || _folder.Reversa is not { } project || project.FlowDocuments.Count == 0) return;

        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Export flow as ZIP",
            Filter = "ZIP archive (*.zip)|*.zip",
            DefaultExt = ".zip",
            AddExtension = true,
            OverwritePrompt = true,
            FileName = FlowExportService.DefaultFileName(project, DateTime.Now)
        };
        if (dialog.ShowDialog(this) != true) return;
        var zipPath = dialog.FileName;

        _flowExportRunning = true;
        UpdateReversaActions();
        StatusLabel.Text = "Exporting flow…";
        try
        {
            var result = await Task.Run(() => FlowExportService.Export(project, zipPath));
            var summary = result.Documents == 1 ? "1 document" : $"{result.Documents} documents";
            StatusLabel.Text = $"Flow exported — {summary}";

            var text = new StringBuilder($"Exported {summary}");
            if (result.Files > 0) text.Append(result.Files == 1 ? " and 1 image" : $" and {result.Files} images");
            text.Append($" to:\n{zipPath}\n\nExtract the ZIP and open {FlowExportService.IndexFile} to browse it.");
            if (result.Unreadable > 0)
                text.Append($"\n\n{result.Unreadable} could not be read and appear as an error page.");
            text.Append("\n\nShow the file in Explorer?");
            var answer = MessageBox.Show(this, text.ToString(), "MDViewer — Export flow",
                MessageBoxButton.YesNo, result.Unreadable > 0 ? MessageBoxImage.Warning : MessageBoxImage.Information);
            if (answer == MessageBoxResult.Yes)
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{zipPath}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            StatusLabel.Text = "Flow export failed";
            MessageBox.Show(this, $"Failed to export the flow:\n{ex.Message}",
                "MDViewer - Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            _flowExportRunning = false;
            UpdateReversaActions();
        }
    }

    #endregion

    #region Open in Browser

    // Open in Browser (feature 016): the document as rendered by the viewer,
    // written to %TEMP%\MDViewer_Browser (never next to the document) and
    // opened with the Windows default app for .html, like http links.

    private void UpdateOpenInBrowser()
    {
        var enabled = _currentFilePath != null;
        OpenInBrowserButton.IsEnabled = enabled;
        OpenInBrowserMenuItem.IsEnabled = enabled;
    }

    private async void OpenInBrowser_Click(object sender, RoutedEventArgs e) => await OpenInBrowser();

    private async Task OpenInBrowser()
    {
        if (_currentFilePath is not { } filePath) return;
        var fileName = Path.GetFileName(filePath);

        try
        {
            var markdown = await File.ReadAllTextAsync(filePath);
            var mermaidPath = Path.Combine(_assetsFolder ?? Path.Combine(Path.GetTempPath(), "MDViewer_Assets"),
                "mermaid.min.js");
            var html = _renderService.RenderForBrowser(markdown, _themeService.IsDarkTheme, filePath, mermaidPath);

            var exportFolder = Path.Combine(Path.GetTempPath(), BrowserExport.FolderName);
            Directory.CreateDirectory(exportFolder);
            var pagePath = BrowserExport.PathFor(exportFolder, filePath);
            await File.WriteAllTextAsync(pagePath, html, new UTF8Encoding(false));

            Process.Start(new ProcessStartInfo(pagePath) { UseShellExecute = true });
            StatusLabel.Text = $"Opened in browser — {fileName}";
        }
        catch (Exception ex)
        {
            StatusLabel.Text = "Could not open in browser";
            MessageBox.Show(this, $"Failed to open {fileName} in the browser:\n{ex.Message}",
                "MDViewer - Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    #endregion

    #region Fullscreen

    // Fullscreen (feature 015): only the menu and the toolbar stay; the tree
    // panel, the splitter and the status bar are hidden. Layout only: the
    // window keeps its size and state, and the mode is not remembered.

    private void Fullscreen_Click(object sender, RoutedEventArgs e) =>
        SetFullscreen(!_fullscreen.IsActive);

    private void SetFullscreen(bool on)
    {
        if (on)
        {
            if (!_fullscreen.Enter(TreeColumn.ActualWidth)) return;
            TreePanel.Visibility = Visibility.Collapsed;
            TreeSplitter.Visibility = Visibility.Collapsed;
            StatusBar.Visibility = Visibility.Collapsed;
            TreeColumn.MinWidth = 0;
            TreeColumn.Width = new GridLength(0);
        }
        else
        {
            if (_fullscreen.Exit() is not double width) return;
            TreePanel.Visibility = Visibility.Visible;
            TreeSplitter.Visibility = Visibility.Visible;
            StatusBar.Visibility = Visibility.Visible;
            ApplyTreeLayout(_treeOnLeft, width);
        }

        FullscreenMenuItem.IsChecked = on;
        FullscreenButton.ToolTip = on ? "Exit fullscreen (F11 or Esc)" : "Fullscreen (F11)";
        System.Windows.Automation.AutomationProperties.SetName(FullscreenButton, on ? "Exit fullscreen" : "Fullscreen");
    }

    #endregion

    #region Zoom

    private void UpdateZoom()
    {
        if (!_webViewReady) return;
        WebView.ZoomFactor = _zoom.Factor;
        ZoomLabel.Text = _zoom.Label;
        ZoomInButton.IsEnabled = _zoom.CanZoomIn;
        ZoomOutButton.IsEnabled = _zoom.CanZoomOut;
    }

    private void ZoomIn_Click(object sender, RoutedEventArgs e)
    {
        if (_zoom.ZoomIn()) UpdateZoom();
    }

    private void ZoomOut_Click(object sender, RoutedEventArgs e)
    {
        if (_zoom.ZoomOut()) UpdateZoom();
    }

    private void ZoomReset_Click(object sender, RoutedEventArgs e)
    {
        if (_zoom.Reset()) UpdateZoom();
    }

    #endregion

    #region Theme

    private async void OnThemeChanged(object? sender, bool isDark)
    {
        // Restyle the WPF interface (toolbar, tree, status, dialogs, title bar)
        // and re-render the current file or placeholder with the new theme
        await Dispatcher.InvokeAsync(async () =>
        {
            ThemeApplier.Apply(isDark);
            if (!_webViewReady) return;

            ApplyWebViewColorScheme(isDark);

            if (_currentFilePath != null)
                await OpenMarkdownFile(_currentFilePath);
            else if (_reversaPage == ReversaPage.Map)
                ShowMap();
            else if (_reversaPage == ReversaPage.Status)
                ShowStatus();
            else if (_placeholderMarkdown != null)
                ShowPlaceholder(_placeholderMarkdown);
        });
    }

    #endregion

    #region Theme selector

    /// <summary>
    /// Scrollbars and other built-in parts of the page follow the app's theme,
    /// not the Windows one (which may differ when a fixed theme is chosen).
    /// </summary>
    private void ApplyWebViewColorScheme(bool isDark)
    {
        try
        {
            WebView.CoreWebView2.Profile.PreferredColorScheme = isDark
                ? CoreWebView2PreferredColorScheme.Dark
                : CoreWebView2PreferredColorScheme.Light;
        }
        catch { /* older runtime without the setting: keep the default */ }
    }

    private void ThemeButton_Click(object sender, RoutedEventArgs e)
    {
        ThemeLightItem.IsChecked = _themeService.Mode == AppThemeMode.Light;
        ThemeDarkItem.IsChecked = _themeService.Mode == AppThemeMode.Dark;
        ThemeSystemItem.IsChecked = _themeService.Mode == AppThemeMode.System;

        ThemeMenu.PlacementTarget = ThemeButton;
        ThemeMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        ThemeMenu.IsOpen = true;
    }

    private void ThemeMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: string tag } && Enum.TryParse<AppThemeMode>(tag, out var mode))
        {
            _themeService.SetMode(mode);
            StatusLabel.Text = mode switch
            {
                AppThemeMode.Light => "Theme: light",
                AppThemeMode.Dark => "Theme: dark",
                _ => "Theme: system setting",
            };
        }
    }

    #endregion

    #region Keyboard Shortcuts

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift) && e.Key == Key.O)
        {
            _ = ShowOpenFileDialog();
            e.Handled = true;
            return;
        }

        if (Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift) && e.Key == Key.B)
        {
            _ = OpenInBrowser();
            e.Handled = true;
            return;
        }

        if (Keyboard.Modifiers == ModifierKeys.Alt && e.SystemKey == Key.Left)
        {
            NavigateBack_Click(sender, e);
            e.Handled = true;
            return;
        }

        if (Keyboard.Modifiers == ModifierKeys.Alt && e.SystemKey is Key.PageUp or Key.PageDown)
        {
            _ = NavigateFlow(previous: e.SystemKey == Key.PageUp);
            e.Handled = true;
            return;
        }

        if (Keyboard.Modifiers == ModifierKeys.None && e.Key == Key.F5)
        {
            _ = RefreshFolderTree();
            e.Handled = true;
            return;
        }

        if (Keyboard.Modifiers == ModifierKeys.None && e.Key == Key.F11)
        {
            SetFullscreen(!_fullscreen.IsActive);
            e.Handled = true;
            return;
        }

        // Esc only leaves the mode; outside it the key is left alone.
        if (Keyboard.Modifiers == ModifierKeys.None && e.Key == Key.Escape && _fullscreen.IsActive)
        {
            SetFullscreen(false);
            e.Handled = true;
            return;
        }

        if (Keyboard.Modifiers != ModifierKeys.Control) return;

        switch (e.Key)
        {
            case Key.O:
                _ = ShowOpenFolderDialog();
                e.Handled = true;
                break;
            case Key.OemPlus or Key.Add:
                if (_zoom.ZoomIn()) UpdateZoom();
                e.Handled = true;
                break;
            case Key.OemMinus or Key.Subtract:
                if (_zoom.ZoomOut()) UpdateZoom();
                e.Handled = true;
                break;
            case Key.D0 or Key.NumPad0:
                if (_zoom.Reset()) UpdateZoom();
                e.Handled = true;
                break;
        }
    }

    #endregion

    private void Window_Closing(object sender, System.ComponentModel.CancelEventArgs e)
    {
        // In fullscreen the column is hidden (0): store the width from before.
        var treeWidth = _fullscreen.WidthToPersist(TreeColumn.ActualWidth);
        if (treeWidth > 0)
            SettingsService.TreeWidth = treeWidth;

        _fileWatcher?.Dispose();
        _debounceTimer?.Dispose();
        _themeService.Dispose();
    }
}
