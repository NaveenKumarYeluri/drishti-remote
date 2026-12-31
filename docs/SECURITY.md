# Security

Drishti Remote is an early-preview remote-access tool. The design uses modern, standard cryptography and keeps the relay outside the trust boundary for session content, but **the code has not had an independent security audit**. Do not rely on it as the only control protecting highly sensitive systems.

## Reporting a vulnerability

Please use **GitHub private security advisories** on `https://github.com/NaveenKumarYeluri/drishti-remote` ("Security" → "Report a vulnerability"). Do not open a public issue for an unpatched vulnerability.

Include:

- affected version/commit,
- steps to reproduce or a proof of concept,
- impact and any suggested fix.

You will get an acknowledgement as soon as possible. Please allow time for a fix and coordinated disclosure before publishing details.

## Supported versions

Only the latest release and `main` are supported with security fixes during the preview period.

## Threat model

### Protected against

- **Passive or active relay operators** trying to read or modify session traffic. The relay sees only SRP public values, a controller display name, session IDs, and opaque AES-GCM ciphertext.
- **Offline password guessing from disk** for unattended access. Only a random salt and SRP verifier are stored; the password is never persisted.
- **Replay, reordering, truncation, and tampering** of session packets. AES-256-GCM uses per-direction counters and implicit nonces; a mismatch closes the session.
- **Unauthorized attended sessions.** A controller must know the current 8-character one-time code and the host user must explicitly approve the request.
- **Code reuse after a session.** The one-time code rotates every 5 minutes and after each successful attended session.
- **File transfer path traversal or overwrite (both directions).** Received names are reduced to a sanitized base file name, saved only inside the receiver's folder, and never overwrite existing files (unique suffixes are appended). Size is capped at 2 GiB (clipboard copied-file batches are stricter: ≤ 8 files, ≤ 16 MiB each, ≤ 32 MiB total), offsets are strictly sequential, and `resumeKey` is validated as exactly 64 hex characters before it is used as a staged-partial filename under the hidden `.drishti-partials` folder (the content hash prevents splicing a different file into an existing partial). Staged partials only become visible final files after the full byte count is verified; protocol/write errors delete the staged partial, abandoned staged partials are pruned after 14 days, and legacy non-resumable partials are deleted on failure. Regular host→controller transfers require an explicit Receive decision in the viewer (auto-declined after 60 seconds); clipboard copied-file batches are auto-accepted within the stricter clipboard limits, described below.
- **Malformed or unbounded clipboard payloads.** Clipboard images must carry the 8-byte PNG signature and be ≤ 12 MiB (`ClipboardRules.MaxImageBytes`); invalid or oversized packets are dropped by the packet decoder and receivers independently reject invalid images. Copied-file clipboard batches validate a GUID group, existing regular files, at most 8 files, ≤ 16 MiB per file, and ≤ 32 MiB accumulated per group on both sender and receiver; files flow through the ordinary resumable filename-sanitizing receive path, and the remote clipboard is updated only after the final file of the batch completes. View-only sessions ignore all clipboard image/file packets and batches. Older peers ignore the unknown image packet kind and optional group fields, retaining plain-text compatibility.
- **Malformed in-session chat messages.** Chat text is normalized and capped at 2000 characters on both sender and receiver (`ChatRules`: CRLF/CR converted to LF, control characters other than tab/newline removed, blank messages rejected, oversized messages refused/ignored). Chat travels only inside encrypted control packets; host transcripts (max 200 lines) and unread counts are in-memory for the lifetime of the session, cleared on disconnect, never written to settings or logs. Chat remains available in view-only sessions because it cannot control the host.
- **Malformed or unexpected audio packets.** System audio sharing is opt-in on the host and off by default (`AppSettings.ShareAudio`); the host captures only when enabled and reports `supportsAudio` in `session_info`. Audio payloads must be a non-empty multiple of 4 bytes (16-bit stereo frames) and ≤ 16 KiB (`AudioRules`); empty, misaligned, oversized, or unknown packets are dropped by the decoder. Controllers raise `AudioReceived` only for hosts that advertised audio, so a legacy or misbehaving host cannot push audio into an unadvertised session. Audio travels only inside the end-to-end encrypted session, is never written to disk or session recordings, and remains available in view-only sessions because it is output from the host only.
- **Malicious or spoofed P2P/UDP traffic.** The direct P2P upgrade is attempted only when the relay (which itself is untrusted for content) signals that both peers and the reflector support it; the SRP-6a mutual authentication, host approval, and AES-256-GCM session then run unchanged over the UDP transport, so a server or network attacker cannot read or impersonate the session by influencing hole punching. UDP datagrams are accepted only from the negotiated peer endpoint with the exact `DRU1` magic and derived 64-bit token; malformed or misaligned fragments are dropped, reassembly is bounded (128-fragment sender window, 64-message reorder window, 16 MiB frame cap, 32 MiB buffered cap), ACKs are bounded, and idle peers time out after 30 s. P2P negotiation abort/fallback consumes P2P messages cleanly and replays any handshake frame read early. The server's UDP reflection endpoint is stateless and unauthenticated: it echoes a 16-byte nonce with the requester's observed IPv4 (`DRA1`, 26-byte response) or IPv6 (`DRA6`, 38-byte response) endpoint, stores nothing, and exposes no host/session data; if UDP is unreachable or hole punching fails, both sides fall back to the relay before the handshake starts. Each peer binds at most two UDP sockets per address family while negotiating and validates all IPv4/IPv6 candidates/probe socket ids, then keeps only the selected socket. Hosts can disable P2P with `EnableP2P` (default true).
- **Casual screen capture of an active viewer by another local process.** The viewer window requests Windows display-affinity `WDA_EXCLUDEFROMCAPTURE`, so supported screen-capture tools (including a Drishti host on the same PC) omit it. This is best-effort and not a defense against a compromised endpoint or kernel-level capture.
- **Accidental or unwanted control in a view-only session.** When the controller requests `viewOnly`, the host carries the flag through the SRP handshake and `accepted`/`session_info` messages, and the host session ignores mouse/keyboard/text controls, clipboard controls and text/image/copied-file packets, and file-transfer requests even if a modified controller sends them. The controller independently disables input, clipboard sync (including images and copied files), incoming host-file offers/batches, and file sending locally, so an older host that ignores the request still cannot receive input from the viewer. The consent dialog marks view-only requests and the viewer shows a `VIEW ONLY` badge. Chat and host-to-controller audio remain available in view-only sessions because they do not control the host.
- **Wrong-host / man-in-the-middle during the handshake.** SRP mutual proofs (M1/M2) authenticate both sides; the controller verifies the host's M2 before trusting the session.
- **Tampered or truncated in-app update downloads.** The updater only talks HTTPS to `api.github.com`/`github.com`/GitHub content hosts, requires the release to include `DrishtiRemote-win-x64.zip` and `DrishtiRemote-win-x64.zip.sha256`, verifies the downloaded zip against that SHA-256 before extracting, rejects path traversal/oversized zip entries and payloads without `DrishtiRemote.exe`, and installs only after the user chooses **Restart and install**. Automatic checks are opt-in and send no credentials or device identifiers (the GitHub API rate limit applies per IP). The checksum sidecar and binaries are not yet code-signed, so trust in the release still rests on HTTPS and the GitHub repository account; code signing is on the roadmap.

