using System.Runtime.InteropServices;
using DrishtiRemote.Core.Protocol;
using DrishtiRemote.Platform.Windows.Win32;

namespace DrishtiRemote.Platform.Windows;

/// <summary>Enumerates physical displays in virtual-desktop coordinates (negative coordinates allowed).</summary>
public static class DisplayEnumerator
{
    public static IReadOnlyList<DisplayInfo> GetDisplays()
    {
        var raw = new List<(NativeMethods.RECT Rect, string Name, bool Primary)>();
        NativeMethods.MonitorEnumProc callback = (IntPtr monitor, IntPtr _, ref NativeMethods.RECT _, IntPtr _) =>
        {
            var info = new NativeMethods.MONITORINFOEX
            {
                cbSize = Marshal.SizeOf<NativeMethods.MONITORINFOEX>(),
                szDevice = string.Empty,
            };
            if (NativeMethods.GetMonitorInfo(monitor, ref info))
            {
                var rect = info.rcMonitor;
                if (rect.Width > 0 && rect.Height > 0)
                {
                    raw.Add((rect, info.szDevice ?? string.Empty, (info.dwFlags & NativeMethods.MONITORINFOF_PRIMARY) != 0));
                }
            }

            return true;
        };

        if (!NativeMethods.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, callback, IntPtr.Zero) && raw.Count == 0)
        {
            // Fall back to the primary screen bounds if monitor enumeration is unavailable.
            var width = NativeMethods.GetSystemMetrics(0);
            var height = NativeMethods.GetSystemMetrics(1);
            if (width > 0 && height > 0)
            {
                raw.Add((new NativeMethods.RECT { Left = 0, Top = 0, Right = width, Bottom = height }, "DISPLAY", true));
            }
        }

        var ordered = raw
            .OrderByDescending(m => m.Primary)
            .ThenBy(m => m.Rect.Left)
            .ThenBy(m => m.Rect.Top)
            .ToList();

        var displays = new List<DisplayInfo>(ordered.Count);
        for (var i = 0; i < ordered.Count; i++)
        {
            var (rect, name, primary) = ordered[i];
            displays.Add(new DisplayInfo
            {
                Index = i,
                Name = string.IsNullOrWhiteSpace(name) ? $"DISPLAY{i + 1}" : name,
                X = rect.Left,
                Y = rect.Top,
                Width = rect.Width,
                Height = rect.Height,
                Primary = primary || (ordered.Count > 0 && i == 0 && ordered.All(m => !m.Primary)),
            });
        }

        return displays;
    }

    internal static NativeMethods.RECT GetVirtualScreenBounds()
    {
        var x = NativeMethods.GetSystemMetrics(NativeMethods.SM_XVIRTUALSCREEN);
        var y = NativeMethods.GetSystemMetrics(NativeMethods.SM_YVIRTUALSCREEN);
        var w = NativeMethods.GetSystemMetrics(NativeMethods.SM_CXVIRTUALSCREEN);
        var h = NativeMethods.GetSystemMetrics(NativeMethods.SM_CYVIRTUALSCREEN);
        if (w <= 0 || h <= 0)
        {
            w = Math.Max(1, NativeMethods.GetSystemMetrics(0));
            h = Math.Max(1, NativeMethods.GetSystemMetrics(1));
            x = 0;
            y = 0;
        }

        return new NativeMethods.RECT { Left = x, Top = y, Right = x + w, Bottom = y + h };
    }
}
