import { env, exports } from "cloudflare:workers";
import { afterEach, describe, expect, it, vi } from "vitest";

const entry = exports.default as ExportedHandler;
const currentGameBuild = "0.26.12.15 3 BETA";
const legacyGameBuild = "0.26.12.2 14 BETA";
const unsupportedGameBuild = "0.26.12.20 1 BETA";
const gameBuild = currentGameBuild;
const modVersion = "1.4.2";
const protocol = "9";
const worldId = "world-audit";
const roomId = "room-audit";
const openSockets: WebSocket[] = [];
let clientSuffix = 1;

afterEach(() => {
  for (const socket of openSockets.splice(0)) {
    try { socket.close(1000, "test complete"); } catch { /* already closed */ }
  }
  clientSuffix++;
});

function request(path: string, init: RequestInit = {}): Request {
  return new Request(`https://lobby.test${path}`, {
    ...init,
    headers: {
      "content-type": "application/json",
      "cf-connecting-ip": `198.51.100.${clientSuffix}`,
      ...init.headers,
    },
  });
}

async function callWithTurn(path: string, init: RequestInit, enabled: boolean): Promise<Response> {
  const mutable = env as unknown as Record<string, unknown>;
  const oldKey = mutable.TURN_KEY_ID;
  const oldSecret = mutable.TURN_KEY_API_TOKEN;
  mutable.TURN_KEY_ID = enabled ? "test-turn-key" : undefined;
  mutable.TURN_KEY_API_TOKEN = enabled ? "test-turn-secret" : undefined;
  try {
    return await entry.fetch(request(path, init), env as never, {} as never);
  } finally {
    mutable.TURN_KEY_ID = oldKey;
    mutable.TURN_KEY_API_TOKEN = oldSecret;
  }
}

async function call(path: string, init: RequestInit = {}): Promise<Response> {
  return callWithTurn(path, init, true);
}

async function createRoom(name: string, build = gameBuild): Promise<{
  code: string;
  hostToken: string;
}> {
  const response = await call("/v1/rooms", {
    method: "POST",
    body: JSON.stringify({
      name,
      modVersion,
      protocol,
      gameBuild: build,
      worldId,
      roomId,
    }),
  });
  const result = await response.json() as { code: string; hostToken: string };
  expect(response.status, JSON.stringify(result)).toBe(201);
  const hostSocket = await call(`/v1/rooms/${result.code}/signal`, {
    headers: {
      authorization: `Bearer ${result.hostToken}`,
      upgrade: "websocket",
    },
  });
  expect(hostSocket.status).toBe(101);
  const socket = (hostSocket as Response & { webSocket?: WebSocket }).webSocket;
  if (socket) {
    socket.accept();
    openSockets.push(socket);
  }
  return result;
}

