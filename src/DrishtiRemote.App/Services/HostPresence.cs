using System.Security.Cryptography;
using System.Text;
using DrishtiRemote.Core.Services;

namespace DrishtiRemote.App.Services;

/// <summary>Process-wide single-host ownership for the current Windows session.</summary>
public interface IHostPresence
{
    /// <summary>True when any process currently owns the headless/GUI host slot for this session.</summary>
    bool IsActive { get; }

    /// <summary>Claims the host slot. Returns null when another host already owns it.</summary>
    IDisposable? TryAcquire();
}

/// <summary>
/// Session-local named event that prevents both the GUI and a service/headless host from hosting
/// in the same Windows session (which would collide on the direct port and relay registration).
/// </summary>
public sealed class NamedHostPresence : IHostPresence
{
    public const string DefaultName = @"Local\DrishtiRemoteHost-v1";

    private readonly string _name;
    private readonly string? _unixLockPath;

    public NamedHostPresence(string? name = null)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            name = DefaultName;
        }

        _name = name;
        if (!OperatingSystem.IsWindows())
        {
            _unixLockPath = BuildUnixLockPath(name);
        }
    }

    public bool IsActive
    {
        get
        {
            if (!OperatingSystem.IsWindows())
            {
                return IsUnixLockHeld(_unixLockPath!);
            }

            try
            {
                using var handle = EventWaitHandle.OpenExisting(_name);
                return true;
            }
            catch (WaitHandleCannotBeOpenedException)
            {
                return false;
            }
            catch (UnauthorizedAccessException)
            {
                // An elevated host in the same session still means a host may be active; do not
                // start a second host blindly.
                return true;
            }
            catch
            {
                return false;
            }
        }
    }

    public IDisposable? TryAcquire()
    {
        if (!OperatingSystem.IsWindows())
        {
            return TryAcquireUnix();
        }

        try
        {
            var handle = new EventWaitHandle(false, EventResetMode.ManualReset, _name, out var createdNew);
            if (!createdNew)
            {
                handle.Dispose();
                return null;
            }

            return new Lease(handle);
        }
        catch
        {
            return null;
        }
    }

    private IDisposable? TryAcquireUnix()
    {
        if (!OperatingSystem.IsLinux())
        {
            return null;
        }

        try
        {
            var path = _unixLockPath!;
            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
            try
            {
                stream.SetLength(1);
                stream.Lock(0, 1);
            }
            catch (IOException)
            {
                stream.Dispose();
                return null;
            }

            return new UnixLease(stream);
        }
        catch
        {
            return null;
        }
    }

    private static bool IsUnixLockHeld(string path)
    {
        if (!OperatingSystem.IsLinux())
        {
            return false;
        }

        try
        {
            using var stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
            try
            {
                stream.Lock(0, 1);
                stream.Unlock(0, 1);
                return false;
            }
            catch (IOException)
            {
                return true;
            }
        }
        catch
        {
            return false;
        }
    }

    private static string BuildUnixLockPath(string name)
    {
        var directory = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
        if (string.IsNullOrWhiteSpace(directory))
        {
            directory = Path.GetTempPath();
        }

        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(name)))[..16];
        return Path.Combine(directory, $"drishti-remote-host-{hash}.lock");
    }

    private sealed class Lease(EventWaitHandle handle) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                handle.Dispose();
            }
        }
    }

    private sealed class UnixLease(FileStream stream) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                if (OperatingSystem.IsLinux())
                {
                    try
                    {
                        stream.Unlock(0, 1);
                    }
                    catch
                    {
                        // Best-effort unlock before close.
                    }
                }

                stream.Dispose();
            }
        }
    }
}

/// <summary>Unrestricted presence for headless tests and hosts without a session slot.</summary>
public sealed class NoopHostPresence : IHostPresence
{
    public static readonly NoopHostPresence Instance = new();

    private NoopHostPresence()
    {
    }

    public bool IsActive => false;

    public IDisposable? TryAcquire() => NoopLease.Instance;

    private sealed class NoopLease : IDisposable
    {
        public static readonly NoopLease Instance = new();

        public void Dispose()
        {
        }
    }
}

/// <summary>Shared host-option equality used by the GUI and headless hot-reload paths.</summary>
internal static class HostOptionsComparer
{
    public static bool Equals(HostOptions? left, HostOptions? right)
    {
        if (left is null || right is null)
        {
            return false;
        }

        return left.DeviceId == right.DeviceId &&
               left.DisplayName == right.DisplayName &&
               left.RelayUrl == right.RelayUrl &&
               left.ProxyUrl == right.ProxyUrl &&
               left.AllowIncoming == right.AllowIncoming &&
               left.AllowAttended == right.AllowAttended &&
               left.EnableRelay == right.EnableRelay &&
               left.EnableDirectListener == right.EnableDirectListener &&
               left.EnableLanDiscovery == right.EnableLanDiscovery &&
               left.EnableP2P == right.EnableP2P &&
               left.ShareAudio == right.ShareAudio &&
               left.AutoAcceptFiles == right.AutoAcceptFiles &&
               left.DirectPort == right.DirectPort &&
               left.ListenAddress.Equals(right.ListenAddress) &&
               left.DefaultJpegQuality == right.DefaultJpegQuality &&
               left.DefaultMaxFps == right.DefaultMaxFps &&
               Math.Abs(left.DefaultScale - right.DefaultScale) < 0.0001 &&
               left.Version == right.Version &&
               VerifiersEqual(left.UnattendedVerifier, right.UnattendedVerifier);
    }

    private static bool VerifiersEqual(Core.Security.SrpVerifier? left, Core.Security.SrpVerifier? right)
    {
        if (left is null || right is null)
        {
            return left is null && right is null;
        }

        return left.Kdf == right.Kdf &&
               left.KdfIterations == right.KdfIterations &&
               left.Salt.AsSpan().SequenceEqual(right.Salt) &&
               left.Verifier.AsSpan().SequenceEqual(right.Verifier);
    }
}