### Not protected against

- **A compromised host or controller endpoint.** Malware, keyloggers, screen capture by other software, or an attacker with the user's OS session can observe or control everything.
- **A malicious host user** who approves a connection and then misuses it. Remote access is inherently consensual control.
- **Denial of service.** The relay has basic rate limits and size caps, but is not hardened against volumetric attacks. Put it behind a provider with DDoS protection if exposed publicly.
- **Traffic analysis.** The relay and network observers can see connection metadata (device IDs, timing, sizes), even though content is encrypted. Use `wss://` to protect metadata in transit.
- **Weak unattended passwords.** SRP slows online guessing but a weak password can still be brute-forced. Use a long, unique password and enable unattended access only when necessary.
- **View-only mode as a security boundary against the host.** View-only restricts what the controller can do to the host; it does not hide the host's screen from the viewer or prevent the host user from granting a full-control session to someone else. Hosts older than the view-only feature ignore the flag, which is why the controller also enforces view-only locally.
- **UAC / secure desktop interaction.** Windows blocks input injection into UAC prompts and some secure desktops; elevation flows are not supported yet.
- **Compromised dependencies or build pipeline.** The project builds from public sources in GitHub Actions, but supply-chain hardening (pinned actions by SHA, reproducible builds, code signing) is not complete.

