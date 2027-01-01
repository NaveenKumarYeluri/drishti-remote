using DrishtiRemote.Core.Platform;
using DrishtiRemote.Core.Protocol;

namespace DrishtiRemote.Platform.Linux;

/// <summary>
/// Wayland/wlroots screen capture through the <c>grim</c> command-line tool
/// (<c>grim -t ppm -</c>). GNOME/KDE Shell without a wlroots-compatible screenshot tool require
/// the xdg-desktop-portal + PipeWire screencast path, which is not implemented yet. The combined
/// output layout is exposed as one display.
/// </summary>
public sealed class GrimScreenCapture : IScreenCapture
{
    private readonly object _gate = new();
    private DisplayInfo? _cachedDisplay;
    private DateTimeOffset _cachedAtUtc;

    public string? LastError { get; private set; }

    public IReadOnlyList<DisplayInfo> GetDisplays()
    {
        lock (_gate)
        {
            if (_cachedDisplay is not null && DateTimeOffset.UtcNow - _cachedAtUtc < TimeSpan.FromSeconds(10))
            {
                return [_cachedDisplay];
            }
        }

        var image = RunGrim(out var error);
        if (image is null)
        {
            LastError = error ?? "grim did not return an image.";
            lock (_gate)
            {
                if (_cachedDisplay is not null)
                {
                    return [_cachedDisplay];
                }
            }

            return [];
        }

        var display = new DisplayInfo
        {
            Index = 0,
            Name = "Wayland",
            X = 0,
            Y = 0,
            Width = image.Value.Width,
            Height = image.Value.Height,
            Primary = true,
        };
        lock (_gate)
        {
            _cachedDisplay = display;
            _cachedAtUtc = DateTimeOffset.UtcNow;
        }

        LastError = null;
        return [display];
    }

    public CapturedScreen? Capture(DisplayInfo display, int jpegQuality, double scale, bool includeCursor = true)
    {
        ArgumentNullException.ThrowIfNull(display);
        var image = RunGrim(out var error);
        if (image is null)
        {
            LastError = error ?? "grim did not return an image.";
            return null;
        }

        var ppm = image.Value;
        var screen = new DisplayInfo
        {
            Index = 0,
            Name = "Wayland",
            X = 0,
            Y = 0,
            Width = ppm.Width,
            Height = ppm.Height,
            Primary = true,
        };
        lock (_gate)
        {
            _cachedDisplay = screen;
            _cachedAtUtc = DateTimeOffset.UtcNow;
        }

        var hash = LinuxFrameEncoder.HashBgra(ppm.Bgra);
        LastError = null;
        return LinuxFrameEncoder.Encode(ppm.Bgra, ppm.Width, ppm.Height, 0, 0, jpegQuality, scale, hash);
    }

    public void Dispose()
    {
    }

    private static PpmImage? RunGrim(out string? error)
    {
        error = null;
        try
        {
            var startInfo = new System.Diagnostics.ProcessStartInfo
            {
                FileName = "grim",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            startInfo.ArgumentList.Add("-t");
            startInfo.ArgumentList.Add("ppm");
            startInfo.ArgumentList.Add("-");
            using var process = System.Diagnostics.Process.Start(startInfo);
            if (process is null)
            {
                error = "Could not start grim.";
                return null;
            }

            using var output = new MemoryStream();
            var stdoutTask = process.StandardOutput.BaseStream.CopyToAsync(output);
            var stderrTask = process.StandardError.ReadToEndAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try
            {
                process.WaitForExitAsync(timeout.Token).GetAwaiter().GetResult();
            }
            catch (OperationCanceledException)
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch
                {
                    // ignored
                }

                error = "grim timed out.";
                return null;
            }

            try
            {
                Task.WhenAll(stdoutTask, stderrTask).Wait(TimeSpan.FromSeconds(2));
            }
            catch
            {
                // Stream completion noise is handled by exit code / parse failure.
            }

            if (process.ExitCode != 0)
            {
                var stderr = stderrTask.IsCompletedSuccessfully ? stderrTask.Result.Trim() : string.Empty;
                error = string.IsNullOrWhiteSpace(stderr)
                    ? $"grim exited with code {process.ExitCode}."
                    : $"grim failed: {stderr}";
                return null;
            }

            var data = output.ToArray();
            if (!PpmParser.TryParse(data, out var image))
            {
                error = "grim returned an unexpected or empty PPM image. Is a wlroots-compatible Wayland compositor running?";
                return null;
            }

            return image;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            error = "grim was not found in PATH. Install grim (for example the wlroots screenshot tool) to capture Wayland screens.";
            return null;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return null;
        }
    }
}
