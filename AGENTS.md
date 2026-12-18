# Drishti Remote — Project State & AI Handoff

> **This file is the single source of truth for the project.** Update it whenever architecture, status, commands, or decisions change. Other AIs/developers should read this first.

Last updated: 2026-12-18

## 1. What we are building

**Drishti Remote** (working name; दृष्टि = "vision/sight") is an open-source remote desktop application.

- **Now:** Windows 10/11 desktop app (host + controller in one app) with modern UI.
- **Later:** Linux and Android clients/hosts with the same core protocol.
- **License:** GNU Affero General Public License v3.0 (AGPL-3.0). Chosen to keep the client and self-hosted server open, including when offered as a network service.
- **Repository:** `https://github.com/NaveenKumarYeluri/drishti-remote` (to be created/pushed once the first working build passes; GitHub CLI is authenticated as `NaveenKumarYeluri`).

### Product goals / modern features
- Remote screen viewing and mouse/keyboard control over LAN or internet.
- Hybrid connectivity:
  - **LAN discovery** (UDP broadcast) + **direct TCP** connections (no server required).
  - **Optional self-hosted rendezvous/relay server** for 9-digit ID connections and NAT fallback.
  - Direct UDP hole-punching is intended for internet P2P; relay is the guaranteed encrypted fallback. (Status: see roadmap below.)
- **Security:** end-to-end encryption (SRP-6a PAKE + AES-256-GCM), rotating one-time code for attended sessions, host approval required by default, opt-in unattended mode protected by a stored SRP verifier (no plaintext password stored).
- Multi-monitor selection, adaptive JPEG stream settings (quality/FPS/scale), cursor rendering, clipboard text sync, fullscreen viewer, session history, light/dark theme.
- GitHub Actions CI/release builds.

## 2. Agreed decisions (Q&A with owner)