## Cryptographic design

| Purpose | Primitive |
|---|---|
| Password-authenticated key exchange | SRP-6a, RFC 3526 2048-bit MODP group 14, SHA-256, identity `"drishti"` |
| Session key derivation | HKDF-SHA256 with distinct `drishti/c2h/v1` and `drishti/h2c/v1` info strings |
| Record encryption | AES-256-GCM, 16-byte tag, implicit nonce `00000000 || counter64_be`, separate keys/counters per direction |
| One-time codes | 8 chars from a 32-char unambiguous alphabet (40 bits), 5-minute rotation |
| Unattended verifier | SRP verifier `v = g^x mod N` with random 16-byte salt, stored in `settings.json` |
| Randomness | `System.Security.Cryptography.RandomNumberGenerator` |

The handshake is identical for direct and relayed sessions. Pre-handshake text frames are plaintext but contain no secret material; everything after `ok` is sealed.

## Operational recommendations

- Keep Windows and Drishti Remote updated. Automatic update checks are off by default; enable **Settings → Updates → Check for updates automatically** or use **Check now** when you want to check. Updates are verified against the release SHA-256 before installation, but the app and checksums are not code-signed yet.
- Use the relay only over `wss://` outside your LAN.
- Require approval for attended sessions and review the controller name, route, and view-only label before allowing.
- Clipboard sync transfers plain text, PNG images (≤ 12 MiB), and copied file lists (≤ 8 files, 16 MiB each, 32 MiB total) in both directions when not view-only. Avoid copying sensitive clipboard content while a session is active if you do not want it shared; use view-only when you do not want any clipboard sync.
- In-session chat messages are encrypted in transit and never written to disk or the app log, but the other participant can of course read them and copy them elsewhere. Do not send secrets you would not want the remote user to keep.
- **Share system audio** is off by default. Enable it only when you want connected controllers to hear this PC's playback output; the audio is captured from the Windows default playback device (WASAPI loopback) and sent encrypted inside the session for the controller to play. Remote audio is decrypted and played on the controller PC and is never written to disk or session recordings; it stays available in view-only sessions, so mute or disable audio if you do not want listeners.
- **Direct peer-to-peer (UDP hole punching)** is enabled by default on hosts. When both peers and the relay server support it, the peers learn each other's public/local IPv4 and IPv6 UDP endpoints via the relay's UDP reflection port (multiple candidate ports per address family) and attempt a direct encrypted UDP path; the session falls back to the relay if that fails, and for failover-capable peers the relay session stays on standby so a later UDP path failure continues over the relay. Disable the **Settings → Hosting & network → Direct peer-to-peer (UDP hole punching)** toggle if you do not want direct peer traffic, and expose the relay's UDP port only if you want P2P across the internet.
- **HTTP proxy settings** are stored locally in `settings.json` as a plain URL (`AppSettings.ProxyUrl`); credentials, paths, queries, and fragments are rejected, so no proxy password is stored. The proxy sees relay WebSocket host/port metadata and forwarding traffic (end-to-end session encryption still protects content). Leave the proxy field blank to connect directly.
- Use **View only** on the Connect page when you only need to look at a remote screen; check that the host's consent dialog says view only before approving.
- Enable unattended access only on machines you physically control, with a long unique password, disk encryption, and automatic lock.
- Restrict who can reach the relay port (firewall, VPN, or TLS reverse proxy).
- Review **Sessions** history for unexpected incoming connections.
- The address book is local-only data in `%APPDATA%\DrishtiRemote\settings.json`: saved device names, groups, favorites, targets, and optional per-device relay URLs are stored in plaintext (no codes or passwords are saved). They reveal which computers you connect to, so protect your Windows account and disk; a per-device relay URL only changes where the controller connects and is validated as a `ws://`/`wss://` (or `http://`/`https://`, normalized) URL.
- Rotate the device ID (Settings → Generate new ID) if it has been shared too widely.
- Session recordings are local, video-only `.drishtirec` files written to `%USERPROFILE%\Videos\DrishtiRemote\Recordings` when the viewer user chooses **Record**. Recording is not announced to the host and is not blocked in view-only sessions, so make sure you have consent to record; files are unencrypted and contain the remote screen, so protect them (and your Windows account/disk) and delete recordings you no longer need. Recording constants never log frame contents, and the recorder never includes chat, clipboard, or file-transfer data.
- Do not run the app as administrator unless required; input injection runs at the integrity level of the process, so elevated apps may ignore remote input.

