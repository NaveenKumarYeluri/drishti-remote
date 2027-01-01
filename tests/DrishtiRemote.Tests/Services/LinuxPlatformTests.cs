using System.Buffers.Binary;
using System.Text;
using DrishtiRemote.Platform.Linux;

namespace DrishtiRemote.Tests.Services;

public class LinuxPlatformTests
{
    [Theory]
    [InlineData("x11", null, "1", LinuxDesktopKind.X11)]
    [InlineData("wayland", "wayland-0", "1", LinuxDesktopKind.Wayland)]
    [InlineData(null, "wayland-0", "1", LinuxDesktopKind.Wayland)]
    [InlineData(null, null, "1", LinuxDesktopKind.X11)]
    [InlineData("wayland", null, null, LinuxDesktopKind.Wayland)]
    [InlineData("tty", null, null, LinuxDesktopKind.Unknown)]
    [InlineData(null, null, null, LinuxDesktopKind.Unknown)]
    [InlineData("x11", "wayland-0", "1", LinuxDesktopKind.X11)]
    public void LinuxSession_DetectClassifiesDesktopEnvironment(
        string? sessionType,
        string? waylandDisplay,
        string? display,
        LinuxDesktopKind expected)
    {
        var env = new Dictionary<string, string?>
        {
            ["XDG_SESSION_TYPE"] = sessionType,
            ["WAYLAND_DISPLAY"] = waylandDisplay,
            ["DISPLAY"] = display,
            ["XDG_CURRENT_DESKTOP"] = "TestDesktop",
        };
        var info = LinuxSession.Detect(key => env.TryGetValue(key, out var value) ? value : null);
        Assert.Equal(expected, info.Kind);
        Assert.Equal(display is not null, info.HasDisplay);
        Assert.Equal(waylandDisplay is not null, info.HasWaylandDisplay);
        Assert.Equal("TestDesktop", info.CurrentDesktop);
    }

    [Fact]
    public void LinuxPlatform_SelectsBackendFromSessionKind()
    {
        var x11 = new LinuxSessionInfo(LinuxDesktopKind.X11, "x11", true, false, null);
        var wayland = new LinuxSessionInfo(LinuxDesktopKind.Wayland, "wayland", true, true, null);
        var unknown = new LinuxSessionInfo(LinuxDesktopKind.Unknown, null, false, false, null);

        Assert.IsType<X11ScreenCapture>(LinuxPlatform.CreateScreenCapture(x11));
        Assert.IsType<X11InputSink>(LinuxPlatform.CreateInputSink(x11));
        Assert.IsType<GrimScreenCapture>(LinuxPlatform.CreateScreenCapture(wayland));
        Assert.IsType<UinputInputSink>(LinuxPlatform.CreateInputSink(wayland));
        Assert.IsType<UnsupportedScreenCapture>(LinuxPlatform.CreateScreenCapture(unknown));
        Assert.IsType<UnsupportedInputSink>(LinuxPlatform.CreateInputSink(unknown));
        Assert.False(LinuxPlatform.CreateAudioCapture().TryStart(_ => { }));
        Assert.False(LinuxPlatform.CreateAudioPlayback().Start());
    }

    [Fact]
    public void PpmParser_ParsesBinaryPpmWithCommentsAndScaling()
    {
        var data = new List<byte>();
        data.AddRange(Encoding.ASCII.GetBytes("P6\n# comment line\n2 1\n255\n"));
        data.AddRange([1, 2, 3, 10, 20, 30]);

        Assert.True(PpmParser.TryParse(data.ToArray(), out var image));
        Assert.Equal(2, image.Width);
        Assert.Equal(1, image.Height);
        Assert.Equal([3, 2, 1, 255, 30, 20, 10, 255], image.Bgra);

        var scaled = new List<byte>();
        scaled.AddRange(Encoding.ASCII.GetBytes("P6\r\n1 1\r\n15\r\n"));
        scaled.AddRange([15, 7, 0]);
        Assert.True(PpmParser.TryParse(scaled.ToArray(), out var scaledImage));
        Assert.Equal(255, scaledImage.Bgra[2]);
        Assert.Equal(119, scaledImage.Bgra[1]);
        Assert.Equal(0, scaledImage.Bgra[0]);
    }

