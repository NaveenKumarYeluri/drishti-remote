using System.Text;
using DrishtiRemote.Core.Platform;

namespace DrishtiRemote.Platform.Linux;

/// <summary>
/// Linux clipboard text access through the standard command-line clipboard tools
/// (wl-clipboard on Wayland, xclip/xsel on X11). Images and copied files are not implemented
/// yet and use the Core interface defaults (no sync).
/// </summary>
public sealed class LinuxClipboard : IClipboardAccess
{
    private const int MaxTextBytes = 4 * 1024 * 1024;

    public string? GetText()
    {
        var session = LinuxSession.Current;
        var candidates = new List<(string File, string[] Args)>();
        if (session.Kind == LinuxDesktopKind.Wayland)
        {
            candidates.Add(("wl-paste", ["--no-newline"]));
            candidates.Add(("wl-paste", []));
        }

        candidates.Add(("xclip", ["-selection", "clipboard", "-o"]));
        candidates.Add(("xsel", ["--clipboard", "--output"]));

        foreach (var (file, args) in candidates)
        {
            if (!TryRun(file, args, null, out var stdout) || stdout.Length == 0)
            {
                if (stdout.Length == 0 && file is "wl-paste" or "xclip" or "xsel")
                {
                    // An empty clipboard returns empty output with exit code 0; that is a valid result.
                    continue;
                }

                continue;
            }

            if (stdout.Length > MaxTextBytes)
            {
                stdout = stdout[..MaxTextBytes];
            }

            try
            {
                return Encoding.UTF8.GetString(stdout);
            }
            catch
            {
                return null;
            }
        }

        return null;
    }

    public bool SetText(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length > 4 * 1024 * 1024)
        {
            text = text[..(4 * 1024 * 1024)];
        }

        var session = LinuxSession.Current;
        var candidates = new List<(string File, string[] Args)>();
        if (session.Kind == LinuxDesktopKind.Wayland)
        {
            candidates.Add(("wl-copy", []));
        }

        candidates.Add(("xclip", ["-selection", "clipboard", "-in"]));
        candidates.Add(("xsel", ["--clipboard", "--input"]));

        foreach (var (file, args) in candidates)
        {
            if (TryRun(file, args, text, out _))
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryRun(string file, string[] args, string? stdin, out byte[] stdout)
    {
        stdout = [];
        try
        {
            var startInfo = new System.Diagnostics.ProcessStartInfo
            {
                FileName = file,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = stdin is not null,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            foreach (var arg in args)
            {
                startInfo.ArgumentList.Add(arg);
            }

            using var process = System.Diagnostics.Process.Start(startInfo);
            if (process is null)
            {
                return false;
            }

            using var output = new MemoryStream();
            var stdoutTask = CopyBoundedAsync(process.StandardOutput.BaseStream, output, MaxTextBytes);
            var stderrTask = DrainBoundedAsync(process.StandardError.BaseStream);

            if (stdin is not null)
            {
                var input = Encoding.UTF8.GetBytes(stdin);
                process.StandardInput.BaseStream.Write(input);
                process.StandardInput.Close();
            }

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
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

                return false;
            }

            try
            {
                Task.WhenAll(stdoutTask, stderrTask).Wait(TimeSpan.FromMilliseconds(1000));
            }
            catch
            {
                // Ignore stream completion noise after timeout.
            }

            if (process.ExitCode != 0)
            {
                return false;
            }

            stdout = output.ToArray();
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static async Task CopyBoundedAsync(Stream source, MemoryStream destination, int maxBytes)
    {
        var buffer = new byte[16 * 1024];
        var total = 0;
        int read;
        while ((read = await source.ReadAsync(buffer).ConfigureAwait(false)) > 0)
        {
            var remaining = maxBytes - total;
            if (remaining > 0)
            {
                var toWrite = Math.Min(remaining, read);
                destination.Write(buffer, 0, toWrite);
                total += toWrite;
            }
        }
    }

    private static async Task DrainBoundedAsync(Stream source)
    {
        var buffer = new byte[4096];
        while (await source.ReadAsync(buffer).ConfigureAwait(false) > 0)
        {
            // Discard stderr without buffering unbounded output so the child never blocks on a full pipe.
        }
    }
}
