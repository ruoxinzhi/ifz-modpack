import { DurableObject } from "cloudflare:workers";

const ROOM_CODE_ALPHABET = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
const ROOM_CODE_LENGTH = 6;
const MAX_ROOM_NAME_LENGTH = 24;
const MAX_PLAYERS = 8;
const MAX_SEARCH_RESULTS = 100;
const MAX_ACTIVE_ROOMS = 5000;
const MAX_BODY_BYTES = 4096;
const ROOM_LEASE_DEFAULT_SECONDS = 90;
const JOIN_TICKET_SECONDS = 180;
const TURN_CREDENTIAL_TTL_SECONDS = 6 * 60 * 60;
const MAX_SIGNAL_MESSAGE_BYTES = 64 * 1024;
const MAX_SDP_BYTES = 60 * 1024;
const MAX_CANDIDATE_BYTES = 4096;
const MAX_SIGNAL_MESSAGES_PER_WINDOW = 128;
const SIGNAL_WINDOW_MS = 10_000;
const MAX_ICE_CANDIDATES = 96;
const MAX_SESSION_DESCRIPTIONS = 3;
const MAX_TURN_CREDENTIAL_REQUESTS = 3;
const TURN_CREDENTIAL_WINDOW_MS = 10 * 60_000;
const DIRECTORY_ID = "global";

type JsonRecord = Record<string, unknown>;

export interface Env {
  DIRECTORY: DurableObjectNamespace<LobbyDirectory>;
  ROOMS: DurableObjectNamespace<RoomDurableObject>;
  MOD_VERSION: string;
  PROTOCOL_VERSION: string;
  GAME_BUILD: string;
  ROOM_TTL_SECONDS: string;
  HEARTBEAT_SECONDS: string;
  TURN_KEY_ID?: string;
  TURN_KEY_API_TOKEN?: string;
}

interface RoomRecord {
  code: string;
  name: string;
  modVersion: string;
  protocol: string;
  gameBuild: string;
  worldId: string;
  roomId: string;
  players: number;
  maxPlayers: number;
  hostOnline: boolean;
  createdAt: number;
  leaseUntil: number;
}

interface RoomRow {
  code: string;
  name: string;
  host_token_hash: string;
  mod_version: string;
  protocol: string;
  game_build: string;
  world_id: string;
  room_id: string;
  reported_players: number;
  max_players: number;
  host_online: number;
  created_at: number;
  lease_until: number;
}

interface TicketRow {
  token_hash: string;
  peer_id: string;
  state: "reserved" | "connected";
  expires_at: number;
  signal_window_at: number;
  signal_count: number;
  offer_count: number;
  answer_count: number;
  ice_count: number;
  turn_window_at: number;
  turn_count: number;
}

interface SocketAttachment {
  role: "host" | "guest";
  peerId: string;
  ticketHash: string;
}

interface JoinRequest extends JsonRecord {
  modVersion: string;
  protocol: string;
  gameBuild: string;
  playerName?: string;
  reservation?: string;
}

interface ReleaseRequest extends JsonRecord {
  reservation: string;
}

interface CreateRequest extends JsonRecord {
  name: string;
  modVersion: string;
  protocol: string;
  gameBuild: string;
  worldId: string;
  roomId: string;
}

interface DirectoryBindingRequest extends JsonRecord {
  record?: RoomRecord;
  code?: string;
  key?: string;
  limit?: number;
  windowMs?: number;
  now?: number;
}

class HttpError extends Error {
  constructor(
    readonly status: number,
    readonly code: string,
  ) {
    super(code);
  }
}

function json(value: unknown, status = 200): Response {
  return Response.json(value, {
    status,
    headers: {
      "cache-control": "no-store",
      "x-content-type-options": "nosniff",
    },
  });
}

function failure(status: number, error: string, extra: JsonRecord = {}): Response {
  return json({ ok: false, error, ...extra }, status);
}

function textLength(value: string): number {
  return new TextEncoder().encode(value).byteLength;
}

async function readJson<T extends JsonRecord>(
  request: Request,
  maxBytes = MAX_BODY_BYTES,
): Promise<T> {
  const contentType = request.headers.get("content-type") ?? "";
  if (!contentType.toLowerCase().startsWith("application/json")) {
    throw new HttpError(415, "json_required");
  }

  const contentLength = Number(request.headers.get("content-length") ?? "0");
  if (Number.isFinite(contentLength) && contentLength > maxBytes) {
    throw new HttpError(413, "body_too_large");
  }

  const reader = request.body?.getReader();
  if (!reader) throw new HttpError(400, "json_required");
  const chunks: Uint8Array[] = [];
  let size = 0;

  try {
    while (true) {
      const { done, value } = await reader.read();
      if (done) break;
      size += value.byteLength;
      if (size > maxBytes) {
        await reader.cancel();
        throw new HttpError(413, "body_too_large");
      }
      chunks.push(value);
    }
  } finally {
    reader.releaseLock();
  }

  const bytes = new Uint8Array(size);
  let offset = 0;
  for (const chunk of chunks) {
    bytes.set(chunk, offset);
    offset += chunk.byteLength;
  }

  try {
    const value: unknown = JSON.parse(new TextDecoder("utf-8", { fatal: true }).decode(bytes));
    if (value === null || typeof value !== "object" || Array.isArray(value)) {
      throw new Error("object required");
    }
    return value as T;
  } catch {
    throw new HttpError(400, "invalid_json");
  }
}

function bearer(request: Request): string {
  const value = request.headers.get("authorization") ?? "";
  const match = /^Bearer ([A-Za-z0-9_-]{40,128})$/.exec(value);
  return match?.[1] ?? "";
}

function randomBytes(length: number): Uint8Array {
  return crypto.getRandomValues(new Uint8Array(length));
}