describe("Cloudflare room directory and room leases", () => {
  it("does not create a WebRTC room when TURN credentials are unavailable", async () => {
    const response = await callWithTurn("/v1/rooms", {
      method: "POST",
      body: JSON.stringify({
        name: "No TURN",
        modVersion,
        protocol,
        gameBuild,
        worldId,
        roomId,
      }),
    }, false);
    expect(response.status).toBe(503);
    expect(await response.json()).toMatchObject({ ok: false, error: "turn_unavailable" });
  });

  it("hides existing room listings when TURN credentials are unavailable", async () => {
    await createRoom("Existing TURN Room");
    const response = await callWithTurn(
      `/v1/rooms?q=Existing&version=${modVersion}&protocol=${protocol}&game=${encodeURIComponent(gameBuild)}`,
      {},
      false,
    );
    expect(response.status).toBe(200);
    expect(await response.json()).toMatchObject({
      ok: true,
      turnAvailable: false,
      rooms: [],
    });
  });

  it("rejects an incompatible client before allocating a room", async () => {
    const response = await call("/v1/rooms", {
      method: "POST",
      body: JSON.stringify({
        name: "Wrong Build",
        modVersion: "1.4",
        protocol,
        gameBuild,
        worldId,
        roomId,
      }),
    });
    expect(response.status).toBe(409);
    expect(await response.json()).toMatchObject({
      ok: false,
      error: "client_incompatible",
    });
  });

  it("search hides full rooms and rooms with a different mod version", async () => {
    const compatible = await createRoom("North Harbor");
    const heartbeat = await call(`/v1/rooms/${compatible.code}/heartbeat`, {
      method: "POST",
      headers: { authorization: `Bearer ${compatible.hostToken}` },
      body: JSON.stringify({ players: 8 }),
    });
    expect(heartbeat.status).toBe(200);
    expect(await heartbeat.clone().json()).toMatchObject({
      ok: true,
      code: compatible.code,
    });

    const response = await call(
      `/v1/rooms?q=harbor&version=${modVersion}&protocol=${protocol}&game=${encodeURIComponent(gameBuild)}`,
    );

    expect(response.status).toBe(200);
    expect(await response.json()).toMatchObject({ ok: true, rooms: [] });
  });

  it("search returns the exact public WSS signal route for each compatible room", async () => {
    const room = await createRoom("Signal Route");
    const response = await call(
      `/v1/rooms?q=Signal&version=${modVersion}&protocol=${protocol}&game=${encodeURIComponent(gameBuild)}`,
    );

    expect(response.status).toBe(200);
    expect(await response.json()).toMatchObject({
      ok: true,
      rooms: [{
        code: room.code,
        transport: "webrtc",
        signalUrl: `wss://lobby.test/v1/rooms/${room.code}/signal`,
        worldId,
        roomId,
        players: 1,
        maxPlayers: 8,
      }],
    });
  });

  it("heartbeat renews connected guest signalling leases with the room lease", async () => {
    const base = Date.now();
    const clock = vi.spyOn(Date, "now").mockReturnValue(base);
    try {
      const room = await createRoom("Long Lease");
      const joined = await call(`/v1/rooms/${room.code}/join`, {
        method: "POST",
        body: JSON.stringify({ modVersion, protocol, gameBuild }),
      });
      expect(joined.status).toBe(201);
      const joinedCopy = joined.clone();
      const { joinToken } = await joined.json();
      expect(await joinedCopy.json()).toMatchObject({ worldId, roomId });
      const guestSignal = await call(`/v1/rooms/${room.code}/signal`, {
        headers: {
          authorization: `Bearer ${joinToken}`,
          upgrade: "websocket",
        },
      });
      expect(guestSignal.status).toBe(101);
      const guestSocket = (guestSignal as Response & { webSocket?: WebSocket }).webSocket;
      expect(guestSocket).toBeDefined();
      if (guestSocket) {
        guestSocket.accept();
        openSockets.push(guestSocket);
      }
      expect(guestSocket?.readyState).toBe(WebSocket.OPEN);

      const initialRenew = await call(`/v1/rooms/${room.code}/heartbeat`, {
        method: "POST",
        headers: { authorization: `Bearer ${room.hostToken}` },
        body: JSON.stringify({ players: 1 }),
      });
      expect(initialRenew.status).toBe(200);
      expect(guestSocket?.readyState).toBe(WebSocket.OPEN);
      expect(await initialRenew.clone().json()).toMatchObject({ ok: true, players: 2 });
      const initialSearch = await call(
        `/v1/rooms?q=${room.code}&version=${modVersion}&protocol=${protocol}&game=${encodeURIComponent(gameBuild)}`,
      );
      expect(await initialSearch.json()).toMatchObject({
        ok: true,
        rooms: [{ code: room.code, players: 2 }],
      });

      clock.mockReturnValue(base + 80_000);
      const renewed = await call(`/v1/rooms/${room.code}/heartbeat`, {
        method: "POST",
        headers: { authorization: `Bearer ${room.hostToken}` },
        body: JSON.stringify({ players: 2 }),
      });
      expect(renewed.status).toBe(200);

      clock.mockReturnValue(base + 100_000);
      const renewedAgain = await call(`/v1/rooms/${room.code}/heartbeat`, {
        method: "POST",
        headers: { authorization: `Bearer ${room.hostToken}` },
        body: JSON.stringify({ players: 1 }),
      });
      expect(renewedAgain.status).toBe(200);
      const searched = await call(
        `/v1/rooms?q=${room.code}&version=${modVersion}&protocol=${protocol}&game=${encodeURIComponent(gameBuild)}`,
      );
      expect(searched.status).toBe(200);
      expect(await searched.json()).toMatchObject({
        ok: true,
        rooms: [{ code: room.code, players: 2 }],
      });
    } finally {
      clock.mockRestore();
    }
  });

  it("requires the room owner's bearer token to renew a lease", async () => {
    const room = await createRoom("Owner Gate");
    const denied = await call(`/v1/rooms/${room.code}/heartbeat`, {
      method: "POST",
      headers: { authorization: "Bearer forged-token" },
      body: JSON.stringify({ players: 2 }),
    });
    expect(denied.status).toBe(401);

    const accepted = await call(`/v1/rooms/${room.code}/heartbeat`, {
      method: "POST",
      headers: { authorization: `Bearer ${room.hostToken}` },
      body: JSON.stringify({ players: 2 }),
    });
    expect(accepted.status).toBe(200);
  });

  it("reserves at most seven guest seats in an eight-player room", async () => {
    const room = await createRoom("Seat Limit");
    const joins = await Promise.all(
      Array.from({ length: 8 }, () =>
        call(`/v1/rooms/${room.code}/join`, {
          method: "POST",
          body: JSON.stringify({ modVersion, protocol, gameBuild }),
        }),
      ),
    );

    expect(
      joins.slice(0, 7).map((response) => response.status),
      (await Promise.all(joins.map((response) => response.clone().text()))).join("\n"),
    ).toEqual(Array(7).fill(201));
    expect(joins[7].status).toBe(409);
  });

  it("releases a reserved seat by its unguessable reservation token", async () => {
    const room = await createRoom("Release Seat");
    const reservation = "r".repeat(43);
    const joined = await call(`/v1/rooms/${room.code}/join`, {
      method: "POST",
      body: JSON.stringify({ modVersion, protocol, gameBuild, reservation }),
    });
    expect(joined.status).toBe(201);
    expect(await joined.clone().json()).toMatchObject({
      signalUrl: `wss://lobby.test/v1/rooms/${room.code}/signal`,
      transport: "webrtc",
    });

    const invalid = await call(`/v1/rooms/${room.code}/release`, {
      method: "POST",
      body: JSON.stringify({ reservation: "short" }),
    });
    expect(invalid.status).toBe(400);

    const released = await call(`/v1/rooms/${room.code}/release`, {
      method: "POST",
      body: JSON.stringify({ reservation }),
    });
    expect(released.status).toBe(204);

    const lateReplay = await call(`/v1/rooms/${room.code}/join`, {
      method: "POST",
      body: JSON.stringify({ modVersion, protocol, gameBuild, reservation }),
    });
    expect(lateReplay.status).toBe(409);
    expect(await lateReplay.json()).toMatchObject({ error: "join_cancelled" });

    const joins = await Promise.all(
      Array.from({ length: 8 }, () =>
        call(`/v1/rooms/${room.code}/join`, {
          method: "POST",
          body: JSON.stringify({ modVersion, protocol, gameBuild }),
        }),
      ),
    );
    expect(joins.map((response) => response.status)).toEqual([
      ...Array(7).fill(201),
      409,
    ]);
  });

  it("keeps a connected ticket when its reservation token is replayed", async () => {
    const room = await createRoom("Connected Release");
    const reservation = "c".repeat(43);
    const joined = await call(`/v1/rooms/${room.code}/join`, {
      method: "POST",
      body: JSON.stringify({ modVersion, protocol, gameBuild, reservation }),
    });
    const { joinToken } = await joined.json() as { joinToken: string };
    const guestSignal = await call(`/v1/rooms/${room.code}/signal`, {
      headers: { authorization: `Bearer ${joinToken}`, upgrade: "websocket" },
    });
    const guestSocket = (guestSignal as Response & { webSocket?: WebSocket }).webSocket;
    expect(guestSocket).toBeDefined();
    if (guestSocket) {
      guestSocket.accept();
      openSockets.push(guestSocket);
    }

    const released = await call(`/v1/rooms/${room.code}/release`, {
      method: "POST",
      body: JSON.stringify({ reservation }),
    });
    expect(released.status).toBe(204);
    const heartbeat = await call(`/v1/rooms/${room.code}/heartbeat`, {
      method: "POST",
      headers: { authorization: `Bearer ${room.hostToken}` },
      body: JSON.stringify({ players: 1 }),
    });
    expect(await heartbeat.json()).toMatchObject({ ok: true, players: 2 });
  });

  it("manual deletion removes the directory row and rejects the old host signal", async () => {
    const room = await createRoom("Manual Close");
    const removed = await call(`/v1/rooms/${room.code}`, {
      method: "DELETE",
      headers: { authorization: `Bearer ${room.hostToken}` },
    });
    expect(removed.status).toBe(204);

    const search = await call(
      `/v1/rooms?q=${room.code}&version=${modVersion}&protocol=${protocol}&game=${encodeURIComponent(gameBuild)}`,
    );
    expect(await search.json()).toMatchObject({ ok: true, rooms: [] });

    const staleSignal = await call(`/v1/rooms/${room.code}/signal`, {
      headers: { authorization: `Bearer ${room.hostToken}`, upgrade: "websocket" },
    });
    expect(staleSignal.status).toBe(404);
  });

  it("does not let a signal ticket cross rooms or be consumed twice", async () => {
    const first = await createRoom("Signal A");
    const second = await createRoom("Signal B");
    const joined = await call(`/v1/rooms/${first.code}/join`, {
      method: "POST",
      body: JSON.stringify({ modVersion, protocol, gameBuild }),
    });
    expect(joined.status).toBe(201);
    const { joinToken } = await joined.json();

    const crossRoom = await call(`/v1/rooms/${second.code}/signal`, {
      headers: {
        authorization: `Bearer ${joinToken}`,
        upgrade: "websocket",
      },
    });
    expect(crossRoom.status).toBe(401);

    const connected = await call(`/v1/rooms/${first.code}/signal`, {
      headers: {
        authorization: `Bearer ${joinToken}`,
        upgrade: "websocket",
      },
    });
    if (connected.status !== 101) expect.fail(await connected.text());

    const replay = await call(`/v1/rooms/${first.code}/signal`, {
      headers: {
        authorization: `Bearer ${joinToken}`,
        upgrade: "websocket",
      },
    });
    expect(replay.status).toBe(401);
  });

  it("requires a websocket upgrade before exposing a signaling session", async () => {
    const room = await createRoom("Upgrade Gate");
    const joined = await call(`/v1/rooms/${room.code}/join`, {
      method: "POST",
      body: JSON.stringify({ modVersion, protocol, gameBuild }),
    });
    expect(joined.status).toBe(201);
    const { joinToken } = await joined.json();
    const response = await call(`/v1/rooms/${room.code}/signal`, {
      headers: { authorization: `Bearer ${joinToken}` },
    });
    expect(response.status).toBe(426);
  });
});

