# Self-hosting the relay server

Drishti Remote works without a server on a LAN (direct TCP + discovery). For connections across networks you run your own relay/rendezvous server. It is stateless, lightweight, and never sees decrypted session content.

## Requirements

- A Linux or Windows host with Docker, or the .NET 11 runtime if you run a published binary.
- An inbound TCP port for WebSockets: `47800` by default.
- Optional: an inbound UDP port on the same relay host for P2P hole punching endpoint reflection: `47800` by default (the same numeric port as the WebSocket port, or set `DRISHTI_UDP_PORT`). The reflector prefers a dual-stack UDP socket (IPv4 + IPv6) and falls back to IPv4 when IPv6 is unavailable. Without it, sessions still work through the relay; P2P is simply not attempted.
- For internet use, a DNS name and TLS certificate. Use `wss://` in the app.

Resource target: ~30–80 MB RAM idle for the relay process. There is no database.

## Quick decision guide (for beginners)

- **The in-app relay buttons** in Drishti Remote **Settings → Local relay server** need **ASP.NET Core Runtime 11 (x64)** installed on the host PC (the .NET 11 SDK also includes it), plus the app's packaged `relay\DrishtiRemote.Server.dll`. When the card says **Runtime ready**, follow the README beginner steps (Option A): click **Start**, then **Pause/Resume**, **Stop**, or **Close** as needed.
- **If .NET is not installed (or only an older .NET 8/9/10 is installed):** the app still runs (it is self-contained), but **Start** stays greyed out. Either run the self-contained `DrishtiRelay-win-x64.zip` (`DrishtiRemote.Server.exe`, no installation needed — README Option B1), use Docker (Option A below), or install ASP.NET Core Runtime 11 (x64) and click **Refresh** in the card (README Option B2).
- Full novice walkthrough, Android/phone steps, and troubleshooting: see the **Relay server: beginner's step-by-step** section in the [README](../README.md#relay-server-beginners-step-by-step).

## Windows local quick start (no Docker)

From the repository root in PowerShell:

```powershell
# Foreground; Ctrl+C stops it. Builds the server first if needed.
powershell -ExecutionPolicy Bypass -File scripts/relay.ps1

# Or background mode: start, check, stop
powershell -ExecutionPolicy Bypass -File scripts/relay.ps1 -Background
powershell -ExecutionPolicy Bypass -File scripts/relay.ps1 -Status
powershell -ExecutionPolicy Bypass -File scripts/relay.ps1 -Stop
```

- The server listens on `0.0.0.0:47800`; `-Port 49000` changes the port and `-Build` forces a rebuild.
- Logs and the background PID file live in `%LOCALAPPDATA%\DrishtiRemote\` (`relay.log`, `relay.err.log`, `relay.pid`).
- Windows app: default **Relay URL** is `ws://127.0.0.1:47800`; turn on **Enable relay** in Settings.
- Android phone on the same Wi-Fi: set its **Relay URL** to `ws://<this-PC-IP>:47800`, allow inbound TCP `47800` in Windows Firewall (and UDP `47800` if you want P2P hole punching), and connect with the PC's 9-digit device ID.
- Minimal runtime: if you only run already-built server/app DLLs without the SDK, install **ASP.NET Core Runtime 11 (x64)**. It includes the .NET runtime used by the desktop app and ASP.NET Core used by the relay. The .NET 11 SDK already contains both.

## In-app local relay controls (Windows app)

The Windows app can manage a local relay process from **Settings → Local relay server** without Docker or a separate terminal. The controls require the .NET 11 runtime (**ASP.NET Core Runtime 11, x64**) to be installed and the packaged `relay\DrishtiRemote.Server.dll` (included in the Windows app release zip; development builds find `src/DrishtiRemote.Server/bin/<Debug|Release>/net11.0/`). When either is missing the buttons are disabled and the card explains what is needed.

