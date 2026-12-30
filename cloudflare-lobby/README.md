# IFZ Cloudflare Lobby

This Worker is the control plane described in `docs/CLOUDFLARE-WEBRTC.md`.
It does not proxy game frames. Durable Objects only store room leases, reserve
guest seats, authenticate signaling sockets, forward the allowlisted SDP/ICE
messages, and issue short-lived TURN ICE credentials.

## Local checks

```powershell
npm install
npm test
npx wrangler dev
```

The tests run against the local Workers runtime and SQLite-backed Durable
Objects. They do not contact a deployed Cloudflare account.

## Deployment

`TURN_KEY_ID` and `TURN_KEY_API_TOKEN` are Wrangler secrets. Create a Cloudflare
Realtime TURN key and set both values with `wrangler secret put`; never put
either value in `wrangler.jsonc`, `.dev.vars`, the game DLL, telemetry, or logs.
If either secret is absent, the Worker rejects new WebRTC rooms with
`turn_unavailable` and hides existing WebRTC listings from directory searches.
The game then stays on its self-hosted lobby/relay registrations, so a missing
TURN subscription cannot leave players discovering a room that cannot traverse
symmetric NAT or strict UDP firewalls.

```powershell
npx wrangler secret put TURN_KEY_ID
npx wrangler secret put TURN_KEY_API_TOKEN
npx wrangler deploy
```

The deployed HTTPS origin is the lobby URL consumed by the mod. The client
adds `/v1` for the versioned API when the configured URL is an HTTPS origin.
Use a custom domain and a separate `workers.dev` fallback in the release
configuration; this repository intentionally does not invent either hostname.

The protocol-9 client uses `CloudflareSignalingClient` for authenticated WSS
signaling and the pinned libdatachannel 0.25.0 Windows x64 runtime for native
DataChannels. TURN credentials are issued only when both secrets are present.
The release packager refuses to build until
`NetLobby.CloudflareDefaultUrl` contains both the formal custom origin and its
`workers.dev` fallback. It also refuses a lobby-only package without the
WebRTC runtime and its app-local VC++ libraries.

Run the client-facing checks with:

```powershell
python modpack/tests/run_regression.py
python modpack/install/selftest.py
python modpack/install/selftest_release.py
```

The native loopback regression exchanges SDP and ICE locally, opens a reliable
DataChannel, and carries a fragmented game snapshot end to end. Production
deployment still requires a real Cloudflare account and the two TURN secrets;
those external acceptance steps are not replaced by local tests.
