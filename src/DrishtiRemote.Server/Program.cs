using System.Net;
using DrishtiRemote.Server;

var builder = WebApplication.CreateBuilder(args);

builder.Logging.ClearProviders();
builder.Logging.AddSimpleConsole(options =>
{
    options.SingleLine = true;
    options.TimestampFormat = "HH:mm:ss ";
});

builder.Services.AddSingleton<RelayHub>();

var urls = Environment.GetEnvironmentVariable("DRISHTI_URLS")
           ?? builder.Configuration["urls"]
           ?? "http://0.0.0.0:47800";
builder.WebHost.UseUrls(urls);
builder.Services.Configure<HostOptions>(options => options.ShutdownTimeout = TimeSpan.FromSeconds(2));

var app = builder.Build();

RelayUdpReflector? udpReflector = null;
var udpPort = ResolveUdpPort(urls, Environment.GetEnvironmentVariable("DRISHTI_UDP_PORT"));
if (udpPort is > 0 and <= 65535)
{
    try
    {
        udpReflector = new RelayUdpReflector(IPAddress.Any, udpPort.Value);
        var hub = app.Services.GetRequiredService<RelayHub>();
        hub.UdpReflectorPort = udpReflector.Port;
        app.Lifetime.ApplicationStopping.Register(() => udpReflector.Dispose());
        Console.WriteLine(
            $"UDP reflection listening on {FormatBind(udpReflector)}:{udpReflector.Port} " +
            $"(IPv4={(udpReflector.SupportsIPv4 ? "yes" : "no")}, IPv6={(udpReflector.SupportsIPv6 ? "yes" : "no")}; P2P hole punching)");
    }
    catch (Exception ex)
    {
        Console.WriteLine($"UDP reflection disabled; relay-only mode ({ex.Message})");
    }
}

app.MapRelayEndpoints(Environment.GetEnvironmentVariable(RelayServerEndpoints.ControlTokenEnvironmentVariable));
app.Run();

static string FormatBind(RelayUdpReflector reflector)
{
    if (reflector.SupportsIPv4 && reflector.SupportsIPv6)
    {
        return "[::]";
    }

    return reflector.SupportsIPv6 ? "[::]" : "0.0.0.0";
}

static int? ResolveUdpPort(string urls, string? overridePort)
{
    if (!string.IsNullOrWhiteSpace(overridePort))
    {
        return int.TryParse(overridePort.Trim(), out var configured) ? configured : 0;
    }

    var first = urls.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
    if (first is not null && Uri.TryCreate(first, UriKind.Absolute, out var uri) && uri.Port > 0)
    {
        return uri.Port;
    }

    return 47800;
}

public partial class Program;