    [Fact]
    public void PpmParser_RejectsInvalidOrTruncatedData()
    {
        Assert.False(PpmParser.TryParse(Encoding.ASCII.GetBytes("P3\n1 1\n255\n"), out _));
        var truncated = Encoding.ASCII.GetBytes("P6\n2 2\n255\n").Concat(new byte[] { 1, 2, 3 }).ToArray();
        Assert.False(PpmParser.TryParse(truncated, out _));
        Assert.False(PpmParser.TryParse(Encoding.ASCII.GetBytes("P6\n0 1\n255\n"), out _));
        Assert.False(PpmParser.TryParse(Encoding.ASCII.GetBytes("P6\n1 1\n65535\n"), out _));
    }

    [Fact]
    public void X11PixelConverter_ConvertsCommonTruecolorLayouts()
    {
        // 32 bpp little-endian B,G,R,X pixels with standard masks.
        var source32 = new byte[]
        {
            10, 20, 30, 0,   40, 50, 60, 255,
        };
        Assert.True(X11PixelConverter.TryConvertToBgra(
            source32, 2, 1, 8, 32, 0, 0x00FF0000, 0x0000FF00, 0x000000FF, out var bgra32));
        Assert.Equal([10, 20, 30, 255, 40, 50, 60, 255], bgra32);

        // 24 bpp little-endian B,G,R with masks and a padded stride.
        var source24 = new byte[]
        {
            1, 2, 3, 5, 6, 7, 0, 0,
        };
        Assert.True(X11PixelConverter.TryConvertToBgra(
            source24, 2, 1, 8, 24, 0, 0xFF0000, 0x00FF00, 0x0000FF, out var bgra24));
        Assert.Equal([1, 2, 3, 255, 5, 6, 7, 255], bgra24);

        Assert.False(X11PixelConverter.TryConvertToBgra(source32, 2, 1, 8, 16, 0, 0, 0, 0, out _));
        Assert.False(X11PixelConverter.TryConvertToBgra(source32, 3, 1, 8, 32, 0, 0, 0, 0, out _));
    }

    [Fact]
    public void LinuxKeyMap_MapsVirtualKeysKeysymsAndEvdevCodes()
    {
        Assert.Equal(0x61u, LinuxKeyMap.VirtualKeyToKeysym(0x41)); // VK_A -> a
        Assert.Equal(0x31u, LinuxKeyMap.VirtualKeyToKeysym(0x31)); // VK_1 -> 1
        Assert.Equal(0xFFBEu, LinuxKeyMap.VirtualKeyToKeysym(0x70)); // F1
        Assert.Equal(0xFF08u, LinuxKeyMap.VirtualKeyToKeysym(0x08));
        Assert.Equal(0xFF51u, LinuxKeyMap.VirtualKeyToKeysym(0x25)); // Left
        Assert.Equal(0xFFE3u, LinuxKeyMap.VirtualKeyToKeysym(0xA2)); // LControl
        Assert.Equal(LinuxKeyMap.XkReturn, LinuxKeyMap.RuneToKeysym(new Rune('\n')));
        Assert.Equal(0xE9u, LinuxKeyMap.RuneToKeysym(new Rune('\u00E9'))); // Latin-1 direct
        Assert.Equal(0x010020ACu, LinuxKeyMap.RuneToKeysym(new Rune('\u20AC'))); // Unicode keysym range
        Assert.Equal(0x0101F600u, LinuxKeyMap.RuneToKeysym(new Rune(0x1F600))); // Unicode keysym range

        Assert.Equal(LinuxKeyMap.EvKeyA, LinuxKeyMap.VirtualKeyToEvdev(0x41));
        Assert.Equal(LinuxKeyMap.EvKeyZ, LinuxKeyMap.VirtualKeyToEvdev(0x5A));
        Assert.Equal(LinuxKeyMap.EvKey1, LinuxKeyMap.VirtualKeyToEvdev(0x31));
        Assert.Equal(LinuxKeyMap.EvKey0, LinuxKeyMap.VirtualKeyToEvdev(0x30));
        Assert.Equal(LinuxKeyMap.EvKeyLeftShift, LinuxKeyMap.VirtualKeyToEvdev(0xA0));
        Assert.Equal(LinuxKeyMap.EvKeyKp5, LinuxKeyMap.VirtualKeyToEvdev(0x65));
        Assert.Equal(0, LinuxKeyMap.VirtualKeyToEvdev(0xFFFF));

        Assert.True(LinuxKeyMap.TryCharToEvdev(new Rune('a'), out var code, out var shift));
        Assert.Equal(LinuxKeyMap.EvKeyA, code);
        Assert.False(shift);
        Assert.True(LinuxKeyMap.TryCharToEvdev(new Rune('A'), out code, out shift));
        Assert.Equal(LinuxKeyMap.EvKeyA, code);
        Assert.True(shift);
        Assert.True(LinuxKeyMap.TryCharToEvdev(new Rune('!'), out code, out shift));
        Assert.Equal(LinuxKeyMap.EvKey1, code);
        Assert.True(shift);
        Assert.True(LinuxKeyMap.TryCharToEvdev(new Rune('/'), out code, out shift));
        Assert.Equal(LinuxKeyMap.EvKeySlash, code);
        Assert.False(shift);
        Assert.False(LinuxKeyMap.TryCharToEvdev(new Rune('\u20AC'), out _, out _));
    }

