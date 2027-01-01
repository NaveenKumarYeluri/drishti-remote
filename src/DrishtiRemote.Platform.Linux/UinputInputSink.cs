using System.Runtime.InteropServices;
using DrishtiRemote.Core.Platform;
using DrishtiRemote.Core.Protocol;

namespace DrishtiRemote.Platform.Linux;

/// <summary>Encodes Linux input_event records (x86_64 format by default, 32-bit fallback).</summary>
public static class EvdevEventEncoder
{
    public const ushort EvSyn = 0x00;
    public const ushort EvKey = 0x01;
    public const ushort EvRel = 0x02;

    public const ushort SynReport = 0x00;

    public const ushort RelX = 0x00;
    public const ushort RelY = 0x01;
    public const ushort RelHwheel = 0x06;
    public const ushort RelWheel = 0x08;

    public const ushort BtnLeft = 0x110;
    public const ushort BtnRight = 0x111;
    public const ushort BtnMiddle = 0x112;

    public static byte[] Encode(ushort type, ushort code, int value, long seconds = 0, long microseconds = 0)
    {
        var timeSize = IntPtr.Size == 8 ? 8 : 4;
        var buffer = new byte[timeSize * 2 + 8];
        if (timeSize == 8)
        {
            System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(buffer.AsSpan(0, 8), seconds);
            System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(buffer.AsSpan(8, 8), microseconds);
        }
        else
        {
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(0, 4), unchecked((int)seconds));
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(4, 4), unchecked((int)microseconds));
        }

        var offset = timeSize * 2;
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(offset, 2), type);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(offset + 2, 2), code);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(offset + 4, 4), value);
        return buffer;
    }
}

internal static class UinputNative
{
    public const int OWrOnly = 0x1;
    public const int ONonBlock = 0x800;

    public const int UiSetEvBit = 0x40045564;
    public const int UiSetKeyBit = 0x40045565;
    public const int UiSetRelBit = 0x40045566;
    public const int UiDevSetup = 0x405C5503;
    public const int UiDevCreate = 0x5501;
    public const int UiDevDestroy = 0x5502;

    public const ushort BusUsb = 0x03;

    [StructLayout(LayoutKind.Sequential)]
    internal struct InputId
    {
        public ushort Bustype;
        public ushort Vendor;
        public ushort Product;
        public ushort Version;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct UinputSetup
    {
        public InputId Id;

        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 80)]
        public byte[] Name;

        public uint FfEffectsMax;
    }

    [DllImport("libc", SetLastError = true)]
    internal static extern int open(string pathname, int flags);

    [DllImport("libc", SetLastError = true)]
    internal static extern int close(int fd);

    [DllImport("libc", SetLastError = true)]
    internal static extern nint write(int fd, byte[] buffer, nuint count);

    [DllImport("libc", EntryPoint = "ioctl", SetLastError = true)]
    internal static extern int IoctlInt(int fd, int request, int value);

    [DllImport("libc", EntryPoint = "ioctl", SetLastError = true)]
    internal static extern int IoctlPtr(int fd, int request, IntPtr value);

    [DllImport("libc", EntryPoint = "ioctl", SetLastError = true)]
    internal static extern int IoctlSetup(int fd, int request, ref UinputSetup setup);
}

/// <summary>
/// Wayland-friendly input injection through a Linux <c>/dev/uinput</c> virtual keyboard and
/// relative mouse. Requires write access to <c>/dev/uinput</c> (root or a udev rule). Physical
/// keys use the controller's Windows virtual-key codes mapped to evdev key codes; text input
/// supports printable ASCII with a US layout (non-ASCII text is skipped on Wayland for now).
/// </summary>
public sealed class UinputInputSink : IInputSink, IDisposable
{
    private const string DeviceName = "Drishti Remote Virtual Input";

    private readonly object _gate = new();
    private int _fd = -1;
    private bool _ready;
    private bool _failed;
    private bool _disposed;
    private bool _pointerInitialized;
    private double _pointerX;
    private double _pointerY;

    public string? LastError { get; private set; }

    public void MouseMove(double nx, double ny, DisplayInfo display)
    {
        ArgumentNullException.ThrowIfNull(display);
        if (double.IsNaN(nx) || double.IsNaN(ny) || _disposed)
        {
            return;
        }

        lock (_gate)
        {
            if (!EnsureReady())
            {
                return;
            }

            MovePointerLocked(nx, ny, display);
        }
    }

