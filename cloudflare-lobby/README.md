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

Set the two TURN values as Wrangler secrets after creating the Cloudflare
Realtime TURN key. Never put either value in `wrangler.jsonc`, `.dev.vars`,
the game DLL, telemetry, or logs.

```powershell
npx wrangler secret put TURN_KEY_ID
npx wrangler secret put TURN_KEY_API_TOKEN
npx wrangler deploy
```

The deployed HTTPS origin is the lobby URL consumed by the mod. The client
adds `/v1` for the versioned API when the configured URL is an HTTPS origin.
Use a custom domain and a separate `workers.dev` fallback in the release
configuration; this repository intentionally does not invent either hostname.

The game transport is still selected by the existing `INetLink` boundary.
A deployed lobby alone does not claim that Unity Mono can create a native
WebRTC peer connection; that requires the separately validated Unity-native
WebRTC implementation and its platform binaries.
