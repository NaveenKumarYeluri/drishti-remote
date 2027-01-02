using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DrishtiRemote.Core.Protocol;

namespace DrishtiRemote.Server;

/// <summary>Maps the relay HTTP/WebSocket endpoints. Shared by Program and integration tests.</summary>
public static class RelayServerEndpoints
{
    public const string Version = "0.1.0";
    public const string ControlTokenHeader = RelayControl.TokenHeader;
    public const string ControlTokenEnvironmentVariable = RelayControl.TokenEnvironmentVariable;

    private static readonly byte[] FaviconSvg = LoadBrandAsset("DrishtiRemote.Server.Assets.favicon.svg");
    private static readonly byte[] FaviconIco = LoadBrandAsset("DrishtiRemote.Server.Assets.favicon.ico");
    private static readonly JsonSerializerOptions ControlJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    public static void MapRelayEndpoints(this WebApplication app, string? controlToken = null)
    {
        app.UseWebSockets(new WebSocketOptions
        {
            KeepAliveInterval = TimeSpan.FromSeconds(20),
        });

        app.MapGet("/healthz", (RelayHub hub) => Results.Json(new
        {
            status = "ok",
            service = "drishti-relay",
            version = Version,
            paused = hub.IsPaused,
            onlineHosts = hub.OnlineHosts,
            activeSessions = hub.ActiveSessions,
            udpPort = hub.UdpReflectorPort > 0 ? hub.UdpReflectorPort : (int?)null,
            timeUtc = DateTime.UtcNow,
        }));

        app.MapGet("/api/info", (RelayHub hub) => Results.Json(new SignalMessage
        {
            Type = SignalTypes.Info,
            ServerName = "Drishti Relay",
            Version = Version,
            ProtocolVersion = 1,
            OnlineHosts = hub.OnlineHosts,
            ActiveSessions = hub.ActiveSessions,
            UdpPort = hub.UdpReflectorPort > 0 ? hub.UdpReflectorPort : (int?)null,
        }));

        app.MapGet("/favicon.svg", () => Results.Bytes(FaviconSvg, "image/svg+xml"));
        app.MapGet("/favicon.ico", () => Results.Bytes(FaviconIco, "image/x-icon"));
        app.MapGet("/", () => Results.Content(LandingHtml, "text/html; charset=utf-8"));

        if (!string.IsNullOrEmpty(controlToken))
        {
            // Loopback-only lifecycle control used when the desktop app hosts a local relay.
            // Only mapped when a per-launch token is configured; production relays do not expose it.
            app.MapPost(RelayControl.Path, async (HttpContext context) =>
            {
                if (context.Connection.RemoteIpAddress is { } remote && !IPAddress.IsLoopback(remote))
                {
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
                }

                var provided = context.Request.Headers[ControlTokenHeader].ToString();
                if (!FixedTimeEquals(provided, controlToken))
                {
                    return Results.StatusCode(StatusCodes.Status401Unauthorized);
                }

                ControlRequest? request;
                try
                {
                    request = await JsonSerializer.DeserializeAsync<ControlRequest>(context.Request.Body, ControlJsonOptions, context.RequestAborted).ConfigureAwait(false);
                }
                catch (JsonException)
                {
                    return Results.BadRequest(new { error = "invalid_json" });
                }

                var action = request?.Action?.Trim().ToLowerInvariant();
                var hub = context.RequestServices.GetRequiredService<RelayHub>();
                switch (action)
                {
                    case RelayControl.ActionPause:
                        hub.SetPaused(true);
                        return Results.Json(new { status = "ok", paused = hub.IsPaused });
                    case RelayControl.ActionResume:
                        hub.SetPaused(false);
                        return Results.Json(new { status = "ok", paused = hub.IsPaused });
                    case RelayControl.ActionShutdown:
                        var lifetime = context.RequestServices.GetRequiredService<IHostApplicationLifetime>();
                        _ = Task.Run(async () =>
                        {
                            await Task.Delay(100).ConfigureAwait(false);
                            lifetime.StopApplication();
                        });
                        return Results.Json(new { status = "stopping" });
                    default:
                        return Results.BadRequest(new { error = "unknown_action" });
                }
            });
        }

        app.Map("/ws/host", async context =>
        {
            if (!context.WebSockets.IsWebSocketRequest)
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                await context.Response.WriteAsync("WebSocket upgrade required.");
                return;
            }

            var hub = context.RequestServices.GetRequiredService<RelayHub>();
            using var socket = await context.WebSockets.AcceptWebSocketAsync();
            await hub.HandleHostAsync(socket, context.RequestAborted, context.Connection.RemoteIpAddress);
        });