    public void MouseButton(string button, bool down, double nx, double ny, DisplayInfo display)
    {
        ArgumentNullException.ThrowIfNull(display);
        if (!double.IsNaN(nx) && !double.IsNaN(ny))
        {
            MouseMove(nx, ny, display);
        }

        var code = (button ?? string.Empty).ToLowerInvariant() switch
        {
            MouseButtons.Left => EvdevEventEncoder.BtnLeft,
            MouseButtons.Right => EvdevEventEncoder.BtnRight,
            MouseButtons.Middle => EvdevEventEncoder.BtnMiddle,
            _ => (ushort)0,
        };
        if (code == 0)
        {
            return;
        }

        lock (_gate)
        {
            if (!EnsureReady())
            {
                return;
            }

            EmitLocked(EvdevEventEncoder.EvKey, code, down ? 1 : 0);
            EmitLocked(EvdevEventEncoder.EvSyn, EvdevEventEncoder.SynReport, 0);
        }
    }

    public void MouseWheel(int delta)
    {
        if (delta == 0)
        {
            return;
        }

        var steps = delta / 120;
        if (steps == 0)
        {
            steps = Math.Sign(delta);
        }

        lock (_gate)
        {
            if (!EnsureReady())
            {
                return;
            }

            EmitLocked(EvdevEventEncoder.EvRel, EvdevEventEncoder.RelWheel, steps);
            EmitLocked(EvdevEventEncoder.EvSyn, EvdevEventEncoder.SynReport, 0);
        }
    }

    public void Key(int virtualKey, bool down, bool extended = false)
    {
        var code = LinuxKeyMap.VirtualKeyToEvdev(virtualKey);
        if (code == 0)
        {
            return;
        }

        lock (_gate)
        {
            if (!EnsureReady())
            {
                return;
            }

            EmitLocked(EvdevEventEncoder.EvKey, code, down ? 1 : 0);
            EmitLocked(EvdevEventEncoder.EvSyn, EvdevEventEncoder.SynReport, 0);
        }
    }

