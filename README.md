<p align="center">
  <img src="assets/branding/drishti-icon.svg" width="112" height="112" alt="Drishti Remote icon">
</p>

# Drishti Remote

**दृष्टि** (Drishti) means *vision*. Drishti Remote is an open-source remote desktop application for Windows, with an initial Linux build, built with .NET 11 and Avalonia UI. It lets you view and control another PC over your local network or across the internet, with end-to-end encryption and an optional self-hosted relay server.

> **Status:** early preview (v0.1.0). The Windows app, relay server, and test suite are working and build in CI, but the project has not yet had an external security audit. Treat it as a promising preview rather than a production replacement for your current remote-access tool.

## Features

- **Remote screen viewing and control** — mouse, wheel, keyboard shortcuts, Unicode text, multi-monitor selection with live display-layout refresh (hosts re-announce `session_info` when monitors change; Android hosts also handle rotation and configurable 1280/1920/2560 capture caps), fullscreen viewer.
- **View-only sessions** — turn on **View only** on the Connect page to watch the remote screen without mouse/keyboard control, clipboard sync, or file transfer. The host ignores input and file requests for that session, the consent dialog says the request is view only, and the viewer shows a `VIEW ONLY` badge.
- **Hybrid connectivity**
  - **LAN discovery** — nearby Drishti Remote PCs appear automatically on the This PC page.
  - **Direct TCP** — connect straight to a host (`host` or `host:port`) with no server involved.
  - **Self-hosted relay** — connect across networks using a 9-digit device ID through your own lightweight relay/rendezvous server. The server forwards encrypted packets and never sees your screen, input, code, or password.
- **Direct P2P (UDP hole punching)** - when both peers and the relay server support it, the relay advertises an optional dual-stack UDP reflection port, the peers spread candidates across multiple UDP ports and IPv4/IPv6 as available, probe each other, and upgrade the session to a reliable encrypted direct UDP path. If hole punching fails (for example symmetric NAT or blocked UDP), the session falls back to the relay before the handshake starts. The relay session stays on standby after a successful upgrade, and if the direct UDP path later drops, the same encrypted session continues through the relay automatically (no reconnect or lost handshake). Enabled by default and can be turned off with **Settings → Hosting & network → Direct peer-to-peer (UDP hole punching)** on the host. The relay's UDP port (default `47800/udp`) must be reachable for the reflection step; IPv6 is used when the relay host and peers have IPv6 connectivity.
- **HTTP proxy support** - an optional HTTP/HTTPS proxy URL in **Settings → Hosting & network → HTTP proxy (optional)** routes relay WebSocket connections (both hosting and connecting) through an HTTP CONNECT proxy. Leave it blank for a direct connection; credentials and proxy paths are not accepted.
- **IPv6 and address fallback** - local direct-address hints include bracketed IPv6 unique-local/global addresses, and direct TCP connections race IPv6/IPv4 DNS results with a 250 ms happy-eyeballs stagger so a filtered address family does not stall the connection.
- **Security**
  - End-to-end encryption using **SRP-6a** (PAKE) to derive **AES-256-GCM** directional session keys. The relay cannot read or modify session content.
  - **Attended sessions** use a rotating 8-character one-time code (every 5 minutes and after each session) plus explicit host approval with a 60-second countdown. Deny is the default, and incoming requests bring the app forward and flash the taskbar button. **View-only** requests are labeled in the consent dialog.
  - **View-only enforcement** is applied by the host for the whole session (input, clipboard sync, and file transfer are ignored or rejected) and again locally by the controller, so an older host that ignores the request still cannot receive input from the viewer.
  - **Unattended access** is opt-in and stores only a salted SRP verifier — never the plaintext password.
  - Counter-based AES-GCM nonces; a mismatched or tampered frame terminates the session.