describe("multi-build compatibility", () => {
  const search = (build: string) => call(
    `/v1/rooms?q=Branch&version=${modVersion}&protocol=${protocol}&game=${encodeURIComponent(build)}`,
  );
  const join = (code: string, build: string) => call(`/v1/rooms/${code}/join`, {
    method: "POST",
    body: JSON.stringify({ modVersion, protocol, gameBuild: build }),
  });

  it.each([
    [currentGameBuild, legacyGameBuild],
    [legacyGameBuild, currentGameBuild],
  ])("only lists and joins online rooms for the exact build %s", async (own, other) => {
    const room = await createRoom("Branch A", own);
    const foreign = await createRoom("Branch B", other);
    const response = await search(own);
    expect(response.status).toBe(200);
    expect(await response.json()).toMatchObject({
      rooms: [{ code: room.code, gameBuild: own }],
    });
    const refused = await join(foreign.code, own);
    expect(refused.status).toBe(409);
    expect(await refused.json()).toMatchObject({ error: "room_incompatible" });
    expect((await join(room.code, own)).status).toBe(201);
  });

  it("rejects unsupported builds for creation, search and join", async () => {
    const response = await call("/v1/rooms", {
      method: "POST",
      body: JSON.stringify({
        name: "UnsupportedBuildRoom",
        modVersion,
        protocol,
        gameBuild: unsupportedGameBuild,
        worldId,
        roomId,
      }),
    });
    expect(response.status).toBe(409);
    expect((await search(unsupportedGameBuild)).status).toBe(409);
    const room = await createRoom("Supported");
    expect((await join(room.code, unsupportedGameBuild)).status).toBe(409);
  });
});