function base64Url(bytes: Uint8Array): string {
  let binary = "";
  for (const byte of bytes) binary += String.fromCharCode(byte);
  return btoa(binary).replace(/\+/g, "-").replace(/\//g, "_").replace(/=+$/g, "");
}

function randomToken(length = 32): string {
  return base64Url(randomBytes(length));
}

function randomRoomCode(): string {
  let code = "";
  const bytes = randomBytes(ROOM_CODE_LENGTH);
  for (const byte of bytes) code += ROOM_CODE_ALPHABET[byte % ROOM_CODE_ALPHABET.length];
  return code;
}

function randomId(): string {
  return base64Url(randomBytes(12));
}

async function sha256(value: string): Promise<string> {
  const digest = await crypto.subtle.digest("SHA-256", new TextEncoder().encode(value));
  return Array.from(new Uint8Array(digest), (byte) => byte.toString(16).padStart(2, "0")).join("");
}

function constantTimeEqual(left: string, right: string): boolean {
  if (left.length !== right.length) return false;
  let difference = 0;
  for (let i = 0; i < left.length; i++) {
    difference |= left.charCodeAt(i) ^ right.charCodeAt(i);
  }
  return difference === 0;
}

function validRoomCode(code: string): boolean {
  return code.length === ROOM_CODE_LENGTH
    && Array.from(code).every((character) => ROOM_CODE_ALPHABET.includes(character));
}

function validRoomName(name: unknown): name is string {
  return typeof name === "string"
    && name.trim().length >= 1
    && name.trim().length <= MAX_ROOM_NAME_LENGTH
    && !/[\u0000-\u001f\u007f]/u.test(name);
}

function validReservationToken(value: unknown): value is string {
  return typeof value === "string" && /^[A-Za-z0-9_-]{40,128}$/u.test(value);
}

function validCompatibilityValue(value: unknown, maxLength = 96): value is string {
  return typeof value === "string"
    && value.length > 0
    && value.length <= maxLength
    && !/[\u0000-\u001f\u007f]/u.test(value);
}

function compatible(
  candidate: { modVersion?: unknown; protocol?: unknown; gameBuild?: unknown },
  env: Pick<Env, "MOD_VERSION" | "PROTOCOL_VERSION" | "GAME_BUILD">,
): boolean {
  return candidate.modVersion === env.MOD_VERSION
    && candidate.protocol === env.PROTOCOL_VERSION
    && validCompatibilityValue(candidate.gameBuild)
    && supportedGameBuilds(env).includes(candidate.gameBuild);
}

function supportedGameBuilds(env: Pick<Env, "GAME_BUILD">): string[] {
  return env.GAME_BUILD.split(",").map(s => s.trim()).filter(Boolean);
}

function roomFromRow(row: RoomRow): RoomRecord {
  return {
    code: row.code,
    name: row.name,
    modVersion: row.mod_version,
    protocol: row.protocol,
    gameBuild: row.game_build,
    worldId: row.world_id,
    roomId: row.room_id,
    players: row.reported_players,
    maxPlayers: row.max_players,
    hostOnline: row.host_online === 1,
    createdAt: row.created_at,
    leaseUntil: row.lease_until,
  };
}

function publicRoom(room: RoomRecord, now: number): JsonRecord {
  return {
    code: room.code,
    name: room.name,
    modVersion: room.modVersion,
    protocol: room.protocol,
    gameBuild: room.gameBuild,
    worldId: room.worldId,
    roomId: room.roomId,
    players: room.players,
    maxPlayers: room.maxPlayers,
    transport: "webrtc",
    age: Math.max(0, Math.floor((now - room.createdAt) / 1000)),
    updatedAt: room.leaseUntil - ROOM_LEASE_DEFAULT_SECONDS * 1000,
  };
}

function leaseSeconds(env: Env): number {
  const configured = Number(env.ROOM_TTL_SECONDS);
  return Number.isInteger(configured) && configured >= 30 && configured <= 300
    ? configured
    : ROOM_LEASE_DEFAULT_SECONDS;
}

function getRoomStub(env: Env, code: string): DurableObjectStub<RoomDurableObject> {
  return env.ROOMS.get(env.ROOMS.idFromName(code));
}

function getDirectoryStub(env: Env): DurableObjectStub<LobbyDirectory> {
  return env.DIRECTORY.get(env.DIRECTORY.idFromName(DIRECTORY_ID));
}

async function postJson(stub: DurableObjectStub, path: string, body: unknown): Promise<Response> {
  return stub.fetch(`https://internal${path}`, {
    method: "POST",
    headers: { "content-type": "application/json" },
    body: JSON.stringify(body),
  });
}

async function directoryRateLimit(
  request: Request,
  env: Env,
  operation: string,
  limit: number,
  windowMs: number,
): Promise<Response | null> {
  const ip = request.headers.get("cf-connecting-ip") ?? "local";
  const key = await sha256(`${operation}:${ip}`);
  const response = await postJson(getDirectoryStub(env), "/_internal/rate-limit", {
    key,
    limit,
    windowMs,
    now: Date.now(),
  });
  if (!response.ok) return failure(503, "directory_unavailable");
  const result = await response.json() as { allowed: boolean; retryAfter: number };
  if (result.allowed) return null;
  return json(
    { ok: false, error: "rate_limited", retryAfter: result.retryAfter },
    429,
  );
}

function publicOrigin(url: URL): string {
  return url.origin.replace(/^http:/u, "ws:").replace(/^https:/u, "wss:");
}

function turnAvailable(env: Env): boolean {
  return Boolean(env.TURN_KEY_ID?.trim() && env.TURN_KEY_API_TOKEN?.trim());
}

async function handleCreate(request: Request, env: Env, url: URL): Promise<Response> {
  if (!turnAvailable(env)) return failure(503, "turn_unavailable");
  const limited = await directoryRateLimit(request, env, "room-create", 8, 60 * 60_000);
  if (limited) return limited;

  const body = await readJson<CreateRequest>(request);
  if (!validRoomName(body.name)) throw new HttpError(400, "invalid_room_name");
  if (!validCompatibilityValue(body.modVersion)
    || !validCompatibilityValue(body.protocol, 16)
    || !validCompatibilityValue(body.gameBuild)
    || !validCompatibilityValue(body.worldId, 128)
    || !validCompatibilityValue(body.roomId, 128)) {
    return failure(400, "invalid_room_version");
  }
  if (!compatible(body, env)) {
    return failure(409, "client_incompatible", {
      supported: {
        modVersion: env.MOD_VERSION,
        protocol: env.PROTOCOL_VERSION,
        gameBuild: env.GAME_BUILD,
      },
    });
  }

  const name = body.name.trim();
  const now = Date.now();
  const leaseUntil = now + leaseSeconds(env) * 1000;

  for (let attempt = 0; attempt < 5; attempt++) {
    const code = randomRoomCode();
    const hostToken = randomToken();
    const record: RoomRecord = {
      code,
      name,
      modVersion: body.modVersion,
      protocol: body.protocol,
      gameBuild: body.gameBuild,
      worldId: body.worldId,
      roomId: body.roomId,
      players: 1,
      maxPlayers: MAX_PLAYERS,
      hostOnline: false,
      createdAt: now,
      leaseUntil,
    };
    const create = await postJson(getRoomStub(env, code), "/_internal/create", {
      record,
      hostTokenHash: await sha256(hostToken),
    });
    if (create.status === 409) continue;
    if (!create.ok) return failure(503, "room_create_failed");

    const indexed = await postJson(getDirectoryStub(env), "/_internal/upsert", { record });
    if (!indexed.ok) {
      await getRoomStub(env, code).fetch(`https://internal/_internal/delete?code=${code}`, {
        method: "DELETE",
      });
      return failure(503, "directory_unavailable");
    }

    return json({
      ok: true,
      code,
      hostToken,
      name,
      players: 1,
      maxPlayers: MAX_PLAYERS,
      expiresAt: leaseUntil,
      heartbeatSeconds: Math.min(30, Math.floor(leaseSeconds(env) / 3)),
      signalUrl: `${publicOrigin(url)}/v1/rooms/${code}/signal`,
      transport: "webrtc",
    }, 201);
  }

  return failure(503, "room_code_unavailable");
}

async function handleSearch(request: Request, env: Env, url: URL): Promise<Response> {
  const limited = await directoryRateLimit(request, env, "room-search", 120, 60_000);
  if (limited) return limited;
  const query = url.searchParams.get("q") ?? "";
  const version = url.searchParams.get("version") ?? "";
  const protocol = url.searchParams.get("protocol") ?? "";
  const gameBuild = url.searchParams.get("game") ?? "";
  if (query.length > 64) throw new HttpError(400, "query_too_long");
  if (!compatible({ modVersion: version, protocol, gameBuild }, env)) {
    return failure(409, "client_incompatible", {
      supported: {
        modVersion: env.MOD_VERSION,
        protocol: env.PROTOCOL_VERSION,
        gameBuild: env.GAME_BUILD,
      },
    });
  }

  const endpoint = new URL("https://internal/_internal/rooms");
  endpoint.searchParams.set("q", query.trim());
  endpoint.searchParams.set("version", version);
  endpoint.searchParams.set("protocol", protocol);
  endpoint.searchParams.set("game", gameBuild);
  const response = await getDirectoryStub(env).fetch(endpoint);
  if (!response.ok) return failure(503, "directory_unavailable");
    const page = await response.json() as { ok?: boolean; rooms?: RoomRecord[] };
    const origin = publicOrigin(url);
    const available = turnAvailable(env);
    return json({
      ...page,
      turnAvailable: available,
      rooms: available ? (page.rooms ?? []).map((room) => ({
        ...room,
        signalUrl: `${origin}/v1/rooms/${room.code}/signal`,
        transport: "webrtc",
      })) : [],
    });
}

async function handleRoomRequest(
  request: Request,
  env: Env,
  url: URL,
  code: string,
  action: string,
): Promise<Response> {
  if (!validRoomCode(code)) return failure(404, "room_not_found");
  const roomStub = getRoomStub(env, code);

  if (action === "heartbeat" && request.method === "POST") {
    const limited = await directoryRateLimit(request, env, "room-heartbeat", 12, 60_000);
    if (limited) return limited;
    // RoomDurableObject owns the authoritative directory projection. Re-upserting
    // a response snapshot here can overwrite a newer connect/close update.
    return roomStub.fetch(request);
  }

  if (action === "join" && request.method === "POST") {
    const limited = await directoryRateLimit(request, env, "room-join", 24, 10 * 60_000);
    if (limited) return limited;
    const body = await readJson<JoinRequest>(request, 2048);
    if (!compatible(body, env)) return failure(409, "room_incompatible");
    if (body.playerName !== undefined && !validRoomName(body.playerName)) {
      return failure(400, "invalid_player_name");
    }
    const response = await roomStub.fetch(new Request("https://internal/_internal/join", {
      method: "POST",
      headers: { "content-type": "application/json" },
      body: JSON.stringify(body),
    }));
    if (!response.ok) return response;
    const ticket = await response.json() as JsonRecord;
    return json({
      ...ticket,
      signalUrl: `${publicOrigin(url)}/v1/rooms/${code}/signal`,
      transport: "webrtc",
    }, 201);
  }

  if (action === "release" && request.method === "POST") {
    const limited = await directoryRateLimit(request, env, "room-release", 60, 10 * 60_000);
    if (limited) return limited;
    const body = await readJson<ReleaseRequest>(request, 1024);
    if (!validReservationToken(body.reservation)) {
      return failure(400, "invalid_reservation");
    }
    return roomStub.fetch(new Request("https://internal/_internal/release", {
      method: "POST",
      headers: { "content-type": "application/json" },
      body: JSON.stringify(body),
    }));
  }

  if (action === "signal" && request.method === "GET") {
    if (request.headers.get("upgrade")?.toLowerCase() !== "websocket") {
      return failure(426, "websocket_required");
    }
    const limited = await directoryRateLimit(request, env, "room-signal", 30, 60_000);
    if (limited) return limited;
    return roomStub.fetch(request);
  }

  if (action === "" && request.method === "DELETE") {
    // RoomDurableObject owns both the offline tombstone and the Directory delete.
    // Re-deleting here can turn a successful close into an unretryable 503.
    return roomStub.fetch(request);
  }

  return failure(404, "not_found");
}

export default {
  async fetch(request: Request, env: Env): Promise<Response> {
    try {
      const url = new URL(request.url);
      if (url.pathname === "/health" && request.method === "GET") {
        return json({
          ok: true,
          modVersion: env.MOD_VERSION,
          protocol: env.PROTOCOL_VERSION,
          gameBuild: env.GAME_BUILD,
        });
      }
      if (url.pathname === "/v1/rooms" && request.method === "POST") {
        return await handleCreate(request, env, url);
      }
      if (url.pathname === "/v1/rooms" && request.method === "GET") {
        return await handleSearch(request, env, url);
      }
      const roomRoute = /^\/v1\/rooms\/([A-HJ-NP-Z2-9]{6})(?:\/(heartbeat|join|release|signal))?$/u.exec(
        url.pathname,
      );
      if (roomRoute) {
        return await handleRoomRequest(
          request,
          env,
          url,
          roomRoute[1],
          roomRoute[2] ?? "",
        );
      }
      return failure(404, "not_found");
    } catch (error) {
      if (error instanceof HttpError) return failure(error.status, error.code);
      return failure(500, "internal_error");
    }
  },
} satisfies ExportedHandler<Env>;

export class LobbyDirectory extends DurableObject<Env> {
  private readonly sql: SqlStorage;

  constructor(ctx: DurableObjectState, env: Env) {
    super(ctx, env);
    this.sql = ctx.storage.sql;
    this.sql.exec(`
      CREATE TABLE IF NOT EXISTS rooms (
        code TEXT PRIMARY KEY,
        name TEXT NOT NULL,
        mod_version TEXT NOT NULL,
        protocol TEXT NOT NULL,
        game_build TEXT NOT NULL,
        world_id TEXT NOT NULL DEFAULT '',
        room_id TEXT NOT NULL DEFAULT '',
        players INTEGER NOT NULL,
        max_players INTEGER NOT NULL,
        host_online INTEGER NOT NULL,
        created_at INTEGER NOT NULL,
        lease_until INTEGER NOT NULL
      );
      CREATE INDEX IF NOT EXISTS rooms_expiry ON rooms(lease_until);
      CREATE TABLE IF NOT EXISTS rate_limits (
        key TEXT PRIMARY KEY,
        window_started_at INTEGER NOT NULL,
        request_count INTEGER NOT NULL,
        expires_at INTEGER NOT NULL
      );
    `);
    const columns = this.sql.exec("PRAGMA table_info(rate_limits)").toArray() as Array<{ name?: unknown }>;
    if (!columns.some((column) => column.name === "expires_at")) {
      this.sql.exec(
        "ALTER TABLE rate_limits ADD COLUMN expires_at INTEGER NOT NULL DEFAULT 0",
      );
    }
    this.sql.exec("CREATE INDEX IF NOT EXISTS rate_limits_expiry ON rate_limits(expires_at)");
    const roomColumns = this.sql.exec("PRAGMA table_info(rooms)").toArray() as Array<{ name?: unknown }>;
    if (!roomColumns.some((column) => column.name === "world_id")) {
      this.sql.exec("ALTER TABLE rooms ADD COLUMN world_id TEXT NOT NULL DEFAULT ''");
    }
    if (!roomColumns.some((column) => column.name === "room_id")) {
      this.sql.exec("ALTER TABLE rooms ADD COLUMN room_id TEXT NOT NULL DEFAULT ''");
    }
  }

  async fetch(request: Request): Promise<Response> {
    const url = new URL(request.url);
    if (url.pathname === "/_internal/rate-limit" && request.method === "POST") {
      try {
        const body = await readJson<DirectoryBindingRequest>(request, 1024);
        if (!body.key || !Number.isInteger(body.limit) || !Number.isInteger(body.windowMs)) {
          return failure(400, "invalid_rate_limit");
        }
        const result = this.consumeRateLimit(
          body.key,
          body.limit!,
          body.windowMs!,
          Number.isFinite(body.now) ? body.now! : Date.now(),
        );
        return json(result);
      } catch (error) {
        return errorResponse(error);
      }
    }

    if (url.pathname === "/_internal/upsert" && request.method === "POST") {
      try {
        const body = await readJson<DirectoryBindingRequest>(request, 2048);
        if (!body.record || !validRoomCode(body.record.code)) return failure(400, "invalid_room");
        this.upsert(body.record);
        return json({ ok: true });
      } catch (error) {
        return errorResponse(error);
      }
    }

    const roomDelete = /^\/_internal\/room\/([A-HJ-NP-Z2-9]{6})$/u.exec(url.pathname);
    if (roomDelete && request.method === "DELETE") {
      this.sql.exec("DELETE FROM rooms WHERE code = ?", roomDelete[1]);
      return new Response(null, { status: 204 });
    }

    if (url.pathname === "/_internal/rooms" && request.method === "GET") {
      const now = Date.now();
      this.sql.exec("DELETE FROM rooms WHERE lease_until <= ?", now);
      const query = url.searchParams.get("q") ?? "";
      const version = url.searchParams.get("version") ?? "";
      const protocol = url.searchParams.get("protocol") ?? "";
      const game = url.searchParams.get("game") ?? "";
      const rows = this.sql.exec(
        `SELECT code, name, mod_version, protocol, game_build, players AS reported_players, max_players,
                world_id, room_id, host_online, created_at, lease_until
         FROM rooms
         WHERE lease_until > ?
           AND host_online = 1
           AND players < max_players
           AND mod_version = ?
           AND protocol = ?
           AND game_build = ?
           AND (? = '' OR instr(lower(name), lower(?)) > 0 OR instr(lower(code), lower(?)) > 0)
         ORDER BY created_at DESC
         LIMIT ?`,
        now,
        version,
        protocol,
        game,
        query,
        query,
        query,
        MAX_SEARCH_RESULTS,
      ).toArray() as unknown as RoomRow[];
      return json({
        ok: true,
        rooms: rows.map((row) => publicRoom(roomFromRow(row), now)),
      });
    }

    return failure(404, "not_found");
  }

  private consumeRateLimit(
    key: string,
    limit: number,
    windowMs: number,
    now: number,
  ): { allowed: boolean; retryAfter: number } {
    return this.ctx.storage.transactionSync(() => {
      this.sql.exec("DELETE FROM rate_limits WHERE expires_at <= ?", now);
      const row = this.sql.exec(
        "SELECT window_started_at, request_count FROM rate_limits WHERE key = ?",
        key,
      ).toArray()[0] as { window_started_at: number; request_count: number } | undefined;
      if (!row || now - row.window_started_at >= windowMs || now < row.window_started_at) {
        this.sql.exec(
          `INSERT INTO rate_limits (key, window_started_at, request_count, expires_at)
           VALUES (?, ?, 1, ?)
           ON CONFLICT(key) DO UPDATE SET window_started_at = excluded.window_started_at,
                                          request_count = 1,
                                          expires_at = excluded.expires_at`,
          key,
          now,
          now + windowMs,
        );
        return { allowed: true, retryAfter: 0 };
      }
      if (row.request_count >= limit) {
        return {
          allowed: false,
          retryAfter: Math.max(1, Math.ceil((row.window_started_at + windowMs - now) / 1000)),
        };
      }
      this.sql.exec("UPDATE rate_limits SET request_count = request_count + 1 WHERE key = ?", key);
      return { allowed: true, retryAfter: 0 };
    });
  }

  private upsert(record: RoomRecord): void {
    const active = Number(
      this.sql.exec("SELECT COUNT(*) AS count FROM rooms WHERE lease_until > ?", Date.now())
        .toArray()[0]?.count ?? 0,
    );
    if (active >= MAX_ACTIVE_ROOMS) {
      const existing = this.sql.exec("SELECT code FROM rooms WHERE code = ?", record.code).toArray();
      if (existing.length === 0) throw new HttpError(503, "directory_full");
    }
    this.sql.exec(
      `INSERT INTO rooms (code, name, mod_version, protocol, game_build, world_id, room_id,
                          players, max_players, host_online, created_at, lease_until)
       VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)
       ON CONFLICT(code) DO UPDATE SET
         name = excluded.name,
         mod_version = excluded.mod_version,
         protocol = excluded.protocol,
         game_build = excluded.game_build,
         world_id = excluded.world_id,
         room_id = excluded.room_id,
         players = excluded.players,
         max_players = excluded.max_players,
         host_online = excluded.host_online,
         lease_until = excluded.lease_until`,
      record.code,
      record.name,
      record.modVersion,
      record.protocol,
      record.gameBuild,
      record.worldId,
      record.roomId,
      record.players,
      record.maxPlayers,
      record.hostOnline ? 1 : 0,
      record.createdAt,
      record.leaseUntil,
    );
  }
}

export class RoomDurableObject extends DurableObject<Env> {
  private readonly sql: SqlStorage;
  private directorySyncRunning: Promise<void> | null = null;
  private directorySyncRequested = false;
  private closingRoom = false;
  private closeRunning: Promise<boolean> | null = null;

  constructor(ctx: DurableObjectState, env: Env) {
    super(ctx, env);
    this.sql = ctx.storage.sql;
    this.sql.exec(`
      CREATE TABLE IF NOT EXISTS room (
        singleton INTEGER PRIMARY KEY CHECK (singleton = 1),
        code TEXT NOT NULL UNIQUE,
        name TEXT NOT NULL,
        host_token_hash TEXT NOT NULL,
        mod_version TEXT NOT NULL,
        protocol TEXT NOT NULL,
        game_build TEXT NOT NULL,
        world_id TEXT NOT NULL DEFAULT '',
        room_id TEXT NOT NULL DEFAULT '',
        reported_players INTEGER NOT NULL,
        max_players INTEGER NOT NULL,
        host_online INTEGER NOT NULL,
        created_at INTEGER NOT NULL,
        lease_until INTEGER NOT NULL
      );
      CREATE TABLE IF NOT EXISTS join_tickets (
        token_hash TEXT PRIMARY KEY,
        peer_id TEXT NOT NULL UNIQUE,
        reservation_hash TEXT NOT NULL DEFAULT '',
        state TEXT NOT NULL,
        expires_at INTEGER NOT NULL,
        signal_window_at INTEGER NOT NULL DEFAULT 0,
        signal_count INTEGER NOT NULL DEFAULT 0,
        offer_count INTEGER NOT NULL DEFAULT 0,
        answer_count INTEGER NOT NULL DEFAULT 0,
        ice_count INTEGER NOT NULL DEFAULT 0,
        turn_window_at INTEGER NOT NULL DEFAULT 0,
        turn_count INTEGER NOT NULL DEFAULT 0
      );
      CREATE INDEX IF NOT EXISTS join_tickets_expiry ON join_tickets(expires_at);
      CREATE TABLE IF NOT EXISTS reservation_revocations (
        reservation_hash TEXT PRIMARY KEY,
        expires_at INTEGER NOT NULL
      );
      CREATE INDEX IF NOT EXISTS reservation_revocations_expiry
        ON reservation_revocations(expires_at);
      CREATE TABLE IF NOT EXISTS host_limits (
        singleton INTEGER PRIMARY KEY CHECK (singleton = 1),
        turn_window_at INTEGER NOT NULL DEFAULT 0,
        turn_count INTEGER NOT NULL DEFAULT 0
      );
    `);
    const roomColumns = this.sql.exec("PRAGMA table_info(room)").toArray() as Array<{ name?: unknown }>;
    if (!roomColumns.some((column) => column.name === "world_id")) {
      this.sql.exec("ALTER TABLE room ADD COLUMN world_id TEXT NOT NULL DEFAULT ''");
    }
    if (!roomColumns.some((column) => column.name === "room_id")) {
      this.sql.exec("ALTER TABLE room ADD COLUMN room_id TEXT NOT NULL DEFAULT ''");
    }
    const ticketColumns = this.sql.exec("PRAGMA table_info(join_tickets)").toArray() as Array<{ name?: unknown }>;
    if (!ticketColumns.some((column) => column.name === "reservation_hash")) {
      this.sql.exec("ALTER TABLE join_tickets ADD COLUMN reservation_hash TEXT NOT NULL DEFAULT ''");
    }
    this.sql.exec(
      "CREATE INDEX IF NOT EXISTS join_tickets_reservation ON join_tickets(reservation_hash)",
    );
  }

  async fetch(request: Request): Promise<Response> {
    const url = new URL(request.url);
    if (url.pathname === "/_internal/create" && request.method === "POST") {
      return this.create(request);
    }
    if (url.pathname === "/_internal/delete" && request.method === "DELETE") {
      return await this.closeRoom()
        ? new Response(null, { status: 204 })
        : failure(503, "directory_unavailable");
    }
    if (url.pathname === "/_internal/lease" && request.method === "POST") {
      return this.heartbeat(request);
    }
    if (url.pathname === "/_internal/join" && request.method === "POST") {
      return this.join(request);
    }
    if (url.pathname === "/_internal/release" && request.method === "POST") {
      return this.release(request);
    }
    if (/\/signal$/u.test(url.pathname) && request.method === "GET") {
      return this.connectSignal(request);
    }
    if (/\/heartbeat$/u.test(url.pathname) && request.method === "POST") {
      return this.heartbeat(request);
    }
    if (/\/join$/u.test(url.pathname) && request.method === "POST") {
      return this.join(request);
    }
    if (/\/v1\/rooms\/[A-HJ-NP-Z2-9]{6}$/u.test(url.pathname) && request.method === "DELETE") {
      return this.deleteAuthorized(request);
    }
    return failure(404, "not_found");
  }

  async alarm(): Promise<void> {
    const room = this.room();
    if (!room) return;
    if (room.host_online === 1 && room.lease_until > Date.now()) {
      await this.ctx.storage.setAlarm(room.lease_until);
      return;
    }
    await this.closeRoom();
  }

  webSocketMessage(socket: WebSocket, message: string | ArrayBuffer): void {
    this.ctx.waitUntil(this.handleSignalMessage(socket, message).catch(() => {
      try { socket.close(1011, "signal handler failed"); } catch { /* already closed */ }
    }));
  }

  webSocketClose(socket: WebSocket, code: number): void {
    const attachment = socket.deserializeAttachment() as SocketAttachment | null;
    if (!attachment) return;
    if (attachment.role === "guest") {
      this.sql.exec(
        "DELETE FROM join_tickets WHERE token_hash = ? AND state = 'connected'",
        attachment.ticketHash,
      );
      this.notifyHost({ type: "peer-left", peerId: attachment.peerId, code });
      this.scheduleDirectorySync();
      return;
    }
    const hasLiveHost = this.ctx.getWebSockets()
      .some((candidate) => candidate.readyState === WebSocket.OPEN
        && (candidate.deserializeAttachment() as SocketAttachment | null)?.role === "host");
    if (!hasLiveHost) {
      this.updateHostOnline(false);
      this.scheduleDirectorySync();
    }
  }

  webSocketError(socket: WebSocket): void {
    socket.close(1011, "signal error");
  }

  private async create(request: Request): Promise<Response> {
    try {
      if (this.closeRunning) await this.closeRunning;
      const body = await readJson<{
        record?: RoomRecord;
        hostTokenHash?: string;
      }>(request, 2048);
      const record = body.record;
      if (!record || !validRoomCode(record.code) || !validRoomName(record.name)
        || !body.hostTokenHash || !/^[0-9a-f]{64}$/u.test(body.hostTokenHash)
        || record.maxPlayers !== MAX_PLAYERS
        || !validCompatibilityValue(record.modVersion)
        || !validCompatibilityValue(record.protocol, 16)
        || !validCompatibilityValue(record.gameBuild)
        || !validCompatibilityValue(record.worldId, 128)
        || !validCompatibilityValue(record.roomId, 128)) {
        return failure(400, "invalid_room");
      }

      const created = this.ctx.storage.transactionSync(() => {
        if (this.room()) return false;
        this.sql.exec(
          `INSERT INTO room (singleton, code, name, host_token_hash, mod_version, protocol,
                             game_build, world_id, room_id, reported_players, max_players,
                             host_online, created_at, lease_until)
           VALUES (1, ?, ?, ?, ?, ?, ?, ?, ?, 1, ?, 0, ?, ?)`,
          record.code,
          record.name,
          body.hostTokenHash,
          record.modVersion,
          record.protocol,
          record.gameBuild,
          record.worldId,
          record.roomId,
          MAX_PLAYERS,
          record.createdAt,
          record.leaseUntil,
        );
        return true;
      });
      if (!created) return failure(409, "room_code_collision");
      this.closingRoom = false;
      await this.ctx.storage.setAlarm(record.leaseUntil);
      return json({ ok: true }, 201);
    } catch (error) {
      return errorResponse(error);
    }
  }

  private async heartbeat(request: Request): Promise<Response> {
    const room = this.room();
    if (!room || room.lease_until <= Date.now()) return failure(404, "room_expired");
    if (!(await this.authorizedHost(request, room))) return failure(401, "invalid_host_token");

    let body: { players?: number };
    try {
      body = await readJson(request, 1024);
    } catch (error) {
      return errorResponse(error);
    }
    if (!Number.isInteger(body.players) || body.players! < 1 || body.players! > MAX_PLAYERS) {
      return failure(400, "invalid_player_count");
    }
    const current = this.room();
    if (!current || current.lease_until <= Date.now()) return failure(404, "room_expired");
    if (current.host_token_hash !== room.host_token_hash) {
      return failure(401, "invalid_host_token");
    }

    const now = Date.now();
    const ttl = leaseSeconds(this.env);
    const leaseUntil = now + ttl * 1000;
    this.ctx.storage.transactionSync(() => {
      // A connected guest's signalling credential lives with the room lease, not
      // with the original 90-second join window. Keeping both values in one
      // transaction prevents a long-lived healthy room from silently expiring
      // every connected ticket and undercounting occupancy in the directory.
      this.sql.exec("DELETE FROM join_tickets WHERE expires_at <= ?", now);
      this.sql.exec(
        "UPDATE room SET reported_players = ?, lease_until = ? WHERE singleton = 1",
        body.players!,
        leaseUntil,
      );
      this.sql.exec(
        "UPDATE join_tickets SET expires_at = ? WHERE state = 'connected'",
        leaseUntil,
      );
    });
    await this.ctx.storage.setAlarm(leaseUntil);
    await this.syncDirectory();
    const updated = this.currentRoomRecord();
    return updated ? json({ ok: true, ...updated }) : failure(404, "room_expired");
  }

  private async join(request: Request): Promise<Response> {
    const room = this.room();
    const now = Date.now();
    if (!room || room.lease_until <= now) return failure(404, "room_expired");

    let body: JoinRequest;
    try {
      body = await readJson<JoinRequest>(request, 2048);
    } catch (error) {
      return errorResponse(error);
    }
    if (!compatible(body, this.env) || body.gameBuild !== room.game_build
      || body.modVersion !== room.mod_version || body.protocol !== room.protocol) {
      return failure(409, "room_incompatible");
    }
    if (body.playerName !== undefined && !validRoomName(body.playerName)) {
      return failure(400, "invalid_player_name");
    }
    if (body.reservation !== undefined && !validReservationToken(body.reservation)) {
      return failure(400, "invalid_reservation");
    }
    if (room.host_online !== 1) return failure(409, "host_not_ready");

    const joinToken = randomToken();
    const tokenHash = await sha256(joinToken);
    const reservationHash = body.reservation ? await sha256(body.reservation) : "";
    const peerId = randomId();
    const expiresAt = now + JOIN_TICKET_SECONDS * 1000;
    const reserved = this.ctx.storage.transactionSync(() => {
      const current = this.room();
      if (!current || current.lease_until <= Date.now() || current.host_online !== 1
        || current.host_token_hash !== room.host_token_hash) return "host_offline";
      this.sql.exec("DELETE FROM reservation_revocations WHERE expires_at <= ?", now);
      const revoked = this.sql.exec(
        "SELECT 1 AS revoked FROM reservation_revocations WHERE reservation_hash = ?",
        reservationHash,
      ).toArray();
      if (revoked.length > 0) return "cancelled";
      this.sql.exec("DELETE FROM join_tickets WHERE expires_at <= ? AND state = 'reserved'", now);
      const counts = this.sql.exec(
        `SELECT
           SUM(CASE WHEN state = 'connected' THEN 1 ELSE 0 END) AS connected,
           SUM(CASE WHEN state = 'reserved' AND expires_at > ? THEN 1 ELSE 0 END) AS reserved
         FROM join_tickets`,
        now,
      ).toArray()[0] as { connected: number | null; reserved: number | null };
      const connected = Number(counts.connected ?? 0);
      const pending = Number(counts.reserved ?? 0);
      const occupancy = Math.max(current.reported_players, 1 + connected);
      if (occupancy + pending >= current.max_players) return "full";
      this.sql.exec(
        `INSERT INTO join_tickets (token_hash, peer_id, reservation_hash, state, expires_at)
         VALUES (?, ?, ?, 'reserved', ?)`,
        tokenHash,
        peerId,
        reservationHash,
        expiresAt,
      );
      return "created";
    });
    if (reserved === "full") return failure(409, "room_full");
    if (reserved === "cancelled") return failure(409, "join_cancelled");
    if (reserved !== "created") return failure(409, "host_not_ready");
    return json({
      ok: true,
      joinToken,
      peerId,
      expiresAt,
      worldId: room.world_id,
      roomId: room.room_id,
    }, 201);
  }

  private async release(request: Request): Promise<Response> {
    let body: ReleaseRequest;
    try {
      body = await readJson<ReleaseRequest>(request, 1024);
    } catch (error) {
      return errorResponse(error);
    }
    if (!validReservationToken(body.reservation)) {
      return failure(400, "invalid_reservation");
    }
    const reservationHash = await sha256(body.reservation);
    const now = Date.now();
    this.ctx.storage.transactionSync(() => {
      this.sql.exec("DELETE FROM reservation_revocations WHERE expires_at <= ?", now);
      this.sql.exec(
        "DELETE FROM join_tickets WHERE reservation_hash = ? AND state = 'reserved'",
        reservationHash,
      );
      this.sql.exec(
        `INSERT INTO reservation_revocations (reservation_hash, expires_at)
         VALUES (?, ?)
         ON CONFLICT(reservation_hash) DO UPDATE SET expires_at = excluded.expires_at`,
        reservationHash,
        now + JOIN_TICKET_SECONDS * 1000,
      );
    });
    return new Response(null, { status: 204, headers: { "cache-control": "no-store" } });
  }

  private async connectSignal(request: Request): Promise<Response> {
    if (request.headers.get("upgrade")?.toLowerCase() !== "websocket") {
      return failure(426, "websocket_required");
    }
    const room = this.room();
    const now = Date.now();
    if (!room || room.lease_until <= now) return failure(404, "room_expired");

    const token = bearer(request);
    if (!token) return failure(401, "invalid_signal_token");
    const tokenHash = await sha256(token);
    let attachment: SocketAttachment | null = null;

    if (await this.authorizedHost(request, room)) {
      // Hash verification yields. A room may have entered closeRoom or been
      // re-registered while this request was waiting for crypto.
      const current = this.room();
      if (!current || current.lease_until <= Date.now() || this.closingRoom) {
        return failure(404, "room_expired");
      }
      if (current.host_token_hash !== room.host_token_hash) {
        return failure(401, "invalid_signal_token");
      }
      attachment = { role: "host", peerId: "", ticketHash: "" };
    } else {
      const claim = this.ctx.storage.transactionSync(() => {
        const row = this.sql.exec(
          `SELECT token_hash, peer_id, state, expires_at, signal_window_at, signal_count,
                  offer_count, answer_count, ice_count, turn_window_at, turn_count
           FROM join_tickets WHERE token_hash = ?`,
          tokenHash,
        ).toArray()[0] as TicketRow | undefined;
        if (!row || row.state !== "reserved" || row.expires_at <= now) return null;
        const host = this.room();
        if (!host || host.host_online !== 1 || host.lease_until <= now) return null;
        this.sql.exec(
          "UPDATE join_tickets SET state = 'connected', expires_at = ? WHERE token_hash = ?",
          host.lease_until,
          tokenHash,
        );
        return row.peer_id;
      });
      if (!claim) return failure(401, "invalid_signal_token");
      attachment = { role: "guest", peerId: claim, ticketHash: tokenHash };
    }

    const pair = new WebSocketPair();
    const client = pair[0];
    const server = pair[1];
    server.serializeAttachment(attachment);
    if (attachment.role === "host") {
      for (const existing of this.ctx.getWebSockets()) {
        const old = existing.deserializeAttachment() as SocketAttachment | null;
        if (old?.role === "host") {
          try { existing.close(4001, "host signaling replaced"); }
          catch { /* already closing */ }
        }
      }
    }
    this.ctx.acceptWebSocket(server);
    if (attachment.role === "host") {
      this.updateHostOnline(true);
      this.scheduleDirectorySync();
      for (const guest of this.ctx.getWebSockets()) {
        const peer = guest.deserializeAttachment() as SocketAttachment | null;
        if (guest !== server && guest.readyState === WebSocket.OPEN && peer?.role === "guest") {
          this.send(guest, { type: "host-ready" });
          this.send(server, { type: "peer-joined", peerId: peer.peerId });
        }
      }
    } else {
      this.scheduleDirectorySync();
      this.notifyHost({ type: "peer-joined", peerId: attachment.peerId });
    }
    return new Response(null, { status: 101, webSocket: client });
  }

  private async deleteAuthorized(request: Request): Promise<Response> {
    const room = this.room();
    if (!room) return failure(404, "room_not_found");
    if (!(await this.authorizedHost(request, room))) return failure(401, "invalid_host_token");
    const current = this.room();
    if (!current) return new Response(null, { status: 204, headers: { "cache-control": "no-store" } });
    if (current.host_token_hash !== room.host_token_hash) {
      return failure(401, "invalid_host_token");
    }
    if (!await this.closeRoom()) return failure(503, "directory_unavailable");
    return new Response(null, { status: 204, headers: { "cache-control": "no-store" } });
  }

  private closeRoom(): Promise<boolean> {
    if (this.closeRunning) return this.closeRunning;
    const running = this.performCloseRoom();
    this.closeRunning = running;
    const clear = () => {
      if (this.closeRunning === running) this.closeRunning = null;
    };
    running.then(clear, clear);
    return running;
  }

  private async performCloseRoom(): Promise<boolean> {
    const room = this.room();
    if (!room) {
      this.closingRoom = false;
      return true;
    }
    this.closingRoom = true;
    this.directorySyncRequested = false;
    for (const socket of this.ctx.getWebSockets()) {
      try {
        socket.close(1001, "room closed");
      } catch {
        // A failed socket is already leaving and must not block lease cleanup.
      }
    }
    // lease_until = 0 makes the tombstone non-joinable and non-resurrectable while
    // the Directory delete is retried after transient failures.
    this.sql.exec(
      "UPDATE room SET host_online = 0, lease_until = 0 WHERE singleton = 1",
    );
    this.sql.exec("DELETE FROM join_tickets");
    if (this.directorySyncRunning) await this.directorySyncRunning;
    const directory = getDirectoryStub(this.env);
    try {
      const response = await directory.fetch(`https://internal/_internal/room/${room.code}`, {
        method: "DELETE",
      });
      if (!response.ok) throw new Error("directory delete failed: " + response.status);
    } catch {
      // Keep an offline room tombstone so DELETE and the alarm can retry instead
      // of leaving an undeletable, still-indexed room behind.
      this.closingRoom = false;
      try { await this.syncDirectory(); } catch { /* alarm retry owns recovery */ }
      await this.ctx.storage.setAlarm(Date.now() + 30_000);
      return false;
    }
    this.sql.exec("DELETE FROM room WHERE singleton = 1");
    await this.ctx.storage.deleteAlarm();
    return true;
  }

  private async authorizedHost(request: Request, room: RoomRow): Promise<boolean> {
    const token = bearer(request);
    if (!token) return false;
    const tokenHash = await sha256(token);
    return constantTimeEqual(tokenHash, room.host_token_hash);
  }

  private room(): RoomRow | undefined {
    return this.sql.exec(
      `SELECT code, name, host_token_hash, mod_version, protocol, game_build, world_id, room_id,
              reported_players, max_players, host_online, created_at, lease_until
       FROM room WHERE singleton = 1`,
    ).toArray()[0] as RoomRow | undefined;
  }

  private updateHostOnline(online: boolean): void {
    this.sql.exec("UPDATE room SET host_online = ? WHERE singleton = 1", online ? 1 : 0);
  }

  private currentRoomRecord(): RoomRecord | null {
    const room = this.room();
    if (!room) return null;
    const connected = Number(
      this.sql.exec(
        "SELECT COUNT(*) AS count FROM join_tickets WHERE state = 'connected' AND expires_at > ?",
        Date.now(),
      ).toArray()[0]?.count ?? 0,
    );
    return {
      ...roomFromRow(room),
      players: Math.max(room.reported_players, 1 + connected),
    };
  }

  private scheduleDirectorySync(): void {
    if (this.closingRoom) return;
    this.ctx.waitUntil(this.syncDirectory());
  }

  private async syncDirectory(): Promise<void> {
    if (this.closingRoom) return;
    this.directorySyncRequested = true;
    if (this.directorySyncRunning) return this.directorySyncRunning;
    this.directorySyncRunning = (async () => {
      while (this.directorySyncRequested) {
        this.directorySyncRequested = false;
        const room = this.currentRoomRecord();
        if (!room) continue;
        try {
          const response = await postJson(getDirectoryStub(this.env), "/_internal/upsert", { record: room });
          if (!response.ok) throw new Error("directory upsert failed: " + response.status);
        } catch {
          // Directory availability must not tear down an established signaling session.
        }
      }
    })().finally(() => {
      this.directorySyncRunning = null;
      if (this.directorySyncRequested) this.scheduleDirectorySync();
    });
    return this.directorySyncRunning;
  }

  private async handleSignalMessage(socket: WebSocket, input: string | ArrayBuffer): Promise<void> {
    const attachment = socket.deserializeAttachment() as SocketAttachment | null;
    if (!attachment || socket.readyState !== WebSocket.OPEN) return;
    if (typeof input !== "string") {
      socket.close(1003, "text signaling messages required");
      return;
    }
    if (textLength(input) > MAX_SIGNAL_MESSAGE_BYTES) {
      socket.close(1009, "signaling message too large");
      return;
    }

    let message: JsonRecord;
    try {
      const parsed: unknown = JSON.parse(input);
      if (parsed === null || typeof parsed !== "object" || Array.isArray(parsed)) {
        socket.close(1008, "invalid signaling message");
        return;
      }
      message = parsed as JsonRecord;
    } catch {
      socket.close(1008, "invalid signaling message");
      return;
    }

    const type = message.type;
    if (type === "turn-request") {
      if (Object.keys(message).length !== 1) {
        socket.close(1008, "invalid or excessive TURN request");
        return;
      }
      if (!await this.allowSignal(attachment, "turn")) {
        if (attachment.role === "host") {
          // Keep the room's signalling socket alive. The host can continue with
          // STUN and retry credentials after the bounded refresh window.
          this.send(socket, { type: "turn-unavailable" });
          return;
        }
        socket.close(1008, "invalid or excessive TURN request");
        return;
      }
      const servers = await this.turnIceServers(attachment);
      this.send(socket, servers
        ? { type: "turn-credentials", iceServers: servers }
        : { type: "turn-unavailable" });
      return;
    }

    if (type !== "offer" && type !== "answer" && type !== "ice") {
      socket.close(1008, "unsupported signaling message");
      return;
    }

    if (type === "offer") {
      if (attachment.role !== "host" || !this.onlyKeys(message, ["type", "peerId", "sdp"])
        || typeof message.peerId !== "string" || !this.validSdp(message.sdp)) {
        socket.close(1008, "invalid offer");
        return;
      }
    } else if (type === "answer") {
      if (attachment.role !== "guest" || !this.onlyKeys(message, ["type", "sdp"])
        || !this.validSdp(message.sdp)) {
        socket.close(1008, "invalid answer");
        return;
      }
    } else if (!this.validIce(message, attachment.role)) {
      socket.close(1008, "invalid ICE candidate");
      return;
    }

    const peerId = attachment.role === "host" ? message.peerId as string : attachment.peerId;
    if (!await this.allowSignal(attachment, type, peerId)) {
      socket.close(1008, "signaling limit exceeded");
      return;
    }

    if (attachment.role === "host") {
      const guest = this.guestSocket(peerId);
      if (!guest) {
        this.send(socket, { type: "peer-unavailable", peerId });
        return;
      }
      const { peerId: _peerId, ...forward } = message;
      this.send(guest, forward);
    } else {
      const host = this.hostSocket();
      if (!host) {
        this.send(socket, { type: "host-offline" });
        return;
      }
      this.send(host, { ...message, peerId: attachment.peerId });
    }
  }

  private onlyKeys(message: JsonRecord, allowed: string[]): boolean {
    return Object.keys(message).every((key) => allowed.includes(key));
  }

  private validSdp(value: unknown): value is string {
    return typeof value === "string"
      && value.length > 0
      && value.length <= MAX_SDP_BYTES
      && value.startsWith("v=0");
  }

  private validIce(message: JsonRecord, role: SocketAttachment["role"]): boolean {
    const allowed = role === "host"
      ? ["type", "peerId", "candidate", "sdpMid", "sdpMLineIndex", "usernameFragment"]
      : ["type", "candidate", "sdpMid", "sdpMLineIndex", "usernameFragment"];
    if (!this.onlyKeys(message, allowed)) return false;
    if (role === "host" && (typeof message.peerId !== "string" || message.peerId.length > 32)) {
      return false;
    }
    if (typeof message.candidate !== "string" || message.candidate.length > MAX_CANDIDATE_BYTES) {
      return false;
    }
    if (message.candidate !== "" && !message.candidate.startsWith("candidate:")) return false;
    if (message.sdpMid !== null && message.sdpMid !== undefined
      && (typeof message.sdpMid !== "string" || message.sdpMid.length > 128)) return false;
    if (message.sdpMLineIndex !== null && message.sdpMLineIndex !== undefined
      && (!Number.isInteger(message.sdpMLineIndex)
        || (message.sdpMLineIndex as number) < 0
        || (message.sdpMLineIndex as number) > 255)) return false;
    if ((message.sdpMid === null || message.sdpMid === undefined)
      && (message.sdpMLineIndex === null || message.sdpMLineIndex === undefined)
      && message.candidate !== "") return false;
    return message.usernameFragment === undefined
      || typeof message.usernameFragment === "string" && message.usernameFragment.length <= 256;
  }

  private async allowSignal(
    attachment: SocketAttachment,
    type: "offer" | "answer" | "ice" | "turn",
    targetPeerId = attachment.peerId,
  ): Promise<boolean> {
    const now = Date.now();
    if (attachment.role === "host" && type === "turn") {
      return this.ctx.storage.transactionSync(() => {
        const row = this.sql.exec(
          "SELECT turn_window_at, turn_count FROM host_limits WHERE singleton = 1",
        ).toArray()[0] as { turn_window_at: number; turn_count: number } | undefined;
        let windowAt = row?.turn_window_at ?? 0;
        let count = row?.turn_count ?? 0;
        if (now - windowAt >= TURN_CREDENTIAL_WINDOW_MS || now < windowAt) {
          windowAt = now;
          count = 0;
        }
        if (count >= MAX_TURN_CREDENTIAL_REQUESTS) return false;
        this.sql.exec(
          `INSERT INTO host_limits (singleton, turn_window_at, turn_count)
           VALUES (1, ?, ?)
           ON CONFLICT(singleton) DO UPDATE SET turn_window_at = excluded.turn_window_at,
                                                turn_count = excluded.turn_count`,
          windowAt,
          count + 1,
        );
        return true;
      });
    }
    return this.ctx.storage.transactionSync(() => {
      const row = this.sql.exec(
        `SELECT token_hash, peer_id, state, expires_at, signal_window_at, signal_count,
                offer_count, answer_count, ice_count, turn_window_at, turn_count
         FROM join_tickets WHERE ${attachment.role === "guest" ? "token_hash = ?" : "peer_id = ?"}`,
        attachment.role === "guest" ? attachment.ticketHash : targetPeerId,
      ).toArray()[0] as TicketRow | undefined;
      if (!row || row.state !== "connected" || row.expires_at <= now) return false;

      let signalWindowAt = row.signal_window_at;
      let signalCount = row.signal_count;
      if (now - signalWindowAt >= SIGNAL_WINDOW_MS || now < signalWindowAt) {
        signalWindowAt = now;
        signalCount = 0;
      }
      if (signalCount >= MAX_SIGNAL_MESSAGES_PER_WINDOW) return false;
      signalCount++;

      let offerCount = row.offer_count;
      let answerCount = row.answer_count;
      let iceCount = row.ice_count;
      let turnWindowAt = row.turn_window_at;
      let turnCount = row.turn_count;
      if (type === "offer" && ++offerCount > MAX_SESSION_DESCRIPTIONS) return false;
      if (type === "answer" && ++answerCount > MAX_SESSION_DESCRIPTIONS) return false;
      if (type === "ice" && ++iceCount > MAX_ICE_CANDIDATES) return false;
      if (type === "turn") {
        if (now - turnWindowAt >= TURN_CREDENTIAL_WINDOW_MS || now < turnWindowAt) {
          turnWindowAt = now;
          turnCount = 0;
        }
        if (++turnCount > MAX_TURN_CREDENTIAL_REQUESTS) return false;
      }
      this.sql.exec(
        `UPDATE join_tickets
         SET signal_window_at = ?, signal_count = ?, offer_count = ?, answer_count = ?,
             ice_count = ?, turn_window_at = ?, turn_count = ?
         WHERE token_hash = ?`,
        signalWindowAt,
        signalCount,
        offerCount,
        answerCount,
        iceCount,
        turnWindowAt,
        turnCount,
        row.token_hash,
      );
      return true;
    });
  }

  private hostSocket(): WebSocket | null {
    return this.ctx.getWebSockets().find((socket) => {
      const attachment = socket.deserializeAttachment() as SocketAttachment | null;
      return socket.readyState === WebSocket.OPEN && attachment?.role === "host";
    }) ?? null;
  }

  private guestSocket(peerId: string): WebSocket | null {
    return this.ctx.getWebSockets().find((socket) => {
      const attachment = socket.deserializeAttachment() as SocketAttachment | null;
      return socket.readyState === WebSocket.OPEN
        && attachment?.role === "guest"
        && attachment.peerId === peerId;
    }) ?? null;
  }

  private notifyHost(message: JsonRecord): void {
    const host = this.hostSocket();
    if (host) this.send(host, message);
  }

  private send(socket: WebSocket, message: JsonRecord): void {
    if (socket.readyState !== WebSocket.OPEN) return;
    if (socket.bufferedAmount > 256 * 1024) {
      socket.close(1013, "signaling backpressure");
      return;
    }
    try {
      socket.send(JSON.stringify(message));
    } catch {
      socket.close(1011, "signaling send failed");
    }
  }

  private async turnIceServers(attachment: SocketAttachment): Promise<unknown[] | null> {
    const keyId = this.env.TURN_KEY_ID;
    const secret = this.env.TURN_KEY_API_TOKEN;
    if (!keyId || !secret) return null;
    const room = this.room();
    if (!room) return null;

    const controller = new AbortController();
    const timeout = setTimeout(() => controller.abort(), 5_000);
    try {
      const response = await fetch(
        `https://rtc.live.cloudflare.com/v1/turn/keys/${encodeURIComponent(keyId)}/credentials/generate-ice-servers`,
        {
          method: "POST",
          signal: controller.signal,
          headers: {
            authorization: `Bearer ${secret}`,
            "content-type": "application/json",
          },
          body: JSON.stringify({
            ttl: TURN_CREDENTIAL_TTL_SECONDS,
            customIdentifier: `${room.code}-${attachment.peerId || "host"}`,
          }),
        },
      );
      if (!response.ok) return null;
      const data = await response.json() as { iceServers?: unknown };
      if (!Array.isArray(data.iceServers)) return null;
      const servers: JsonRecord[] = [];
      for (const raw of data.iceServers) {
        if (raw === null || typeof raw !== "object" || Array.isArray(raw)) continue;
        const server = raw as JsonRecord;
        const urls = Array.isArray(server.urls) ? server.urls : [server.urls];
        const safeUrls = urls.filter(
          (candidate): candidate is string => typeof candidate === "string"
            && /^(stun|stuns|turn|turns):(?:stun|turn)\.cloudflare\.com(?::\d+)?(?:\?transport=(?:udp|tcp))?$/u.test(candidate),
        );
        if (safeUrls.length === 0) continue;
        const safe: JsonRecord = { urls: safeUrls };
        if (typeof server.username === "string" && server.username.length <= 256) {
          safe.username = server.username;
        }
        if (typeof server.credential === "string" && server.credential.length <= 512) {
          safe.credential = server.credential;
        }
        if (safeUrls.some((value) => value.startsWith("turn:") || value.startsWith("turns:"))
          && (!safe.username || !safe.credential)) continue;
        servers.push(safe);
      }
      return servers.length > 0 ? servers : null;
    } catch {
      return null;
    } finally {
      clearTimeout(timeout);
    }
  }
}

function errorResponse(error: unknown): Response {
  if (error instanceof HttpError) return failure(error.status, error.code);
  return failure(500, "internal_error");
}
