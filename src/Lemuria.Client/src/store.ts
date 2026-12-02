import type { ReactiveController, ReactiveControllerHost } from 'lit';
import { api, onConnectionUsed, type Connection, type SchemaInfo } from './api.js';

/** database undefined = every database of the connection. */
export type SchemaInvalidated = { connectionId: string; database?: string };

/** Minimal app-wide store: connections + cached schema metadata. */
class AppStore extends EventTarget {
  connections: Connection[] = [];
  /**
   * Connections that reached their server since the last Disconnect. The server pools sessions per connection,
   * so this means "Lemuria may hold open sessions there", not "a query is running".
   */
  connected = new Set<string>();
  private schemas = new Map<string, Promise<SchemaInfo>>();

  constructor() {
    super();
    onConnectionUsed((id) => {
      if (this.connected.has(id)) return;
      this.connected.add(id);
      this.changed();
    });
  }

  /**
   * Close the connection's server sessions and forget its cached schemas. Open query tabs are not told
   * (no 'schema-invalidated'), so they do not reconnect at once; they reconnect on their next Run.
   */
  async disconnect(connectionId: string) {
    await api.disconnect(connectionId);
    for (const key of [...this.schemas.keys()]) if (key.startsWith(connectionId + '|')) this.schemas.delete(key);
    this.connected.delete(connectionId);
    this.changed();
  }

  async loadConnections() {
    this.connections = await api.listConnections();
    this.changed();
  }

  connection(id: string | null | undefined) {
    return this.connections.find((c) => c.id === id);
  }

  /** Cached per connection+database; used by the tree and by editor autocomplete. */
  schema(connectionId: string, database: string | null): Promise<SchemaInfo> {
    const key = `${connectionId}|${database ?? ''}`;
    let p = this.schemas.get(key);
    if (!p) {
      p = api.schema(connectionId, database);
      p.catch(() => this.schemas.delete(key));
      this.schemas.set(key, p);
    }
    return p;
  }

  /**
   * Drop cached schemas for a connection, or for one database of it. Then tell open editors
   * ('schema-invalidated') so their autocomplete reloads. The entry for the default database (key `id|`)
   * is always dropped too: it may be the same database under another name.
   */
  invalidateSchema(connectionId: string, database?: string) {
    const keys = database === undefined ? [...this.schemas.keys()].filter((k) => k.startsWith(connectionId + '|')) : [`${connectionId}|${database}`, `${connectionId}|`];
    for (const key of keys) this.schemas.delete(key);
    this.dispatchEvent(new CustomEvent<SchemaInvalidated>('schema-invalidated', { detail: { connectionId, database } }));
    this.changed();
  }

  private changed() {
    this.dispatchEvent(new Event('change'));
  }
}

export const store = new AppStore();

/** Re-render a Lit host whenever the store changes. */
export class StoreController implements ReactiveController {
  private onChange = () => this.host.requestUpdate();
  constructor(private host: ReactiveControllerHost) {
    host.addController(this);
  }
  hostConnected() {
    store.addEventListener('change', this.onChange);
  }
  hostDisconnected() {
    store.removeEventListener('change', this.onChange);
  }
}

// ---- Theme -----------------------------------------------------------------

export type Theme = 'light' | 'dark';

export function currentTheme(): Theme {
  return document.documentElement.classList.contains('wa-dark') ? 'dark' : 'light';
}

export function setTheme(theme: Theme) {
  const root = document.documentElement;
  root.classList.toggle('wa-dark', theme === 'dark');
  root.classList.toggle('wa-light', theme === 'light');
  localStorage.setItem('lm-theme', theme);
  window.dispatchEvent(new CustomEvent('lm-theme-change', { detail: theme }));
}

// ---- App events (bubble + composed so they cross shadow roots up to <lm-app>) ----

export interface OpenQueryDetail {
  connectionId: string;
  database: string | null;
  sql?: string;
  run?: boolean;
}

export interface EditConnectionDetail {
  connectionId: string | null;
}

declare global {
  interface HTMLElementEventMap {
    'lm-open-query': CustomEvent<OpenQueryDetail>;
    'lm-edit-connection': CustomEvent<EditConnectionDetail>;
  }
  interface WindowEventMap {
    'lm-theme-change': CustomEvent<Theme>;
  }
}

export function emit<K extends 'lm-open-query' | 'lm-edit-connection'>(
  from: EventTarget,
  type: K,
  detail: HTMLElementEventMap[K]['detail'],
) {
  from.dispatchEvent(new CustomEvent(type, { detail, bubbles: true, composed: true }));
}
