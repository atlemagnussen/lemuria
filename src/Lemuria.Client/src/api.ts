// Typed client for the .NET API. Keep in sync with Lemuria.Server/Api/Endpoints.cs.

/**
 * sql: SQL login. entra: Entra ID user, signed in with device code (username = account, no password).
 * entra-sp: Entra ID service principal (username = client ID, password = client secret).
 */
export type AuthType = 'sql' | 'entra' | 'entra-sp';

export interface Connection {
  id: string;
  name: string;
  /** Folder in the connection tree (e.g. "Dev", "Prod"). null = no group. */
  group: string | null;
  /** Production database: marked red in the tree and on its query tabs. */
  production: boolean;
  provider: string;
  host: string;
  port: number | null;
  database: string | null;
  authType: AuthType;
  username: string | null;
  hasPassword: boolean;
  encrypt: boolean;
  trustServerCertificate: boolean;
}

export interface ConnectionInput {
  id?: string | null;
  name: string;
  group: string | null;
  production: boolean;
  provider: string;
  host: string;
  port: number | null;
  database: string | null;
  authType: AuthType;
  username: string | null;
  /** null keeps the stored password on update. */
  password: string | null;
  encrypt: boolean;
  trustServerCertificate: boolean;
}

export interface Provider {
  key: string;
  displayName: string;
  defaultPort: number;
}

export interface SchemaColumn {
  name: string;
  dataType: string;
  nullable: boolean;
  isPrimaryKey: boolean;
}
/** columns and refColumns pair up by position. */
export interface ForeignKey {
  name: string;
  columns: string[];
  refSchema: string;
  refTable: string;
  refColumns: string[];
}
export interface SchemaObject {
  name: string;
  type: 'table' | 'view';
  columns: SchemaColumn[];
  foreignKeys: ForeignKey[];
}
export interface SchemaNode {
  name: string;
  objects: SchemaObject[];
}
export interface SchemaInfo {
  schemas: SchemaNode[];
}

/** Per-table extras, loaded when a table is expanded in the tree. ddl recreates the object (never run by the server). */
export interface ObjectDetails {
  /** definition is the short form (expression) for check/default/exclude. */
  constraints: {
    name: string;
    type: 'primary' | 'unique' | 'foreign' | 'check' | 'default' | 'exclude';
    columns: string[];
    definition: string | null;
    ddl: string;
  }[];
  /** isConstraint: backs a primary key/unique/exclusion constraint, so it is dropped via the constraint. */
  indexes: { name: string; kind: string; isUnique: boolean; isPrimaryKey: boolean; isConstraint: boolean; columns: string[]; ddl: string }[];
  triggers: { name: string; timing: 'BEFORE' | 'AFTER' | 'INSTEAD OF'; events: string[]; enabled: boolean; ddl: string }[];
}

export type CellValue = string | number | boolean | null;

export interface ResultSet {
  columns: { name: string; type: string }[];
  rows: CellValue[][];
  truncated: boolean;
}

export interface QueryError {
  message: string;
  line: number | null;
  number: number | null;
}

export interface QueryResponse {
  resultSets: ResultSet[];
  messages: string[];
  recordsAffected: number;
  elapsedMs: number;
  error: QueryError | null;
  /** The query reached the server (false: could not connect, or blocked before connecting). */
  connected: boolean;
}

export class ApiError extends Error {
  constructor(
    message: string,
    public status: number,
    public details?: unknown,
  ) {
    super(message);
  }
}

/** Sent with a 401 when an Entra ID account must sign in before the request can succeed. */
export interface SignInRequest {
  username: string;
  tenant: string | null;
}

export interface DeviceCodeFlow {
  id: string;
  state: 'pending' | 'done' | 'error' | 'cancelled';
  userCode: string | null;
  verificationUri: string | null;
  username: string | null;
  error: string | null;
}

/** Runs the sign-in UI; resolves when signed in, rejects when the user gives up. Set by lm-entra-signin. */
let signInHandler: ((req: SignInRequest) => Promise<void>) | null = null;
let pendingSignIn: Promise<void> | null = null;