- **Modern viewer** — live stream presets (Balanced, High quality, Text & office, Low bandwidth), resolution/FPS/ping stats, clipboard sync, a collapsible right-side pane that is pinnable or auto-hides when you click the remote screen and holds tabs for encrypted in-session **Chat** and **Files / shared-file history**, remote notice toasts, connection-lost overlay with quick **Reconnect** (reuses the in-memory request while the peer stays hosting; if the host rotated its code or authentication fails, the overlay asks for the current one-time code formatted automatically as `XXXX-XXXX` or for the unattended password and retries in memory), F11 fullscreen.
- **Clipboard sync (text, images, and copied files)** — clipboard text (UTF-8), PNG images (up to 12 MB), and copied file lists (up to 8 files, 16 MB each, 32 MB total) sync in both directions with content-signature echo suppression. Copied-file batches use the encrypted resumable file-transfer path; on host → controller clipboard batches the viewer saves the files automatically in `Downloads\DrishtiRemote` (no prompt, limited as above) and then applies them to the local clipboard. View-only sessions ignore clipboard images and copied files, and older peers simply ignore the new image packet/optional fields (plain-text sync keeps working).
- **File transfer (both directions)** — send files between controller and host over the encrypted session (2 GB limit, 64 KB chunks, progress bar with percent and transferred/total bytes). The receiving PC saves files in `Downloads\DrishtiRemote` with a sanitized, collision-free name. Active sends can be paused/resumed between chunks; failed/canceled files can be retried or dismissed from the viewer's Files pane or This PC, and cancelling either side clears stale progress/pending state so the next transfer starts immediately. Interrupted or cancelled resumable transfers keep a staged partial under `.drishti-partials`; sending the same file again resumes from the last completed chunk (progress shows "Resuming"), and unused staged partials are pruned after 14 days. Regular files sent by the host prompt the viewer with Receive/Decline first, with an option to auto-accept files from that host for the rest of the session; regular files sent by controllers prompt the Windows host with Receive/Decline unless **Settings → Hosting & network → Auto-accept files from controllers** is enabled or the user chose auto-accept for the rest of that session. Clipboard copied-file batches still sync automatically. The host's This PC page adds a **Send file** button per active session. File transfer is disabled in view-only sessions.
- **In-session chat** — send end-to-end encrypted text messages over the active session (up to 2000 characters per message). The viewer toolbar opens the right-side pane's Chat tab (with pin/hide, unread counts, and notice toasts); the host's This PC page has a **Chat** button per active session that opens a chat window, shows unread message counts on the session button and in an app-wide banner, and keeps an in-memory transcript for the session (never written to settings or logs). Chat stays available in view-only sessions because it does not control the remote PC, and older peers ignore the unknown control message.
- **System audio (host opt-in, Windows)** - when **Settings → Hosting & network → Share system audio** is turned on, the host streams its default playback device's audio to connected viewers inside the encrypted session (48 kHz, 16-bit stereo PCM, or negotiated IMA ADPCM ~4:1 when the controller advertises support, with automatic legacy PCM fallback). The viewer toolbar shows **Mute / Unmute** while audio is available; playback starts with the first audio chunk and stops when the session ends. Audio stays available in view-only sessions, is never written to recordings, and older hosts/controllers simply ignore audio packets. Off by default.
- **Address book** - saved computers keep a custom display name, favorites, groups, and an optional per-device relay server URL. Search and filter saved devices by group/favorites, edit them inline, and reconnect with one click (the Connect page shows which saved relay server a device will use). Saved devices are stored locally in `settings.json`; the one-time code or unattended password is never saved.
- **Desktop app** — dark/light/system Fluent theme, sidebar navigation (This PC, Connect, Sessions, Settings, Recordings, Updates, Logs, Unattended, Appearance, About), address book with custom names/groups/favorites/per-device relay URLs, session history, Start with Windows option, privacy-safe rotating logs (up to 5 files × 512 KB; never logs passwords, codes, clipboard content, chat messages, or screen contents) with a dedicated **Logs** page for export, open folder, refresh, per-file delete, delete older than N days, keep only the latest N files, or delete all.
- **In-app local relay** — in **Settings → Local relay server**, start, pause/resume, stop, or force-close a relay process on this PC. Starting listens on `0.0.0.0` using the port from your **Relay URL**; pausing refuses new host registrations and controller connection requests while existing sessions keep relaying. The controls are disabled unless the .NET 11 runtime (ASP.NET Core Runtime 11, x64) and the packaged `relay\DrishtiRemote.Server.dll` are present.
- **In-app updates** — the sidebar **Updates** page checks GitHub Releases for a newer Windows version. Automatic checks are opt-in (off by default) with daily, weekly, monthly, or custom every-N-days frequency, and **Check now** always works. Downloads are verified against the release SHA-256 checksum and staged before **Restart and install** replaces the app; settings, saved devices, and history are kept. Optional beta channel (pre-releases) and optional automatic download (still asks before restarting); skip a version until a newer one appears.
- **Session recording** — record incoming viewer video locally from the viewer toolbar to a `.drishtirec` file, with a `REC` indicator visible in fullscreen too. Recording stays on the controller PC (no host notification or protocol change), works in view-only sessions, and saves automatically when you stop, disconnect, or close the viewer. The sidebar **Recordings** page lists the latest N recordings (choose 5, 10, or any custom limit; older files stay in the folder), opens them in a built-in player with play/pause and a seek slider, can delete individual recordings after confirmation, and can export a recording to a constant-rate Motion JPEG AVI or a variable-frame-rate QuickTime MOV (optionally re-encoded to a capped resolution).
- **Windows service / headless unattended host** — `DrishtiRemote.exe --host` runs a windowless host for the current interactive session, or install `service.ps1` (included in the release zip and repository `scripts\`) to run a LocalSystem supervisor that launches a per-user host helper in each active signed-in Windows session. The service itself stays in session 0 and never captures there, so desktop capture/input/clipboard run in the interactive session where they work. Unattended-password connections work; attended one-time-code requests and regular file prompts are declined because there is no approval window. Settings changes hot-reload and the desktop app detects an active external host instead of starting a second one.
- **UAC elevation / secure-desktop awareness** — **Appearance & startup → Administrator elevation** offers **Restart as administrator** (Windows UAC `runas`, waiting for the old process to exit) so remote input can reach elevated apps. Windows still isolates the UAC secure desktop; when a non-default input desktop is active, the host pauses capture/input and shows a viewer notice, then resumes after it closes. Controlling the secure-desktop prompt itself is intentionally not enabled.
- **Linux host + controller (initial support)** — the shared Avalonia UI and headless `--host` build for Linux (`net11.0`) and a `DrishtiRemote-linux-x64.tar.gz` release archive is produced alongside the Windows zip. X11 hosts use native Xlib screen capture and XTest input; Wayland hosts use `grim` capture and `/dev/uinput` input. Clipboard text uses `wl-clipboard`/`xclip`/`xsel`; XDG autostart replaces the Windows Run key. See [Linux (initial support)](#linux-initial-support) for requirements and current gaps.
- **Open source** — licensed under **AGPL-3.0-or-later**.

## How connections work

| Route | When to use it | Requirements |
|---|---|---|
| **Direct TCP** | Same LAN, or across the internet if you forward the TCP port | Host reachable at `host:port` (default `47821`) |
| **Relay** | Different networks without port forwarding | Host and controller both reach the same relay server (default `ws://127.0.0.1:47800` during local testing) |
| **LAN discovery** | Finding nearby hosts | UDP broadcast/multicast on `47825`; selecting a discovered host fills in its direct address |

Both direct and relayed sessions run the exact same end-to-end handshake and encryption. The relay is a rendezvous and forwarding service only. When both peers and the relay support UDP hole punching, a relayed session first attempts to upgrade to a direct reliable UDP path (the relay's UDP reflection port is used only to discover public endpoints and exchange candidates); if that fails, the same encrypted session continues through the relay. The upgrade runs before the SRP handshake, so the handshake and every session packet are protected end-to-end in either case. A direct P2P or relayed session never exposes plaintext to the relay.

## Cross-network without a public IP (NetBird mesh VPN)

If the Windows host is behind CGNAT or a mobile hotspot and you do not want to run a VPS, Caddy, DDNS, or router port forwarding, join the Windows host and the Android controller to a private [NetBird](https://netbird.io) mesh network. NetBird is an open-source WireGuard-based overlay (built in Europe; the Cloud Free tier covers up to 5 users and 100 machines). It tries a direct peer-to-peer path and falls back to NetBird's encrypted relay when carrier NAT blocks direct UDP. NetBird can see connection metadata (device names, IPs, timing, bytes), but Drishti's SRP-6a + AES-256-GCM session encryption runs end-to-end inside the WireGuard tunnel, so NetBird and its relays cannot read your screen, input, clipboard, files, chat, or audio.

1. **Create a NetBird network** at `https://app.netbird.io` and choose **Peer-to-Peer Network** during onboarding (this is the right mode for a phone connecting to one PC; Remote Network Access is for reaching a whole LAN without installing NetBird on each device).
2. **Windows host:** install the official NetBird Windows client from `netbird.io` and sign in/connect. Find this PC's NetBird IP (for example `100.112.185.212`):
   ```powershell
   netbird status --ipv4
   ```
   The `/16` suffix shown in the desktop app is only the interface prefix length; use just the address. Allow Drishti's direct host port from the NetBird range (PowerShell as Administrator):
   ```powershell
   New-NetFirewallRule -DisplayName "Drishti Host 47821 (NetBird)" `
     -Direction Inbound -Protocol TCP -LocalPort 47821 `
     -RemoteAddress 100.64.0.0/10 -Action Allow
   ```
3. **Android controller:** install **JetBird** from F-Droid (`dev.bg.jetbird`; the official NetBird Android app also works — do not mix signing sources for the same app). In the NetBird dashboard open **Setup Keys -> Create**, then in JetBird enter the management server URL `https://api.netbird.io` (not `app.netbird.io`) and paste the setup key. Connect and accept Android's VPN permission. Android allows only one active VPN at a time.
4. **Connect with Drishti:** start the Drishti host on Windows, then in the Android app choose **Connect -> Direct** and enter `<Windows NetBird IP>:47821` (for example `100.112.185.212:47821`). Enter the host's one-time code and approve the request on the PC. No Drishti relay, domain, certificate, DDNS, VPS, or router port forwarding is needed.

Notes: this works from mobile data, mobile hotspots, and CGNAT networks. If NetBird cannot punch through carrier NAT, it automatically relays through its own encrypted relay; that adds some latency and mobile-data usage but keeps the Drishti stream end-to-end encrypted. Keep NetBird/JetBird connected while the session is active, and exempt them from aggressive battery optimization if the tunnel drops in the background. To control an Android host (Host tab) from Windows, use the same setup in reverse with the phone's NetBird IP and port `47821`; the Android host requires manual approval and keeps the screen/CPU awake while hosting (see the [Android repository README](https://github.com/NaveenKumarYeluri/drishti-remote-android)). Tailscale is a similar WireGuard mesh alternative; NetBird is documented here because its F-Droid Android path is fully open source.

## Quick start (Windows)

Requirements: Windows 10 or 11 (x64).

1. Download the latest `DrishtiRemote-win-x64.zip` from the [releases page](https://github.com/NaveenKumarYeluri/drishti-remote/releases) and extract it. The app zip includes `relay\DrishtiRemote.Server.dll` for the in-app local relay controls, which need the .NET 11 runtime (**ASP.NET Core Runtime 11, x64**) installed. Standalone relay archives (`DrishtiRelay-win-x64.zip`, `DrishtiRelay-linux-x64.tar.gz`) are attached to the same release.
2. Run `DrishtiRemote.exe` on both PCs.
3. **On the PC you want to control (host):** open Drishti Remote and look at **This PC**. Share the 9-digit **Device ID** and the current **Security code**. Use **Settings → Local relay server** to start a relay on this PC (see the beginner guide below), or use direct/LAN as appropriate.
4. **On the PC you are connecting from:** open **Connect**, choose **Internet · Device ID** (or **Local network · Direct**), enter the target and the one-time code, optionally turn on **View only** to watch without controlling, and select **Connect**.
5. **On the host:** review the connection request showing the controller's name, authentication type, connection route, and whether it is view only, then select **Allow** (or **Deny**). Nothing is shared until you allow it.
6. The viewer window opens. Use the toolbar to change stream quality, switch monitors, toggle fullscreen, or disconnect.

The one-time code is shown as `XXXX-XXXX`. The **Security code** field on the Connect page and the reconnect code prompt auto-insert the hyphen while you type, uppercase letters, remove spaces/extra hyphens, cap the code at eight characters, and accept a pasted formatted code. The unattended-password field is left unchanged.

To allow connections without anyone at the host, enable **Unattended access** on the sidebar **Unattended** page and set a password of at least 8 characters. Controllers then choose **Unattended password** instead of **One-time code**.

### Headless host and Windows service (unattended mode)

For an unattended host without the desktop window, use either the current-session headless mode or the Windows service:

- **Headless host (current session):** run `DrishtiRemote.exe --host` from a terminal or startup task. It loads the same `%APPDATA%\DrishtiRemote\settings.json`, advertises the configured relay/direct/LAN endpoints, and only accepts the stored **Unattended password**; attended one-time-code requests are refused immediately because there is no approval window. Regular files offered by controllers are declined unless **Auto-accept files from controllers** is enabled. Settings edited in the desktop app are detected and hot-reloaded (host restarts only when hosting options change), and incoming session history is saved back to `settings.json`. Logs go to `%APPDATA%\DrishtiRemote\logs`.
- **Windows service (starts at boot, launches an interactive helper after sign-in):** first enable **Unattended access** on the Unattended page so the helper has a verifier. Then in an **elevated PowerShell**:
  ```powershell
  # From the release zip (service.ps1 sits beside DrishtiRemote.exe) or repo scripts\:
  powershell -ExecutionPolicy Bypass -File .\service.ps1 -Action Install
  powershell -ExecutionPolicy Bypass -File .\service.ps1 -Action Status
  powershell -ExecutionPolicy Bypass -File .\service.ps1 -Action Stop      # or Start / Uninstall
  ```
  The script installs service `DrishtiRemoteHost` (LocalSystem, automatic start) with `DrishtiRemote.exe --service`. The service supervisor does **not** capture the session-0 desktop; it watches Windows Terminal Services sessions and launches one `DrishtiRemote.exe --host --parent-pid <service-pid>` helper **as the signed-in user inside each active interactive session** using `WTSQueryUserToken` + `CreateProcessAsUser`. Helpers stop when the user signs out/locks out of the active session or the service stops, and restart with backoff (5 s doubling up to 60 s) if they exit while the session stays active. No helper runs at the logon/lock screen; the interactive host is where capture, input, clipboard, and audio work. Service logs are written to `%ProgramData%\DrishtiRemote\logs` and helper logs to the user's `%APPDATA%\DrishtiRemote\logs`.
- **One host per session:** the GUI and a headless/service helper share a session-local host slot. If a helper is already hosting, opening the desktop app shows a **managed by the Windows service / headless host** banner and edits settings without starting a second host; the helper hot-reloads those changes. Starting a headless host while the GUI is already hosting exits with a clear message instead of colliding on ports.
- **Security notes:** only install the service from a trusted copy of the app; installing/removing it requires administrator rights. The service supervisor runs as LocalSystem only to launch per-session user helpers; the remote-access host itself runs as the logged-in user, not as SYSTEM. Unattended mode relies on a strong password and the stored SRP verifier, so keep the PC physically secure and use a long unique password. See [docs/SECURITY.md](docs/SECURITY.md).

### UAC elevation and secure desktop

Windows UIPI blocks a standard-user process from injecting input into elevated windows. Open **Appearance & startup → Administrator elevation** and select **Restart as administrator** when you need to control elevated apps over a session; Windows shows its own UAC prompt and the elevated copy waits for the old window to exit before starting. The card shows whether the app is currently elevated.

The UAC prompt itself is displayed on Windows' secure desktop (`Winlogon`), which a user-session process cannot capture or inject into even when elevated. When the active input desktop is not the normal `Default` desktop, Drishti Remote pauses screen capture and ignores remote input, and the viewer shows a notice that the Windows secure desktop is active. Capture/input resume when the normal desktop returns. Viewing or controlling the secure-desktop UAC prompt itself would require a SYSTEM desktop helper and is intentionally not enabled; use physical access or another remote management path for that UAC confirmation step.

## Linux (initial support)

The shared core and Avalonia UI now multi-target `net11.0` for Linux. Linux support is an initial implementation: the controller UI and headless host run from the same codebase, while Linux-specific capture/input has some compositor and feature limits.

- **Build/run from source:** you need the .NET 11 SDK (plus the desktop libraries Avalonia uses, for example `libx11-6`, `libice6`, `libsm6`, `fontconfig`, `libfreetype6`):
  ```bash
  dotnet build src/DrishtiRemote.App/DrishtiRemote.App.csproj -c Release -f net11.0
  dotnet run --project src/DrishtiRemote.App/DrishtiRemote.App.csproj -c Release -f net11.0
  # Headless unattended host for the current graphical session:
  dotnet run --project src/DrishtiRemote.App/DrishtiRemote.App.csproj -c Release -f net11.0 -- --host
  ```
  Release tags attach `DrishtiRemote-linux-x64.tar.gz` (self-contained app, framework-dependent `relay/`, and `packaging/linux/` helpers) with a `.sha256` file. Extract it and run `./DrishtiRemote`.
- **X11 sessions (`XDG_SESSION_TYPE=x11` or `DISPLAY`):** host screen capture uses Xlib `XGetImage` on the root window (combined X screen as one display) and input uses the XTest extension via `libX11`/`libXtst`. Physical keys map the controller's Windows virtual-key codes to X11 keysyms; Unicode text is typed through a temporary free-keycode mapping. No extra host packages are needed when libX11/libXtst are installed (they are standard on X11 desktops).
- **Wayland sessions (`XDG_SESSION_TYPE=wayland` or `WAYLAND_DISPLAY`):** capture shells out to `grim -t ppm -` (wlroots-compatible compositors such as Sway/Hyprland; install `grim`), and input uses a `/dev/uinput` virtual keyboard/mouse. To use uinput as a normal desktop user, install the udev rule and load the module:
  ```bash
  sudo cp packaging/linux/99-drishti-uinput.rules /etc/udev/rules.d/
  sudo udevadm control --reload-rules && sudo udevadm trigger
  sudo modprobe uinput
  # sign out/in after adding your user to the input group (or run the host as root)
  ```
  `packaging/linux/drishti-remote-host.service` is a sample systemd **user** unit for `--host` (adjust `ExecStart` to your extraction folder). Wayland text input supports printable ASCII with a US layout; non-ASCII characters are skipped on uinput for now. GNOME/KDE Wayland without a wlroots `grim`-compatible path need the xdg-desktop-portal + PipeWire screencast backend, which is not implemented yet.
- **Clipboard, audio, autostart, updates:** Linux clipboard sync is text-only through `wl-clipboard` (`wl-copy`/`wl-paste`) on Wayland or `xclip`/`xsel` on X11; clipboard images and copied-file batches are not implemented. Linux system-audio capture/playback is not implemented yet (host audio is not advertised; a Linux controller shows the one-time playback-unavailable notice if a Windows host offers audio). **Appearance & startup → Start with the system** writes `~/.config/autostart/drishti-remote.desktop`. Automatic in-app updates are Windows-only for now; download new Linux tarballs manually. The Windows `--service` and administrator-elevation features are Windows-only; use `--host` with the sample systemd user unit instead.
- **Current Linux gaps:** xdg-desktop-portal/PipeWire Wayland capture (for GNOME/KDE and permission-based capture), per-monitor capture selection, Linux audio, clipboard images/files, Wayland non-ASCII text, and real-hardware Linux QA. CI builds/publishes the Linux app and smoke-tests `--help` and headless `--host` startup on Ubuntu; pure Linux backend logic (session detection, PPM parsing, X11 pixel conversion, key maps, uinput event encoding, XDG autostart) is unit-tested on Windows CI.

### In-app updates (Windows)

Open the sidebar **Updates** page to see the installed version and the last check time.

- **Check now** always works, even with automatic checks off. Drishti Remote queries the public GitHub Releases list for `NaveenKumarYeluri/drishti-remote` with no credentials or device identifiers; it offers a release only when it is newer, matches the selected channel, and includes both `DrishtiRemote-win-x64.zip` and `DrishtiRemote-win-x64.zip.sha256`.
- **Check for updates automatically** is off by default. Turn the toggle on to check on startup, hourly while running when due, and on the chosen **Daily / Weekly / Monthly / Custom days (1–365)** interval. **Beta channel (pre-releases)** is off by default, so only stable releases are offered.
- **Download** streams the zip, verifies its SHA-256, and extracts it to `%LOCALAPPDATA%\DrishtiRemote\updates\<version>\payload`. **Download updates automatically** (off by default) does this right after a check finds an update. Either way, you still choose when to install.
- **Restart and install** launches a hidden helper that waits for Drishti Remote to exit, copies the staged files over the app folder with `robocopy`, and starts `DrishtiRemote.exe` again. Settings, saved devices, and history live under `%APPDATA%` and are kept.
- Keep the app in a folder your Windows user can write to; if the folder is read-only (for example Program Files without elevation), the app reports it and you can re-extract the release zip manually. Builds run from source, or folders without `DrishtiRemote.exe`, cannot self-update.
- Older releases that predate the `.sha256` asset are not offered automatically; update those manually from the releases page.

### Direct P2P (UDP hole punching)

When you connect by 9-digit ID through a relay server that supports P2P, Drishti Remote tries to upgrade the session to a direct UDP path before starting the SRP handshake:

- The relay server runs a small UDP reflection port (by default the same numeric port as the relay WebSocket, for example `47800/udp`, or set `DRISHTI_UDP_PORT`). On dual-stack hosts it answers IPv4 (`DRA1`) and IPv6 (`DRA6`) reflection requests on one socket. Each peer binds up to two UDP sockets per available address family (four ports total), reflects all of them, exchanges public and local IPv4/IPv6 candidates over the relay WebSocket pair, and sends small probe/ack packets to open NAT mappings. Multiple candidate ports improve success behind port-preserving/multi-mapping NATs, and IPv6 candidates can connect directly when both ends have IPv6.
- If both sides agree on a socket pair and succeed, the session switches to an encrypted reliable UDP transport (IPv4 or IPv6) while the relay session stays open on standby. The viewer, host consent dialog, active session list, and history show **Direct P2P** / **P2P**. If probing or validation fails, both sides cleanly abort and continue through the relay with no interruption to the handshake. New peers use a version 3 offer with failover support and a `DRP2` probe with socket selection; older version 1/2 peers keep working through their existing paths.
- If a direct UDP path stops making progress mid-session, the peers wrap frames with sequence numbers/ACKs and replay any unacknowledged frames over the retained relay session automatically, deduplicating replays; the viewer/active-session labels and history switch to **Relay** and the session continues without a fresh handshake or re-entering the code.
- P2P is enabled by default on the host and can be turned off with **Settings → Hosting & network → Direct peer-to-peer (UDP hole punching)** (takes effect after hosting restarts). Existing hosts/servers that do not advertise P2P never trigger the negotiation, preserving compatibility.
- Current limits: hole punching can still fail behind symmetric NATs, carrier-grade NAT, or firewalls that block UDP (the pre-handshake relay fallback is automatic); mid-session fallback requires both peers and the relay session to remain reachable and currently triggers when UDP makes no acknowledged progress for about 4 seconds. For the relay server, allow inbound UDP on the relay port (IPv4 and, if you use it, IPv6) if you want P2P across the internet. See [docs/SELF_HOSTING.md](docs/SELF_HOSTING.md) for `DRISHTI_UDP_PORT` and firewall details.

### System audio

System audio forwarding is **off by default**. On the host PC, open **Settings → Hosting & network** and turn on **Share system audio**; the host then captures the Windows default playback device (WASAPI loopback) for each connected session and sends it encrypted to the viewer.

- The viewer toolbar shows a **Mute / Unmute** button when the host advertises audio. Playback starts automatically when the first chunk arrives; if no output device is available, the viewer shows a one-time "Audio playback is unavailable on this PC." notice.
- Audio is available in view-only sessions (it is host-to-controller only), is part of the end-to-end encrypted session, and is never saved to disk or included in session recordings. When the controller advertises ADPCM support in the handshake the host negotiates IMA ADPCM (packet kind 7, about 4x smaller than PCM) for that session and decodes back to PCM in the controller; older controllers keep receiving legacy PCM (packet kind 6). If the host has no audio device or capture fails to start, the session continues normally without audio and older peers simply ignore the audio packets.
- Changing **Share system audio** restarts hosting so the new setting applies to the next session.

### Session recording

While connected to a remote PC, select **Record** in the viewer toolbar. A red `REC 00:12` indicator appears over the video (and remains visible in fullscreen). Select **Stop recording** to finish the file; if you disconnect, the remote session ends, or you close the viewer while recording, the recording is finalized automatically.

- Recordings capture the incoming remote **video frames only** (no audio, chat, clipboard, or file transfers). Recording is local to the controller PC, is not announced to the host, and works in view-only sessions too. The file stores remote screen contents unencrypted on your PC; make sure you have consent to record and protect the recordings folder.
- Files are written as `session-YYYYMMDD-HHMMSS.drishtirec` in `%USERPROFILE%\Videos\DrishtiRemote\Recordings` (the folder is created on first use). Recordings are written to a `.part` file and renamed when finalized. A recording auto-stops at 500,000 frames or roughly 4 GiB and saves what was captured.
- Open the sidebar **Recordings** page to see recent recordings (newest first, limited to the configured count with older files kept in the folder), open the recordings folder, delete individual recordings, or select **Play** to open the built-in player (play/pause, seek slider, current frame size and time). Recordings are `.drishtirec` files and play in the app; use **Export AVI** in the player to save a standard Motion JPEG AVI copy, or **Export MOV** for a variable-frame-rate QuickTime MOV (MJPEG) that preserves each frame's original timestamp spacing. The **Export MOV** resolution selector (`Original`, `1920 px`, `1280 px`, `720 px`) can re-encode JPEG frames to fit the chosen longest side (even dimensions, quality 85), while `Original` copies JPEG bytes unchanged. AVI uses a constant average frame rate derived from the recording duration/frame count; both exports write a `.part` file and rename it on success, support cancel and progress/status, keep the original recording, and are video-only (recordings have no audio). Android has its own MP4 export (H.264 with variable/constant timing and resolution options) and Android-host recording in the Android repository, including a Motion JPEG comparison path for `.drishtirec` files.

## Relay server: beginner's step-by-step

The relay server lets another device connect to your 9-digit Device ID from a different network. It is self-hosted — there is no Drishti hosted service. The Windows app runs from `DrishtiRemote-win-x64.zip` without installing .NET, but the **Local relay server** buttons inside the app need the **.NET 11 runtime with ASP.NET Core 11** installed on the host PC.

### Step 1: Check whether the required .NET runtime is installed

On the PC you want to control (the host), open Drishti Remote and go to **Settings → Local relay server**:

| What the card shows | What it means | What to do |
|---|---|---|
| `Runtime ready: .NET 11.x + ASP.NET Core 11.x` and **Start** is available | The required .NET 11 runtime is installed | Use **Option A** below |
| `Runtime missing: install the .NET 11 runtime...` and **Start** is greyed out | .NET is not installed, or only an older version (for example .NET 8, 9, or 10) is installed | Use **Option B** below |
| `The relay server files ... were not found` | The app zip is missing the `relay` folder (for example an older preview zip) | Re-extract the full app zip, or use the standalone relay in **B1**, then click **Refresh** |
| A message about the **Relay URL** | The local relay needs a plain `ws://` URL with no path | Set **Relay URL** to `ws://127.0.0.1:47800` and click **Save settings** |

### Option A — The .NET 11 runtime is installed (use the in-app relay)

1. On the host PC, open **Settings** in Drishti Remote.
2. Confirm **Register on the relay server** is turned on and **Relay URL** is `ws://127.0.0.1:47800`. If you change either value, click **Save settings**.
3. In the **Local relay server** card, confirm it says **Runtime ready**, then click **Start**.
4. Wait for the chip to read **Running** and the text "The local relay is running on port 47800 and accepting connections."
5. If Windows Defender Firewall asks, allow Drishti Remote on **Private networks** so a phone or another PC on your Wi-Fi can reach TCP port `47800`. Allow UDP port `47800` as well (IPv4 and, if you use IPv6, IPv6) if you want direct UDP hole punching (P2P); without UDP the relay still works and P2P falls back automatically.
6. Optional check: open `http://127.0.0.1:47800/healthz` in a browser on the host PC. You should see `"status":"ok"` and `"paused":false`.
7. On **This PC** in Drishti Remote, confirm **Accept connections** is on, and note the 9-digit **Device ID** and the current **Security code**. If the relay was not running when the app started, the Relay status shows an error and the app stops retrying automatically; after starting the relay, click **Check relay** next to the Relay status.
8. On the Android phone (or another controller on the same Wi-Fi):
   - In its relay/server address settings, set the relay URL to `ws://<this-PC-IP>:47800`. Use the host PC's Wi-Fi/LAN IP address shown on **This PC → Your direct addresses** (for example `ws://192.168.1.50:47800`). Do not use `127.0.0.1` on the phone — that points to the phone itself.
   - Enter the host PC's 9-digit Device ID and the one-time Security code, then connect.
9. On the host PC, select **Allow** in the connection request dialog.
10. When you finish, click **Stop** in **Settings → Local relay server**. Closing Drishti Remote also stops the in-app relay.
    - **Pause** stops new devices from connecting while an existing remote session keeps working; click **Resume** to accept new connections again.
    - **Close** force-stops the relay and disconnects active sessions immediately.
    - If you installed the runtime while the app was already open, just click **Refresh** in the Local relay server card.

### Option B — .NET 11 is not installed

The Drishti Remote app still works without .NET because the release app zip is self-contained. Only the in-app **Start** button stays disabled. Pick one of these:

#### B1. Use the standalone relay (simplest; no .NET installation needed)

1. On the [releases page](https://github.com/NaveenKumarYeluri/drishti-remote/releases), download `DrishtiRelay-win-x64.zip` from the same release as the app.
2. Extract it to a folder, for example `C:\DrishtiRelay`.
3. Double-click `DrishtiRemote.Server.exe`. A console window opens; keep it open while you use the relay.
4. If Windows Defender Firewall asks, allow it on **Private networks** (inbound TCP `47800`).
5. Check `http://127.0.0.1:47800/healthz` in a browser on the host PC. `"status":"ok"` means the relay is ready.
6. In Drishti Remote on the host PC, open **Settings** and confirm **Register on the relay server** is on with **Relay URL** set to `ws://127.0.0.1:47800` (click **Save settings** if you changed anything).
7. Continue from **Option A step 7**: keep **Accept connections** on, share the Device ID and Security code, and point the phone or other controller at `ws://<this-PC-IP>:47800`.
8. To stop the relay, close the console window or press `Ctrl+C` there. Active relayed sessions disconnect.

#### B2. Install ASP.NET Core Runtime 11 (x64) to enable the in-app buttons

1. Open the [.NET 11 download page](https://dotnet.microsoft.com/download/dotnet/11.0).
2. Under **ASP.NET Core Runtime 11**, download and run the **Windows x64** installer. You do not need the SDK or any optional Visual Studio components.
3. When the installer finishes, return to Drishti Remote **Settings → Local relay server** and click **Refresh**. The card should change to **Runtime ready** and enable **Start**.
4. Follow **Option A**.
   - Installing the runtime may require administrator permission. If you cannot install software on this PC, use **B1** or **B3** instead.

#### B3. Use Docker (no .NET installation needed; Docker Desktop required)

If Docker Desktop is already installed, open a terminal in the repository folder and run:

```bash
docker compose up -d --build
```

The relay listens on `0.0.0.0:47800` (TCP WebSocket plus dual-stack UDP `47800` for P2P reflection); stop it with `docker compose down`. See [docs/SELF_HOSTING.md](docs/SELF_HOSTING.md) for firewall, TLS, and other deployment details.

### HTTP proxy (optional)

If relay WebSocket traffic must go through an HTTP proxy, set **Settings → Hosting & network → HTTP proxy (optional)** to an `http://` or `https://` proxy URL (for example `http://127.0.0.1:8080`). Both the host relay registration and controller relay connections use it; direct TCP and LAN connections are unaffected. Leave the field blank for a direct connection. Proxy credentials and URL paths are rejected so no proxy password is stored in settings.

### Relay troubleshooting for beginners

| Problem | What to do |
|---|---|
| **Start** is greyed out and the card says the runtime is missing | Install **ASP.NET Core Runtime 11 (x64)** (B2) and click **Refresh**, or use the standalone relay (B1) or Docker (B3). Older .NET versions alone are not enough. |
| The card says the relay server files were not found | Re-extract the complete `DrishtiRemote-win-x64.zip`; keep the `relay` folder with `relay\DrishtiRemote.Server.dll` next to `DrishtiRemote.exe`, then click **Refresh**. If your app zip is an older release, use B1 or the standalone relay. |
| "Port 47800 is already in use" | Another relay is already running (in-app, standalone console, Docker, or `scripts/relay.ps1`). Stop the other one, or change **Relay URL** to another port such as `ws://127.0.0.1:49000` on **all** devices, click **Save settings**, then click **Start**. |
| "The relay server is paused" / `connect_failed: relay_paused` | Click **Resume** in **Settings → Local relay server** (or restart the standalone relay). |
| Relay status says unavailable/error | The app tries the relay once at host start and does not retry in the background. After starting or fixing the relay, click **Check relay** next to the Relay status on **This PC**. |
| Phone cannot connect, but `http://127.0.0.1:47800/healthz` works on the PC | Make sure the phone is on the same Wi-Fi, uses the PC's LAN IP (`ws://<this-PC-IP>:47800`, not `127.0.0.1`), and Windows Firewall allows inbound TCP `47800` on Private networks. Also check the Device ID belongs to the host PC. |
| Connection stops when the PC sleeps | Keep the host PC awake and Drishti Remote (plus the relay) running during the remote session. |

### Other relay options (developers and advanced users)

- **In-app relay details:** Start launches the server on `0.0.0.0` using the port from **Relay URL** with a random per-launch loopback control token; only plain `ws://` root URLs are accepted. For `wss://`/domain access, put a TLS reverse proxy in front of the relay as described in [docs/SELF_HOSTING.md](docs/SELF_HOSTING.md).
- **Script helper (repository checkout + .NET 11 SDK; not for release-zip users):**

  ```powershell
  # Foreground; Ctrl+C stops it. Builds the server first if needed.
  powershell -ExecutionPolicy Bypass -File scripts/relay.ps1

  # Or background mode: start, check, stop
  powershell -ExecutionPolicy Bypass -File scripts/relay.ps1 -Background
  powershell -ExecutionPolicy Bypass -File scripts/relay.ps1 -Status
  powershell -ExecutionPolicy Bypass -File scripts/relay.ps1 -Stop
  ```

  The script listens on `0.0.0.0:47800` and prints the relay URLs. Add `-Build` to force a rebuild, or `-Port 49000` to use another port. Logs go to `%LOCALAPPDATA%\DrishtiRemote\relay.log` / `relay.err.log`.
- **Run directly with the .NET SDK:**

  ```powershell
  & "$env:USERPROFILE\.dotnet\dotnet.exe" run --project src/DrishtiRemote.Server -c Debug --no-build
  ```
- **Endpoints:**
  - `GET /` — landing page (with brand mark)
  - `GET /favicon.svg` — vector brand icon
  - `GET /favicon.ico` — multi-size Windows icon
  - `GET /healthz` — health, paused flag, and online counts
  - `GET /api/info` — server/protocol info
  - `WS /ws/host` — persistent host registration and session frames
  - `WS /ws/control` — controller connect requests and session frames
  - `POST /internal/control` — loopback-only pause/resume/shutdown, mapped only when `DRISHTI_CONTROL_TOKEN` is set by the app-local launcher

## Build from source

Requirements: [.NET 11 SDK](https://dotnet.microsoft.com/download) (the repository pins SDK 11.0.100 with `rollForward: latestFeature`).

```powershell
# Build everything
dotnet build DrishtiRemote.slnx -c Debug

# Run tests
dotnet test tests/DrishtiRemote.Tests -c Debug

# Run the desktop app (Windows)
dotnet run --project src/DrishtiRemote.App -c Debug

# Run the relay server
dotnet run --project src/DrishtiRemote.Server -c Debug
```

On resource-constrained Windows machines, use the capped build helper (max 2 MSBuild workers, no shared compiler servers, telemetry off):

```powershell
powershell -ExecutionPolicy Bypass -File scripts/build.ps1
powershell -ExecutionPolicy Bypass -File scripts/build.ps1 -Target test -Project tests/DrishtiRemote.Tests
powershell -ExecutionPolicy Bypass -File scripts/build.ps1 -Target build -Project src/DrishtiRemote.App
```

GitHub Actions is the authoritative full build. Releases are produced by `.github/workflows/release.yml`: the tag version (for example `v0.2.0` or `v0.2.0-preview.1`) is stamped into the Windows app build, and each release includes `DrishtiRemote-win-x64.zip.sha256` beside the app zip for in-app update verification.

## Where data is stored

- **Windows app settings and history:** `%APPDATA%\DrishtiRemote\settings.json`
  - Includes the 9-digit device ID, display/controller names, relay URL, hosting toggles, direct port, stream defaults, theme, address book (saved devices with custom names, groups, favorites, and optional per-device relay URLs), session history, and the salted SRP verifier for unattended access. Plaintext unattended passwords are never written to disk.
- **Received files:** `%USERPROFILE%\Downloads\DrishtiRemote` by default for both host and controller (sanitized file names, automatic `(1)` suffixes on collisions; clipboard copied-file batches are limited to 8 files, 16 MB each and 32 MB total). Interrupted resumable transfers keep a staged partial in `.drishti-partials` inside that folder and resume when the same file is sent again; staged partials older than 14 days are removed automatically.
- **In-app update staging:** `%LOCALAPPDATA%\DrishtiRemote\updates\<version>\` holds the downloaded zip, verified extracted payload, `apply-update.ps1` helper, and `apply-update.log`; older staged versions are cleaned up on startup.
- **Windows service logs:** `%ProgramData%\DrishtiRemote\logs` for the LocalSystem service supervisor; headless host helpers and the desktop app log under the signed-in user's `%APPDATA%\DrishtiRemote\logs`.
- **Session recordings:** `%USERPROFILE%\Videos\DrishtiRemote\Recordings\session-YYYYMMDD-HHMMSS.drishtirec` (video-only local recordings, unencrypted; written as `.part` until finalized). On Linux the same layout applies under the user's home folder (`~/.config/DrishtiRemote/settings.json`, `~/Downloads/DrishtiRemote`, `~/Videos/DrishtiRemote/Recordings`, `~/.config/DrishtiRemote/logs`).
- **Relay server:** stateless; no database or persistent storage.

## Repository layout

```
src/
  DrishtiRemote.Core/              Shared .NET 11 core: SRP, AES-GCM channel, transports, relay client,
                                   LAN discovery, protocol codecs, handshake, host/controller services, settings
  DrishtiRemote.Platform.Windows/  Win32 screen capture (GDI BitBlt + SkiaSharp JPEG), SendInput injection,
                                   clipboard, Start with Windows, secure-desktop detection, UAC elevation,
                                   Windows service host and interactive-session helper launcher
  DrishtiRemote.Platform.Linux/    Linux X11 capture (Xlib) + XTest input, Wayland grim capture + uinput input,
                                   wl-clipboard/xclip text clipboard, XDG autostart, LSB/evdev key maps
  DrishtiRemote.Server/            ASP.NET Core relay/rendezvous server (WebSockets)
  DrishtiRemote.App/               Avalonia 12 desktop UI (net11.0-windows, AssemblyName DrishtiRemote)
tests/
  DrishtiRemote.Tests/             xUnit v3 tests: crypto, protocol, relay server, host/controller integration, app view models/logs
docs/                              Architecture, protocol, self-hosting, security, roadmap, contributing
assets/branding/                   Canonical app/relay icon (SVG, multi-size ICO, 256px PNG)
scripts/build.ps1                  Resource-capped local build helper
scripts/relay.ps1                  One-command local relay server (foreground/background/status/stop)
scripts/service.ps1                Windows service install/uninstall/start/stop/status helper
packaging/linux/                   udev rule for /dev/uinput and a sample user systemd unit for --host
Dockerfile, docker-compose.yml     Relay server container build
deploy/Caddyfile.example           Reverse-proxy TLS example
```

## Documentation

- [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) — components, threading, session flow
- [docs/PROTOCOL.md](docs/PROTOCOL.md) — handshake, frames, control messages, relay signaling
- [docs/SELF_HOSTING.md](docs/SELF_HOSTING.md) — deploying the relay server with Docker, binaries, TLS
- [docs/SECURITY.md](docs/SECURITY.md) — threat model, cryptography, reporting vulnerabilities
- [docs/ROADMAP.md](docs/ROADMAP.md) — what is done and what comes next
- [docs/CONTRIBUTING.md](docs/CONTRIBUTING.md) — build rules, coding style, commit conventions
- [AGENTS.md](AGENTS.md) — project state and handoff notes

Docker files: `Dockerfile`, `docker-compose.yml`, and `deploy/Caddyfile.example`.

## Roadmap highlights

Implemented: SRP-6a + AES-256-GCM end-to-end sessions, rotating OTP with host approval, unattended verifier, direct TCP with happy-eyeballs IPv6/IPv4 fallback, LAN discovery, self-hosted relay with optional UDP hole punching, direct P2P upgrade and mid-session relay failover, optional HTTP proxy for relay WebSockets, multi-monitor, adaptive JPEG streaming, clipboard sync (text, images, copied files), resumable file transfer in both directions, encrypted in-session chat, opt-in host system-audio forwarding with viewer mute, fullscreen, history, settings, theme, Windows capture/input, Windows service/headless unattended host, UAC elevation restart and secure-desktop pause/notice, initial Linux host/controller build, opt-in in-app updates with verified downloads, local session recording with in-app playback and Motion JPEG AVI export.

Planned: Android host, Linux xdg-desktop-portal/PipeWire Wayland capture, Linux audio and clipboard images/files, hardware video encoding, audio compression/bidirectional audio, code signing, SPAKE2/Noise and an external security audit. See [docs/ROADMAP.md](docs/ROADMAP.md).

## Future transport direction (libp2p)

Drishti Remote does **not** currently use libp2p. The existing transport stack (direct TCP, self-hosted relay with WebSocket forwarding, optional UDP hole punching, and mid-session P2P to relay failover) is self-contained, has no mandatory third-party account or mesh-VPN dependency, and is validated across Windows and Android. NetBird is only an optional overlay documented above for users who prefer a WireGuard mesh.

[libp2p](https://libp2p.io) is recorded as a later-stage architectural option, not part of the current roadmap milestone. A future R&D milestone could evaluate libp2p transports (QUIC/TCP/WebTransport), circuit relay, and DCUtR hole punching to replace or complement the custom P2P/relay layer, and to make a future browser controller easier. It is deferred because:

- libp2p still needs at least one reachable relay/bootstrap node; a self-hosted relay remains an operational requirement, and Drishti would still need its own app-level authentication (one-time code, host approval, unattended SRP verifier) because libp2p peer identities or Noise encryption do not replace those controls.
- The .NET libp2p ecosystem is less mature than the Android/Kotlin options, while the shared core is C#/.NET. Adopting it would be a large transport rewrite across Windows, Android, and a future Linux host.
- The current stack already supports self-hosted relay and direct P2P without NetBird or any hosted third-party service.

See [docs/ROADMAP.md](docs/ROADMAP.md) for the deferred-option notes. Any future libp2p work should keep the existing wire protocol and SRP/AES-GCM session security intact, or introduce it behind a new protocol version with explicit compatibility and security review.

## License

Drishti Remote is free software licensed under the **GNU Affero General Public License v3.0 or later (AGPL-3.0-or-later)**. See [LICENSE](LICENSE).

This program is distributed in the hope that it will be useful, but **WITHOUT ANY WARRANTY**; without even the implied warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.
