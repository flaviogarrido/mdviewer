using System.Windows;
using MDViewer.ViewModels;

namespace MDViewer.Tests;

public class WindowPlacementTests
{
    [Fact]
    public void Shrinks_a_window_taller_than_the_work_area_and_keeps_it_inside()
    {
        // Regression: 1920×1080 at 125% leaves 1536×816 DIPs; the 1000×900
        // window was centered with its top at -42.
        var work = new Rect(0, 0, 1536, 816);

        var bounds = WindowPlacement.FitAndCenter(work, 1000, 900);

        Assert.Equal(new Rect(268, 0, 1000, 816), bounds);
        Assert.True(work.Contains(bounds));
    }

    [Fact]
    public void Keeps_a_size_that_fits_and_centers_it()
    {
        var bounds = WindowPlacement.FitAndCenter(new Rect(0, 0, 1920, 1040), 1000, 900);

        Assert.Equal(new Rect(460, 70, 1000, 900), bounds);
    }

    [Fact]
    public void Never_enlarges_and_respects_the_work_area_origin()
    {
        // Secondary monitor left of the primary, taskbar on top.
        var work = new Rect(-1280, 40, 1280, 984);

        var bounds = WindowPlacement.FitAndCenter(work, 1000, 900);

        Assert.Equal(new Rect(-1140, 82, 1000, 900), bounds);
    }

    [Fact]
    public void Shrinks_both_dimensions_on_a_small_screen()
    {
        var work = new Rect(0, 0, 683, 344); // 1366×768 at 200%, taskbar included

        var bounds = WindowPlacement.FitAndCenter(work, 1000, 900);

        Assert.Equal(work, bounds);
    }
}
