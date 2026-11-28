using System.Windows;

namespace MDViewer.ViewModels;

/// <summary>
/// Startup placement of the main window. The XAML size (1000×900) is taller
/// than the work area of common setups (1080p at 125% gives 816 DIPs; 1366×768
/// even less), and WPF's CenterScreen does not shrink the window: it centered
/// it with the title bar above the top of the screen.
/// </summary>
public static class WindowPlacement
{
    /// <summary>
    /// Shrinks the requested size to the work area (never enlarges it) and
    /// centers the result in that area. All values in the same units (DIPs).
    /// </summary>
    public static Rect FitAndCenter(Rect workArea, double width, double height)
    {
        var w = Math.Max(0, Math.Min(width, workArea.Width));
        var h = Math.Max(0, Math.Min(height, workArea.Height));
        return new Rect(
            workArea.Left + (workArea.Width - w) / 2,
            workArea.Top + (workArea.Height - h) / 2,
            w, h);
    }
}