        app.Map("/ws/control", async context =>
        {
            if (!context.WebSockets.IsWebSocketRequest)
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                await context.Response.WriteAsync("WebSocket upgrade required.");
                return;
            }

            var hub = context.RequestServices.GetRequiredService<RelayHub>();
            using var socket = await context.WebSockets.AcceptWebSocketAsync();
            await hub.HandleControllerAsync(socket, context.RequestAborted, context.Connection.RemoteIpAddress);
        });
    }

    private static bool FixedTimeEquals(string provided, string expected)
    {
        var providedBytes = Encoding.UTF8.GetBytes(provided);
        var expectedBytes = Encoding.UTF8.GetBytes(expected);
        return providedBytes.Length == expectedBytes.Length &&
               CryptographicOperations.FixedTimeEquals(providedBytes, expectedBytes);
    }

    private sealed class ControlRequest
    {
        public string? Action { get; set; }
    }

    private static byte[] LoadBrandAsset(string resourceName)
    {
        using var stream = typeof(RelayServerEndpoints).Assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"Missing embedded brand asset '{resourceName}'.");
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }

    private static readonly string LandingHtml = $$"""
        <!doctype html>
        <html lang="en">
        <head>
          <meta charset="utf-8">
          <meta name="viewport" content="width=device-width,initial-scale=1">
          <title>Drishti Relay</title>
          <link rel="icon" type="image/svg+xml" href="/favicon.svg">
          <link rel="alternate icon" href="/favicon.ico">
          <style>
            :root { color-scheme: dark; }
            body { margin: 0; min-height: 100vh; display: grid; place-items: center; background: radial-gradient(1000px 600px at 20% 0%, #1e2a5e 0%, #090d1c 55%, #060912 100%); color: #eef2ff; font-family: "Segoe UI", system-ui, sans-serif; }
            main { max-width: 680px; padding: 48px 28px; }
            .brand { display: flex; align-items: center; gap: 12px; }
            .brand img { width: 38px; height: 38px; border-radius: 10px; }
            .badge { display: inline-flex; align-items: center; gap: 8px; font-size: 12px; letter-spacing: .14em; text-transform: uppercase; color: #7dd3fc; border: 1px solid #1e3a5f; border-radius: 999px; padding: 6px 12px; background: rgba(14, 116, 144, .12); }
            h1 { font-size: 44px; line-height: 1.05; margin: 24px 0 14px; letter-spacing: -0.03em; }
            h1 span { color: #8b8cff; }
            p { color: #9aa7c7; line-height: 1.65; font-size: 16px; }
            .grid { display: grid; grid-template-columns: repeat(3, 1fr); gap: 12px; margin: 28px 0; }
            .card { border: 1px solid #1f2a48; background: rgba(17, 24, 46, .72); border-radius: 14px; padding: 14px; }
            .card b { display: block; font-size: 20px; color: #f8fafc; }
            .card small { color: #7c8bab; }
            code { background: #10182e; border: 1px solid #243052; border-radius: 6px; padding: 2px 6px; color: #c7d2fe; }
            a { color: #7dd3fc; }
            footer { margin-top: 28px; color: #64748b; font-size: 13px; }
          </style>
        </head>
        <body>
          <main>
            <div class="brand">
              <img src="/favicon.svg" alt="">
              <div class="badge">● Relay online</div>
            </div>
            <h1>Drishti <span>Relay</span></h1>
            <p>This is a self-hosted rendezvous and encrypted relay service for Drishti Remote. It introduces devices by ID and forwards end-to-end encrypted session packets. It never sees your screen, input, security codes, or passwords.</p>
            <div class="grid">
              <div class="card"><b>47800</b><small>WebSocket port (TCP)</small></div>
              <div class="card"><b>SRP + AES-GCM</b><small>End-to-end encryption</small></div>
              <div class="card"><b>{{Version}}</b><small>Server version</small></div>
            </div>
            <p>Point the Drishti Remote app's <code>Relay URL</code> setting at this host (use <code>wss://</code> in production, behind a TLS reverse proxy). Health check: <a href="/healthz">/healthz</a> · Info: <a href="/api/info">/api/info</a></p>
            <footer>Drishti Remote is free software under the GNU AGPL-3.0. Source: github.com/NaveenKumarYeluri/drishti-remote</footer>
          </main>
        </body>
        </html>
        """;
}