    [Fact]
    public void EvdevEventEncoder_WritesLinuxInputEventLayout()
    {
        var bytes = EvdevEventEncoder.Encode(EvdevEventEncoder.EvKey, LinuxKeyMap.EvKeyA, 1, seconds: 12, microseconds: 34);
        var timeSize = IntPtr.Size == 8 ? 8 : 4;
        Assert.Equal(timeSize * 2 + 8, bytes.Length);
        if (timeSize == 8)
        {
            Assert.Equal(12, BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(0, 8)));
            Assert.Equal(34, BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(8, 8)));
        }
        else
        {
            Assert.Equal(12, BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(0, 4)));
            Assert.Equal(34, BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(4, 4)));
        }

        var offset = timeSize * 2;
        Assert.Equal(EvdevEventEncoder.EvKey, BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(offset, 2)));
        Assert.Equal(LinuxKeyMap.EvKeyA, BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(offset + 2, 2)));
        Assert.Equal(1, BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(offset + 4, 4)));
    }

    [Fact]
    public void LinuxStartupManager_WritesAndRemovesXdgAutostartEntry()
    {
        var configHome = Path.Combine(Path.GetTempPath(), $"drishti-linux-autostart-{Guid.NewGuid():N}");
        try
        {
            Assert.False(LinuxStartupManager.IsEnabled(configHome));
            Assert.True(LinuxStartupManager.SetEnabled(
                true,
                "/opt/Drishti Remote/drishti-remote",
                configHome,
                "/opt/Drishti Remote/DrishtiRemote.dll"));
            var path = LinuxStartupManager.GetDesktopFilePath(configHome);
            Assert.Equal(Path.Combine(configHome, "autostart", "drishti-remote.desktop"), path);
            Assert.True(LinuxStartupManager.IsEnabled(configHome));
            var content = File.ReadAllText(path);
            Assert.Contains("[Desktop Entry]", content);
            Assert.Contains("Type=Application", content);
            Assert.Contains("Exec=\"/opt/Drishti Remote/drishti-remote\"", content);
            Assert.Contains("X-GNOME-Autostart-enabled=true", content);

            Assert.True(LinuxStartupManager.SetEnabled(false, configHome: configHome));
            Assert.False(File.Exists(path));
            Assert.False(LinuxStartupManager.IsEnabled(configHome));
        }
        finally
        {
            try
            {
                Directory.Delete(configHome, recursive: true);
            }
            catch
            {
                // Best-effort cleanup.
            }
        }
    }

    [Fact]
    public void LinuxStartupManager_BuildsDotnetAndSpecialCharacterExecLines()
    {
        var dotnet = LinuxStartupManager.BuildExecLine(
            "/usr/bin/dotnet",
            "/home/user/My Apps/DrishtiRemote.dll");
        Assert.Equal("/usr/bin/dotnet \"/home/user/My Apps/DrishtiRemote.dll\"", dotnet);

        var special = LinuxStartupManager.BuildExecLine("/opt/Drishti$Remote/app");
        Assert.Equal("\"/opt/Drishti\\$Remote/app\"", special);
        Assert.Contains("Exec=/usr/bin/dotnet", LinuxStartupManager.BuildDesktopEntry(dotnet));
    }
}
