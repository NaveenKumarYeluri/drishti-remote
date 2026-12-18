using Avalonia;
using Avalonia.Controls;

namespace DrishtiRemote.App.Services;

/// <summary>Keeps startup windows inside the usable desktop area (especially on small or scaled laptops).</summary>
internal static class WindowSizing
{
    // Leave room for window borders/title bar when Width/Height describe the client area.
    private const double EdgeMargin = 64;

    public static void FitToWorkingArea(Window window)
    {
        var screen = window.Screens.Primary ?? window.Screens.All.FirstOrDefault();
        if (screen is null)
        {
            return;
        }

        var scaling = screen.Scaling > 0 ? screen.Scaling : 1;
        var workingWidth = screen.WorkingArea.Width / scaling;
        var workingHeight = screen.WorkingArea.Height / scaling;

        // If even the minimum window cannot fit, let the OS maximize it so the title-bar buttons stay reachable.
        if (workingWidth <= window.MinWidth + EdgeMargin || workingHeight <= window.MinHeight + EdgeMargin)
        {
            window.WindowState = WindowState.Maximized;
            return;
        }

        var preferredWidth = double.IsNaN(window.Width) ? window.MinWidth : window.Width;
        var preferredHeight = double.IsNaN(window.Height) ? window.MinHeight : window.Height;

        window.Width = Math.Min(preferredWidth, workingWidth - EdgeMargin);
        window.Height = Math.Min(preferredHeight, workingHeight - EdgeMargin);
    }
}
