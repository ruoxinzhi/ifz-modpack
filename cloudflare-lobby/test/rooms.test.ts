import { exports } from "cloudflare:workers";
import { afterEach, describe, expect, it } from "vitest";

const entry = exports.default as ExportedHandler;
const gameBuild = "0.26.12.2 14 BETA";
const modVersion = "1.3.9";
const protocol = "9";
const openSockets: WebSocket[] = [];

afterEach(() => {
  for (const socket of openSockets.splice(0)) {
    try { socket.close(1000, "test complete"); } catch { /* already closed */ }
  }
});

function request(path: string, init: RequestInit = {}): Request {
  return new Request(`https://lobby.test${path}`, {
    ...init,
    headers: {
      "content-type": "application/json",
      ...init.headers,
    },
  });
}

async function call(path: string, init: RequestInit = {}): Promise<Response> {
  return entry.fetch(request(path, init), {} as never, {} as never);
}

async function createRoom(name: string, version = modVersion): Promise<{
  code: string;
  hostToken: string;
}> {
  const response = await call("/v1/rooms", {
    method: "POST",
    body: JSON.stringify({
      name,
      modVersion: version,
      protocol,
      gameBuild,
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
  if (socket) openSockets.push(socket);
  return result;
}

describe("Cloudflare room directory and room leases", () => {
  it("rejects an incompatible client before allocating a room", async () => {
    const response = await call("/v1/rooms", {
      method: "POST",
      body: JSON.stringify({
        name: "Wrong Build",
        modVersion: "1.3.8",
        protocol,
        gameBuild,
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
      }],
    });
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