export function setSignInHandler(handler: (req: SignInRequest) => Promise<void>) {
  signInHandler = handler;
}

/** One sign-in at a time: the tree and the editor often fail together, and they all wait for the same sign-in. */
function signIn(req: SignInRequest) {
  pendingSignIn ??= signInHandler!(req).finally(() => (pendingSignIn = null));
  return pendingSignIn;
}

/** Told when a request reached a saved connection's server (store marks it connected). Set by the store. */
let connectionUsedHandler: ((connectionId: string) => void) | null = null;

export function onConnectionUsed(handler: (connectionId: string) => void) {
  connectionUsedHandler = handler;
}

async function used<T>(connectionId: string, p: Promise<T>): Promise<T> {
  const value = await p;
  connectionUsedHandler?.(connectionId);
  return value;
}

async function request<T>(method: string, url: string, body?: unknown, signal?: AbortSignal): Promise<T> {
  try {
    return await send<T>(method, url, body, signal);
  } catch (e) {
    const req = e instanceof ApiError && e.status === 401 ? (e.details as { signIn?: SignInRequest })?.signIn : undefined;
    if (!req || !signInHandler) throw e;
    try {
      await signIn(req);
    } catch {
      throw e; // sign-in cancelled or failed: report the original error
    }
    return send<T>(method, url, body, signal);
  }
}

async function send<T>(method: string, url: string, body?: unknown, signal?: AbortSignal): Promise<T> {
  const res = await fetch(url, {
    method,
    headers: body !== undefined ? { 'Content-Type': 'application/json' } : undefined,
    body: body !== undefined ? JSON.stringify(body) : undefined,
    signal,
  });
  if (res.status === 204) return undefined as T;
  const data = res.headers.get('content-type')?.includes('json') ? await res.json() : await res.text();
  if (!res.ok) {
    const msg =
      (typeof data === 'object' && data && ('error' in data ? data.error : 'detail' in data ? data.detail : data.title)) ||
      res.statusText;
    throw new ApiError(String(msg), res.status, data);
  }
  return data as T;
}

export const api = {
  providers: () => request<Provider[]>('GET', '/api/providers'),
  listConnections: () => request<Connection[]>('GET', '/api/connections'),
  createConnection: (c: ConnectionInput) => request<Connection>('POST', '/api/connections', c),
  updateConnection: (id: string, c: ConnectionInput) => request<Connection>('PUT', `/api/connections/${id}`, c),
  deleteConnection: (id: string) => request<void>('DELETE', `/api/connections/${id}`),
  testConnection: (c: ConnectionInput) =>
    request<{ ok: boolean; serverVersion?: string; error?: string }>('POST', '/api/connections/test', c),
  /** Close the server sessions of a connection. The next request opens new ones. */
  disconnect: (id: string) => request<void>('POST', `/api/connections/${id}/disconnect`),
  databases: (id: string) => used(id, request<string[]>('GET', `/api/connections/${id}/databases`)),
  schema: (id: string, database: string | null) =>
    used(
      id,
      request<SchemaInfo>(
        'GET',
        `/api/connections/${id}/schema${database ? `?database=${encodeURIComponent(database)}` : ''}`,
      ),
    ),
  objectDetails: (id: string, database: string, schema: string, name: string) =>
    used(
      id,
      request<ObjectDetails>(
        'GET',
        `/api/connections/${id}/object-details?${new URLSearchParams({ database, schema, name })}`,
      ),
    ),
  startDeviceCode: (req: SignInRequest) => send<DeviceCodeFlow>('POST', '/api/entra/device-code', req),
  deviceCode: (id: string) => send<DeviceCodeFlow>('GET', `/api/entra/device-code/${id}`),
  cancelDeviceCode: (id: string) => send<void>('DELETE', `/api/entra/device-code/${id}`),
  /** allowWrites only matters on production connections, which are read-only without it. */
  query: async (connectionId: string, database: string | null, sql: string, allowWrites: boolean, signal?: AbortSignal) => {
    const res = await request<QueryResponse>('POST', '/api/query', { connectionId, database, sql, allowWrites }, signal);
    if (res.connected) connectionUsedHandler?.(connectionId);
    return res;
  },
};