- **Start** launches the server with the detected `dotnet` host on `0.0.0.0` and the port from **Relay URL** (for example `ws://127.0.0.1:47800`), using a random per-launch token for the loopback control endpoint. Only plain `ws://` root URLs on a valid port can be started locally; use a TLS reverse proxy for `wss://` in production. The server also binds UDP on the same numeric port for P2P reflection; if that UDP port is unavailable the relay still runs in relay-only mode.
- **Pause / Resume** refuses new host registrations (`register_failed` with `relay_paused`) and controller connect requests (`connect_failed` with `relay_paused`), while existing paired sessions keep relaying.
- **Stop** asks the server to shut down gracefully over the authenticated loopback endpoint. **Close** kills the relay process immediately and disconnects active sessions.
- The relay process is also stopped when the app exits. Its stdout/stderr is captured for failure details and lifecycle actions are written to the app log (no tokens or session content).

## Option A: Docker Compose (recommended)

From the repository root:

```bash
docker compose up -d --build
docker compose logs -f
```

This builds `drishti-relay:0.1.0`, publishes TCP port `47800` and UDP port `47800` (for optional P2P reflection), and restarts the container unless stopped.

Test it:

```bash
curl http://127.0.0.1:47800/healthz
```

Point the app's **Relay URL** at `ws://<server-ip>:47800` for a plain HTTP test.

To update:

```bash
git pull
docker compose build --pull
docker compose up -d
```

## Option B: single binary

Publish a self-contained server on any machine with the .NET 11 SDK:

```bash
dotnet publish src/DrishtiRemote.Server/DrishtiRemote.Server.csproj \
  -c Release -r linux-x64 --self-contained true -o publish/server
./publish/server/DrishtiRemote.Server
```

For Windows use `-r win-x64` and run `publish\server\DrishtiRemote.Server.exe`. Prebuilt archives are attached to GitHub releases.

Configuration:

- `DRISHTI_URLS` (or ASP.NET Core `urls`) controls the listen address. Default: `http://0.0.0.0:47800`.
- `DRISHTI_UDP_PORT` overrides the UDP reflection port used for P2P hole punching. Default: the port from `DRISHTI_URLS` (fallback `47800`). Set an invalid/zero value or leave the port unusable to disable reflection and run relay-only. The server binds a dual-stack IPv6 socket for IPv4 + IPv6 reflection when the OS supports it, otherwise IPv4 only.
- `ASPNETCORE_URLS` is also honored by the runtime.
- `DRISHTI_CONTROL_TOKEN` enables the loopback-only `POST /internal/control` lifecycle endpoint (`pause`, `resume`, `shutdown`) authenticated by the `X-Drishti-Control-Token` header. Leave it unset for normal standalone/Docker deployments.
- The app's Relay URL is separate: set it in Drishti Remote → Settings → Relay URL.

Example systemd unit (`/etc/systemd/system/drishti-relay.service`):

```ini
[Unit]
Description=Drishti Remote relay server
After=network-online.target
Wants=network-online.target

[Service]
Type=simple
User=drishti
WorkingDirectory=/opt/drishti-relay
Environment=DRISHTI_URLS=http://127.0.0.1:47800
ExecStart=/opt/drishti-relay/DrishtiRemote.Server
Restart=always
RestartSec=3
NoNewPrivileges=true
PrivateTmp=true

[Install]
WantedBy=multi-user.target
```

Then `systemctl enable --now drishti-relay`. Binding to `127.0.0.1` is intentional when a reverse proxy terminates TLS.

## TLS with a reverse proxy

Use a reverse proxy for HTTPS/WSS. Caddy is the simplest option; an example is in [`deploy/Caddyfile.example`](../deploy/Caddyfile.example):

```caddyfile
relay.example.com {
    reverse_proxy 127.0.0.1:47800
}
```

Caddy obtains certificates automatically and proxies WebSockets. Nginx needs explicit upgrade headers:

```nginx
server {
    listen 443 ssl;
    server_name relay.example.com;

    # ssl_certificate / ssl_certificate_key ...

    location / {
        proxy_pass http://127.0.0.1:47800;
        proxy_http_version 1.1;
        proxy_set_header Upgrade $http_upgrade;
        proxy_set_header Connection "upgrade";
        proxy_set_header Host $host;
        proxy_set_header X-Forwarded-For $proxy_add_x_forwarded_for;
        proxy_read_timeout 3600s;
    }
}
```

Set the app's Relay URL to `wss://relay.example.com`.