    public void Text(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        lock (_gate)
        {
            if (!EnsureReady())
            {
                return;
            }

            foreach (var rune in text.EnumerateRunes())
            {
                if (!LinuxKeyMap.TryCharToEvdev(rune, out var keyCode, out var shift))
                {
                    continue;
                }

                if (shift)
                {
                    EmitLocked(EvdevEventEncoder.EvKey, LinuxKeyMap.EvKeyLeftShift, 1);
                }

                EmitLocked(EvdevEventEncoder.EvKey, keyCode, 1);
                EmitLocked(EvdevEventEncoder.EvKey, keyCode, 0);
                if (shift)
                {
                    EmitLocked(EvdevEventEncoder.EvKey, LinuxKeyMap.EvKeyLeftShift, 0);
                }

                EmitLocked(EvdevEventEncoder.EvSyn, EvdevEventEncoder.SynReport, 0);
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            if (_fd >= 0)
            {
                try
                {
                    UinputNative.IoctlPtr(_fd, UinputNative.UiDevDestroy, IntPtr.Zero);
                }
                catch
                {
                    // Best effort.
                }

                UinputNative.close(_fd);
                _fd = -1;
            }

            _ready = false;
        }
    }

    private bool EnsureReady()
    {
        if (_ready)
        {
            return true;
        }

        if (_failed || _disposed)
        {
            return false;
        }

        if (IntPtr.Size != 8)
        {
            LastError = "The uinput backend currently supports 64-bit Linux only.";
            _failed = true;
            return false;
        }

        try
        {
            var fd = UinputNative.open("/dev/uinput", UinputNative.OWrOnly | UinputNative.ONonBlock);
            if (fd < 0)
            {
                LastError = "Could not open /dev/uinput. Add a udev rule granting your user access or run with appropriate privileges.";
                _failed = true;
                return false;
            }

            if (!ConfigureDevice(fd))
            {
                UinputNative.close(fd);
                _failed = true;
                return false;
            }

            _fd = fd;
            _ready = true;
            LastError = null;
            Thread.Sleep(100);
            _pointerInitialized = false;
            return true;
        }
        catch (Exception ex)
        {
            LastError = $"Could not initialize uinput: {ex.Message}";
            _failed = true;
            return false;
        }
    }

    private bool ConfigureDevice(int fd)
    {
        if (UinputNative.IoctlInt(fd, UinputNative.UiSetEvBit, EvdevEventEncoder.EvKey) < 0 ||
            UinputNative.IoctlInt(fd, UinputNative.UiSetEvBit, EvdevEventEncoder.EvRel) < 0 ||
            UinputNative.IoctlInt(fd, UinputNative.UiSetEvBit, EvdevEventEncoder.EvSyn) < 0)
        {
            LastError = "Could not configure uinput event types.";
            return false;
        }

        for (var key = 1; key <= 0x2FF; key++)
        {
            _ = UinputNative.IoctlInt(fd, UinputNative.UiSetKeyBit, key);
        }

        foreach (var rel in new[] { EvdevEventEncoder.RelX, EvdevEventEncoder.RelY, EvdevEventEncoder.RelWheel, EvdevEventEncoder.RelHwheel })
        {
            if (UinputNative.IoctlInt(fd, UinputNative.UiSetRelBit, rel) < 0)
            {
                LastError = "Could not configure uinput relative axes.";
                return false;
            }
        }

        var name = new byte[80];
        var nameBytes = System.Text.Encoding.ASCII.GetBytes(DeviceName);
        Array.Copy(nameBytes, name, Math.Min(nameBytes.Length, name.Length - 1));
        var setup = new UinputNative.UinputSetup
        {
            Id = new UinputNative.InputId
            {
                Bustype = UinputNative.BusUsb,
                Vendor = 0x1234,
                Product = 0x5678,
                Version = 1,
            },
            Name = name,
            FfEffectsMax = 0,
        };
        if (UinputNative.IoctlSetup(fd, UinputNative.UiDevSetup, ref setup) < 0)
        {
            LastError = "Could not set up the uinput virtual device.";
            return false;
        }

        if (UinputNative.IoctlPtr(fd, UinputNative.UiDevCreate, IntPtr.Zero) < 0)
        {
            LastError = "Could not create the uinput virtual device.";
            return false;
        }

        return true;
    }

    private void MovePointerLocked(double nx, double ny, DisplayInfo display)
    {
        var width = Math.Max(1, display.Width);
        var height = Math.Max(1, display.Height);
        var clampedX = double.IsFinite(nx) ? Math.Clamp(nx, 0.0, 1.0) : 0.0;
        var clampedY = double.IsFinite(ny) ? Math.Clamp(ny, 0.0, 1.0) : 0.0;
        var targetX = clampedX * Math.Max(0, width - 1);
        var targetY = clampedY * Math.Max(0, height - 1);

        if (!_pointerInitialized)
        {
            // Relative uinput devices cannot query the current cursor position. Push hard toward
            // the top-left corner so subsequent relative deltas start from a known origin.
            EmitLocked(EvdevEventEncoder.EvRel, EvdevEventEncoder.RelX, -100000);
            EmitLocked(EvdevEventEncoder.EvRel, EvdevEventEncoder.RelY, -100000);
            EmitLocked(EvdevEventEncoder.EvSyn, EvdevEventEncoder.SynReport, 0);
            _pointerX = 0;
            _pointerY = 0;
            _pointerInitialized = true;
        }

        var dx = (int)Math.Round(targetX - _pointerX);
        var dy = (int)Math.Round(targetY - _pointerY);
        if (dx == 0 && dy == 0)
        {
            return;
        }

        if (dx != 0)
        {
            EmitLocked(EvdevEventEncoder.EvRel, EvdevEventEncoder.RelX, dx);
        }

        if (dy != 0)
        {
            EmitLocked(EvdevEventEncoder.EvRel, EvdevEventEncoder.RelY, dy);
        }

        EmitLocked(EvdevEventEncoder.EvSyn, EvdevEventEncoder.SynReport, 0);
        _pointerX = targetX;
        _pointerY = targetY;
    }

    private void EmitLocked(ushort type, ushort code, int value)
    {
        if (_fd < 0)
        {
            return;
        }

        var bytes = EvdevEventEncoder.Encode(type, code, value);
        _ = UinputNative.write(_fd, bytes, (nuint)bytes.Length);
    }
}
