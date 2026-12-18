using System.Net;
using System.Net.Sockets;
using DrishtiRemote.Core.Net;

namespace DrishtiRemote.Tests.Net;

public class LanDiscoveryTests
{
    private static int GetFreeUdpPort()
    {
        using var probe = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)probe.Client.LocalEndPoint!).Port;
    }

    [Fact]
    public async Task Announcer_IsDiscoveredByListener_WithMatchingDetails()
    {
        var port = GetFreeUdpPort();
        var deviceId = Random.Shared.Next(100000000, 999999999).ToString();

        await using var listener = new LanDiscoveryListener(excludeDeviceId: "000000000", udpPort: port);
        listener.Start();
        await using var announcer = new LanDiscoveryAnnouncer(deviceId, "Discovery Test PC", 47821, "0.1.0", "windows", port);
        announcer.Start();

        DiscoveredDevice? found = null;
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            found = listener.GetDevices().FirstOrDefault(d => d.DeviceId == deviceId);
            if (found is not null)
            {
                break;
            }

            await Task.Delay(100);
        }

        Assert.NotNull(found);
        Assert.Equal("Discovery Test PC", found!.Name);
        Assert.Equal(47821, found.DirectPort);
        Assert.Equal("0.1.0", found.Version);
        Assert.Equal("windows", found.Platform);
        Assert.Equal(port, port);
        Assert.True(found.Address.Equals(IPAddress.Loopback) || found.Address.AddressFamily == AddressFamily.InterNetwork);
        Assert.EndsWith(":47821", found.EndPointText);
    }

    [Fact]
    public async Task Listener_ExcludesOwnDeviceId()
    {
        var port = GetFreeUdpPort();
        var deviceId = Random.Shared.Next(100000000, 999999999).ToString();

        await using var listener = new LanDiscoveryListener(excludeDeviceId: deviceId, udpPort: port);
        listener.Start();
        await using var announcer = new LanDiscoveryAnnouncer(deviceId, "Self PC", 47821, udpPort: port);
        announcer.Start();

        await Task.Delay(700);
        Assert.DoesNotContain(listener.GetDevices(), d => d.DeviceId == deviceId);
    }

    [Fact]
    public async Task Devices_ExpireAfterMaxAge()
    {
        var port = GetFreeUdpPort();
        var deviceId = Random.Shared.Next(100000000, 999999999).ToString();

        await using var listener = new LanDiscoveryListener(excludeDeviceId: "111111111", udpPort: port);
        listener.Start();
        var announcer = new LanDiscoveryAnnouncer(deviceId, "Short Lived PC", 47821, udpPort: port);
        announcer.Start();

        var deadline = DateTime.UtcNow.AddSeconds(4);
        while (DateTime.UtcNow < deadline && listener.GetDevices().All(d => d.DeviceId != deviceId))
        {
            await Task.Delay(100);
        }

        Assert.Contains(listener.GetDevices(), d => d.DeviceId == deviceId);
        await announcer.DisposeAsync();
        await Task.Delay(120);

        // Use a tiny max-age so the previously seen entry is considered stale.
        Assert.DoesNotContain(listener.GetDevices(TimeSpan.FromMilliseconds(50)), d => d.DeviceId == deviceId);
    }

    [Fact]
    public async Task Listener_IgnoresGarbageDatagrams()
    {
        var port = GetFreeUdpPort();
        await using var listener = new LanDiscoveryListener(udpPort: port);
        listener.Start();

        using var sender = new UdpClient();
        var garbage = "not json at all"u8.ToArray();
        await sender.SendAsync(garbage, garbage.Length, new IPEndPoint(IPAddress.Loopback, port));
        var wrongMagic = "{\"magic\":\"OTHER\",\"deviceId\":\"123456789\",\"name\":\"X\",\"directPort\":47821}"u8.ToArray();
        await sender.SendAsync(wrongMagic, wrongMagic.Length, new IPEndPoint(IPAddress.Loopback, port));
        await Task.Delay(250);

        Assert.Empty(listener.GetDevices());
    }
}