P2P hole punching uses UDP reflection directly on the relay host, not through the HTTP reverse proxy. Keep the relay's UDP port reachable on IPv4 (and IPv6 if you use IPv6 P2P) (for example allow UDP `47800` in the firewall). If only TCP through the proxy is reachable, P2P negotiation fails safely and every session uses the relayed WebSocket path.

## Firewall and network

- Allow inbound TCP `47800` (or `443` when using a TLS proxy) on the relay host.
- Optional P2P: allow inbound UDP `47800` (or `DRISHTI_UDP_PORT`) on the relay host. The reflection endpoint is a tiny stateless nonce echo used only for NAT endpoint discovery.
- The relay needs outbound internet only for updates/telemetry-free package pulls; it does not call out at runtime.
- Hosts and controllers need outbound access to the relay URL. They do **not** need inbound ports when using the relay; for P2P hole punching they also send/receive UDP to the relay's UDP port and to each other's discovered endpoints (outbound-initiated, with relay fallback). Clients that must reach the relay through an HTTP proxy can configure an optional HTTP/HTTPS proxy URL in **Settings → Hosting & network** (HTTP CONNECT, no credentials/paths); direct TCP and P2P UDP bypass the proxy.
- For direct connections instead, allow inbound TCP on the host's direct port (default `47821`) and share `host:port`.

## Endpoints

| Endpoint | Purpose |
|---|---|
| `GET /` | Static landing page with brand mark |
| `GET /favicon.svg` | Vector brand icon |
| `GET /favicon.ico` | Multi-size ICO brand icon |
| `GET /healthz` | JSON status with paused flag, online hosts, active session counts, and `udpPort` (null when P2P reflection is off) |
| `GET /api/info` | Server name, version, protocol version, counts, and `udpPort` |
| `WS /ws/host` | Host registration and session frames |
| `WS /ws/control` | Controller connect requests and session frames |
| `UDP 47800` | Stateless dual-stack UDP endpoint reflection for P2P hole punching (when enabled; `DRR1` nonce request → `DRA1` IPv4 / `DRA6` IPv6 observed-endpoint response) |
| `POST /internal/control` | Loopback-only pause/resume/shutdown when `DRISHTI_CONTROL_TOKEN` is set (used by the app-local launcher) |

## Scaling and limits

A single process handles many hosts and sessions; it keeps only WebSocket state. Current server limits:

- 8 active sessions per host.
- 30 pending controller connects per minute per host.
- 16 MiB maximum WebSocket message; 2 MiB maximum base64 text relay payload.
- 20-second WebSocket keep-alive.

For large deployments, run multiple relay instances behind a load balancer with sticky sessions, or run per-region relays and configure different Relay URLs per client. There is no shared state between instances yet.

## Troubleshooting

- **App shows "Relay error"** — confirm `curl /healthz` works on the server, the URL uses `ws://` or `wss://`, and no proxy strips the `Upgrade` header. The host tries the relay once at start and does not retry automatically; after fixing the server or network select **Check relay** on the host's This PC/Host screen (Windows/Android).
- **"That device ID is already online"** — the host is registered twice (two app instances or a stale connection). Stop the duplicate or generate a new device ID in Settings.
- **`connect_failed: offline`** — the host is not connected to the same relay or its relay URL differs.
- **`relay_paused`** — the relay is paused (likely via **Settings → Local relay server**); choose **Resume** or wait for the host to unpause it.
- **`host_busy`** — the host already has 8 sessions.
- **`rate_limited`** — too many connect attempts in a minute; wait and retry.
- **TLS issues** — browsers/apps reject self-signed certificates. Use a trusted certificate or a private CA installed on both machines.

## Security notes

- The relay is intentionally outside the trust boundary for session content. SRP-6a and AES-256-GCM run end-to-end between host and controller.
- Still treat the relay host as security-sensitive: keep it patched, restrict SSH/admin access, and do not log request bodies.
- The server does not require accounts or store session data. Anyone who knows a host's 9-digit ID can attempt a connection, but must pass SRP and (for attended sessions) obtain approval on the host.
- Prefer `wss://` on untrusted networks so metadata and connection contents are protected in transit as well.