## Known limitations

- No independent audit or formal verification.
- No perfect forward secrecy for stored unattended verifiers beyond the per-session ephemeral SRP exchange; compromise of the verifier plus an active session could enable offline guessing.
- Direct UDP hole punching supports IPv4 and IPv6 (dual-stack relay reflection, multiple candidate ports per address family, legacy version 1 interop), but still uses the relay for rendezvous/signaling/reflection, may fail behind symmetric NAT, carrier-grade NAT, or firewalls that block UDP (it then falls back to the relay before the handshake), and if the UDP path later drops mid-session it falls back to the retained relay when both peers support the failover wrapper (otherwise the session ends and must be reconnected). Failover requires the relay WebSocket session to stay reachable; if both UDP and relay are lost together the session ends. IPv6 P2P requires the relay host and both peers to have IPv6 connectivity. No WebRTC transport. HTTP proxy support applies only to relay WebSockets (HTTP/HTTPS CONNECT, no credentials or SOCKS), not to direct TCP or P2P UDP.
- The relay has no account system or per-user authorization; access control is the device ID + SRP + host approval model.
- Audio forwarding is host-to-controller only, Windows-only, and limited to the default playback device (WASAPI loopback); microphone capture, controller-to-host audio, compressed audio codecs, and device selection are not implemented. Session recording captures only the received remote video frames into an unencrypted local `.drishtirec` file (no audio, chat, clipboard, or file-transfer data) and plays back only in the built-in Recording window; it is not an MP4/AVI export. In-session chat has no offline history, attachments, or group chat: transcripts are in memory only and disappear when the session ends. Controller → host file transfer (including clipboard copied-file batches) writes files into the host's receive folder without a separate per-file prompt (covered by the session approval); regular host → controller transfers require an explicit Receive/Decline prompt in the viewer, while host → controller clipboard copied-file batches are auto-accepted without a prompt (within the 8-file/16 MiB/32 MiB limits) and saved in the receive folder as part of automatic clipboard sync, then applied to the local clipboard only after the whole batch completes.

## Dependency and disclosure policy

- Dependencies are pinned in project files and restored from NuGet during CI. Windows system-audio capture and playback use NAudio 2.2.1 (`NAudio.Core`, `NAudio.Wasapi`, `NAudio.WinMM`; MIT).
- Security fixes are released as patch versions with notes in the GitHub release.
- The project aims to follow coordinated disclosure and will credit reporters unless they prefer to remain anonymous.