| Topic | Decision |
|---|---|
| UI stack | **Avalonia 11.3.24 + .NET 10 (C#)**. Shared core library; Windows capture/input via Win32; cross-platform future. |
| Connectivity | **Hybrid.** LAN/direct without server; optional lightweight self-hosted rendezvous + relay server. Server footprint target: ~30–80 MB RAM idle. |
| Security | **Both modes, approval by default.** One-time code + host approval for attended; opt-in unattended with password/verifier. |
| Name | **Drishti Remote** (working name). Alternatives suggested: Doot Remote, Sahaj Remote. |
| License | **AGPL-3.0**. |
| Build environment | Owner's PC has limited RAM/CPU and other apps running. **Local builds must be capped**; GitHub Actions is the authoritative full build. |
| Server deployment | Self-hosted by user (Docker or single binary). No hosted service is bundled. Default local relay URL: `ws://127.0.0.1:47800`. |

## 3. Resource rules for AI/developers

- Owner's machine: Windows, no admin, no Node/Rust/Visual Studio. Installed **portable .NET 10 SDK** at `%USERPROFILE%\.dotnet\dotnet.exe` (version 10.0.405). Do not install large extra toolchains unless strictly necessary.
- Use `scripts/build.ps1` (caps MSBuild at 2 workers, disables shared compiler/MSBuild servers, disables telemetry) or equivalent env vars:
  - `DOTNET_CLI_TELEMETRY_OPTOUT=1`
  - `DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER=1`
  - `DOTNET_gcServer=0`
  - `dotnet build -m:2 -p:UseSharedCompilation=false`
- Prefer `dotnet build`/`dotnet test`; avoid restore loops. Full release publishing belongs in GitHub Actions.
- No secrets in repo. GitHub CLI (`gh`) is logged in on this machine; creating/pushing the public repo is allowed once build is green.
- **Git commits:** owner requires meaningful, small commits — one feature or bug fix per commit, conventional commit prefixes (`feat(core):`, `fix(app):`, `build:`, `docs:`, `test:`, `ci:`). Never squash unrelated work into one commit. Commit only after the related build/tests pass (or clearly note WIP).

## 4. Repository layout

```
DrishtiRemote.slnx                     Solution (new XML solution format)
Directory.Build.props                  Shared MSBuild properties
global.json                            Pins .NET SDK feature band
AGENTS.md                              This file
README.md, LICENSE, docs/              User/developer documentation
scripts/build.ps1                      Resource-capped local build helper
src/
  DrishtiRemote.Core/                  net10.0 shared core: SRP, AES-GCM channel, transports, relay client, LAN discovery, protocol, handshake, settings models
  DrishtiRemote.Platform.Windows/      net10.0-windows Win32 screen capture, input injection, clipboard, startup
  DrishtiRemote.Server/                net10.0 ASP.NET Core relay/rendezvous server (WebSockets)
  DrishtiRemote.App/                   net10.0-windows Avalonia desktop UI
tests/
  DrishtiRemote.Tests/                 xUnit tests (crypto, protocol, integration)
.github/workflows/                     ci.yml, release.yml
docs/                                  ARCHITECTURE.md, PROTOCOL.md, SELF_HOSTING.md, SECURITY.md, ROADMAP.md
```

## 5. Architecture (implemented design)

### 5.1 Transports
- `ITransport`: text frames (handshake/signaling) + binary frames (encrypted session packets). `ReceiveAsync` is pull-based.
- `TcpTransport`: 1-byte kind + 4-byte big-endian length + payload. Used for direct/LAN connections.
- `RelayClient` + `RelaySessionTransport`: persistent `ClientWebSocket` per app to the server.
  - Host WS `/ws/host`: registers `{deviceId, name, platform, version}`; receives `incoming`, `relay`, `peer_left`; sends `relay`, `close_session`, binary.
  - Controller WS `/ws/control`: sends `connect`, `relay`, `close_session`, binary; receives `session_created`, `connect_failed`, `relay`, `peer_left`.
  - Session binary frames over WS are `[16-byte session GUID][AES-GCM ciphertext+tag]`; server routes by GUID and forwards unchanged to the peer. Text handshake relay is base64 inside JSON `relay` messages.
  - Server maps only paired participants; rejects relay attempts from non-participants; limits message/session sizes.

### 5.2 Handshake (end-to-end, server cannot read content)
1. Controller sends `srp_hello { v:1, auth:"code"|"password", name }`.
2. Host chooses verifier: OTP-based (attended, fresh salt) or stored unattended verifier. Sends `srp_challenge { salt, B }` (or `srp_error`).
3. Controller sends `srp_proof { A, m1 }`; host verifies M1. Bad proof → `srp_error auth_failed`.
4. Host sends `srp_ok { m2 }`; both derive AES-256-GCM directional keys via HKDF-SHA256 from SRP key K.
5. Attended: host UI shows consent dialog (controller name, mode, 60s timeout, Deny default). On allow host sends encrypted control `accepted`, else `rejected` and closes. Unattended: host auto-accepts after SRP success.
6. Controller sends encrypted `hello`; host replies `session_info { hostName, displays, capabilities }` and starts video pump.

### 5.3 SRP-6a parameters
- RFC 3526 2048-bit MODP group 14 (`g=2`), SHA-256, identity `"drishti"`.
- `k = SHA256(N | PAD(g))`; `x = SHA256(salt | SHA256(I | ":" | P))`; `v = g^x mod N`.
- `A = g^a`, `B = k*v + g^b`, `u = SHA256(PAD(A) | PAD(B))`.
- `M1 = SHA256((SHA256(N) XOR SHA256(g)) | SHA256(I) | salt | PAD(A) | PAD(B) | K)`.
- `M2 = SHA256(PAD(A) | M1 | K)`; `K = SHA256(PAD(S))`.
- Session keys: `HKDF-SHA256(ikm=K, info="drishti/c2h/v1" | "drishti/h2c/v1")`.
- OTP: 8 chars from unambiguous 32-char alphabet (`ABCDEFGHJKLMNPQRSTUVWXYZ23456789`), displayed `XXXX-XXXX`, 40 bits entropy, rotates every 5 minutes and after each successful attended session.
- Device ID: 9 digits, generated once and persisted.

### 5.4 Secure session frames
- `SecureChannel`: AES-256-GCM, 16-byte tag, implicit nonce = 4 zero bytes + 8-byte big-endian counter. Separate send/receive keys. Counter mismatch/tamper → `CryptographicException` and session closes.
- Plaintext packet layout: `[kind:1][payload]`
  - `1` VideoFrame: header `width u32, height u32, x i32, y i32, format u8 (0=JPEG), frameId u32, timestampMs i64` (all little-endian) + JPEG bytes.
  - `2` Control: UTF-8 JSON (`ControlMessage`, camelCase, nulls omitted).
  - `3` Clipboard: UTF-8 text.
- Control types (controller→host): `hello`, `select_display`, `set_stream`, `mouse_move`, `mouse_button`, `mouse_wheel`, `key`, `text`, `clipboard_get`, `clipboard_set`, `ping`, `disconnect`.
- Control types (host→controller): `session_info`, `accepted`, `rejected`, `pong`, `clipboard`, `notice`, `error`.

### 5.5 Server
- ASP.NET Core minimal API, default `http://0.0.0.0:47800`, `/ws/host`, `/ws/control`, `/healthz`, `/api/info`, landing page.
- TLS expected via reverse proxy (Caddy/Nginx) or Kestrel cert config; docs cover this.
- UDP hole-punch coordination (planned, not yet implemented): see roadmap.

### 5.6 Windows platform
- Screen capture: GDI `BitBlt` from screen DC into top-down 32bpp DIB section, cursor drawn with `DrawIconEx`, encoded/resized as JPEG with SkiaSharp 2.88.9 (matching Avalonia's Skia version). Monitor enumeration via `EnumDisplayMonitors`.
- Input: `SendInput` (absolute virtual-desktop mouse coordinates, virtual keys with scan codes, Unicode text events).
- Clipboard: Win32 `CF_UNICODETEXT` get/set with retries.
- Startup: `HKCU\Software\Microsoft\Windows\CurrentVersion\Run`.

## 6. Roadmap / status checklist

### Phase 0 — Skeleton
- [x] Install portable .NET 10 SDK (10.0.405) at `%USERPROFILE%\.dotnet`
- [x] Create solution + core/server/platform/tests projects
- [ ] Add Avalonia app project
- [ ] Add `scripts/build.ps1`, Git repo, `.gitignore`, `global.json`

### Phase 1 — Core security & protocol
- [ ] `Srp` (client/host/verifier)
- [ ] `SecureChannel` (AES-GCM, directional keys, counters)
- [ ] `ControlMessage` DTO + serializer + `SessionPacketCodec` / `VideoFrameCodec`
- [ ] `ITransport`, `TcpTransport`
- [ ] `SessionHandshake` (host + controller)
- [ ] Unit tests for SRP, channel, codecs

### Phase 2 — Server
- [ ] `RelayHub` + WS endpoints + health/info + landing page
- [ ] `RelayClient` + `RelaySessionTransport` in Core
- [ ] Tests for relay routing and unauthorized relay rejection

### Phase 3 — LAN + Windows platform
- [ ] LAN discovery announcer/listener
- [ ] Screen capture (monitors, cursor, JPEG, resize, frame hash)
- [ ] Input injection (mouse, wheel, keys, Unicode text)
- [ ] Clipboard + startup manager

### Phase 4 — Avalonia app
- [ ] App project, theme resources, icon, manifest
- [ ] Settings/session history persistence
- [ ] HostService: direct listener, relay loop, OTP rotation, consent, sessions, banner
- [ ] ControllerService: direct + relay connect, handshake
- [ ] Main window + sidebar + pages (Home, Connect, Sessions, Settings, About)
- [ ] Consent dialog + active-session banner + viewer window with input/clipboard/fullscreen
- [ ] End-to-end self-test (same PC via localhost relay and direct)

### Phase 5 — CI, docs, release
- [ ] GitHub Actions `ci.yml` (build + test + server Docker build)
- [ ] GitHub Actions `release.yml` (Windows app zip, server win/linux binaries, GitHub release)
- [ ] README, LICENSE (AGPL-3.0), SECURITY, ARCHITECTURE, PROTOCOL, SELF_HOSTING, ROADMAP, CONTRIBUTING
- [ ] Dockerfile + docker-compose + Caddy example
- [ ] Create/push GitHub repo, verify Actions run, publish v0.1.0 pre-release

### Phase 6 — post-MVP ideas
- [ ] UDP hole punching / direct P2P (LiteNetLib or custom reliable UDP; server UDP coordinator)
- [ ] Unattended service / Windows service mode, UAC elevation support
- [ ] File transfer, audio forwarding, chat, session recording, address book, Android/Linux hosts
- [ ] H.264/AV1 hardware encoding, WebRTC transport, code signing
- [ ] SPAKE2/Noise upgrade and external security audit

## 7. Build / test commands (resource-capped)

```powershell
# Build everything locally (max 2 workers, no shared compiler):
powershell -ExecutionPolicy Bypass -File scripts/build.ps1

# Or directly:
$env:DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER='1'
$env:DOTNET_CLI_TELEMETRY_OPTOUT='1'
$env:DOTNET_gcServer='0'
& "$env:USERPROFILE\.dotnet\dotnet.exe" build DrishtiRemote.slnx -m:2 -p:UseSharedCompilation=false

# Tests only
& "$env:USERPROFILE\.dotnet\dotnet.exe" test tests/DrishtiRemote.Tests -m:2 -p:UseSharedCompilation=false --no-restore
```

Run server locally:
```powershell
& "$env:USERPROFILE\.dotnet\dotnet.exe" run --project src/DrishtiRemote.Server -c Debug --no-build
```
Default server: `http://127.0.0.1:47800` (host/controller relay URL `ws://127.0.0.1:47800`).

Run app locally (after build):
```powershell
& "$env:USERPROFILE\.dotnet\dotnet.exe" run --project src/DrishtiRemote.App -c Debug --no-build
```

App data: `%APPDATA%\DrishtiRemote\settings.json`; logs: `%LOCALAPPDATA%\DrishtiRemote\logs\`.

## 8. Current status / notes for next AI

- Workspace was empty at start; no git repo yet.
- Installed portable .NET SDK 10.0.405. `dotnet new sln` produced `DrishtiRemote.slnx` (new solution format).
- Projects currently created: `DrishtiRemote.Core`, `DrishtiRemote.Server`, `DrishtiRemote.Platform.Windows` (template target is `net10.0`; must be changed to `net10.0-windows`), `DrishtiRemote.Tests`. `DrishtiRemote.App` not created yet.
- No application code written yet at the time of this entry. Next step: write Core security/protocol code, build with capped workers, add tests.
