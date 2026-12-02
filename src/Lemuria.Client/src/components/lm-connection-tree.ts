import { LitElement, css, html, nothing, type TemplateResult } from 'lit';
import { repeat } from 'lit/directives/repeat.js';
import { api, type Connection, type ForeignKey, type ObjectDetails, type SchemaInfo, type SchemaObject } from '../api.js';
import { emit, store, StoreController } from '../store.js';
import { confirmAction } from '../confirm-dialog.js';

type Load<T> = { state: 'loading' } | { state: 'ok'; value: T } | { state: 'error'; message: string };

/**
 * Engine-specific SQL the explorer writes into the editor. `table` is the quoted "schema.table".
 * Nothing here is run without the user pressing Run: drops and trigger toggles only open a tab.
 */
interface Dialect {
  quote: (name: string) => string;
  selectTop: (fq: string, n: number) => string;
  dropIndex: (schema: string, table: string, index: string) => string;
  dropTrigger: (schema: string, table: string, trigger: string) => string;
}
const dialects: Record<string, Dialect> = {
  sqlserver: {
    quote: (name) => `[${name.replace(/]/g, ']]')}]`,
    selectTop: (fq, n) => `SELECT TOP (${n}) *\nFROM ${fq};\n`,
    dropIndex: (_schema, table, index) => `DROP INDEX ${dialects.sqlserver.quote(index)} ON ${table};\n`,
    dropTrigger: (schema, _table, trigger) => `DROP TRIGGER ${dialects.sqlserver.quote(schema)}.${dialects.sqlserver.quote(trigger)};\n`,
  },
  postgres: {
    quote: (name) => `"${name.replace(/"/g, '""')}"`,
    selectTop: (fq, n) => `SELECT *\nFROM ${fq}\nLIMIT ${n};\n`,
    dropIndex: (schema, _table, index) => `DROP INDEX ${dialects.postgres.quote(schema)}.${dialects.postgres.quote(index)};\n`,
    dropTrigger: (_schema, table, trigger) => `DROP TRIGGER ${dialects.postgres.quote(trigger)} ON ${table};\n`,
  },
};
const dialectOf = (c: Connection) => dialects[c.provider] ?? dialects.sqlserver;

type LeafAction = { icon: string; title: string; run: () => void };

/** A foreign key seen from the referenced table: `fk` lives on `schema.table`. */
type IncomingKey = { schema: string; table: string; fk: ForeignKey };

/** Incoming foreign keys per "schema.table", built once per loaded schema. */
const incomingCache = new WeakMap<SchemaInfo, Map<string, IncomingKey[]>>();
function incomingKeys(info: SchemaInfo): Map<string, IncomingKey[]> {
  let map = incomingCache.get(info);
  if (!map) {
    map = new Map();
    for (const s of info.schemas)
      for (const o of s.objects)
        for (const fk of o.foreignKeys ?? []) {
          const key = `${fk.refSchema}.${fk.refTable}`;
          let list = map.get(key);
          if (!list) map.set(key, (list = []));
          list.push({ schema: s.name, table: o.name, fk });
        }
    incomingCache.set(info, map);
  }
  return map;
}

/**
 * Left-hand object explorer: connections → databases → tables/views → columns.
 * Everything below a connection is loaded lazily on expand.
 */
export class LmConnectionTree extends LitElement {
  static properties = {
    filter: { state: true },
  };

  declare filter: string;

  private databases = new Map<string, Load<string[]>>();
  private schemas = new Map<string, Load<SchemaInfo>>();
  /** Per-table constraints/indexes/triggers, keyed like the table node. */
  private details = new Map<string, Load<ObjectDetails>>();
  /** Table/view nodes with a refresh in flight. */
  private refreshing = new Set<string>();
  /** Keys of folder/table nodes the user expanded (children are only rendered once expanded). */
  private expanded = new Set<string>();

  constructor() {
    super();
    new StoreController(this);
    this.filter = '';
  }

  static styles = css`
    :host {
      display: flex;
      flex-direction: column;
      height: 100%;
      min-height: 0;
      background: var(--wa-color-surface-lowered);
    }
    .head {
      display: flex;
      align-items: center;
      gap: var(--wa-space-2xs);
      padding: var(--wa-space-xs) var(--wa-space-xs) var(--wa-space-xs) var(--wa-space-s);
      font-size: var(--wa-font-size-xs);
      font-weight: 600;
      text-transform: uppercase;
      letter-spacing: 0.04em;
      color: var(--wa-color-text-quiet);
    }
    .head span {
      flex: 1;
    }
    .search {
      padding: 0 var(--wa-space-s) var(--wa-space-xs);
    }
    .scroll {
      flex: 1;
      overflow: auto;
      min-height: 0;
    }
    wa-tree {
      --indent-guide-width: 1px;
      /* Tables nest six levels deep (connection → … → Keys → key); the 2em default eats the sidebar. */
      --indent-size: 1.25em;
      font-size: var(--wa-font-size-s);
    }
    wa-tree-item::part(label) {
      flex: 1;
      min-width: 0;
    }
    .node {
      display: flex;
      align-items: center;
      gap: 6px;
      width: 100%;
      min-width: 0;
      padding-right: var(--wa-space-xs);
      white-space: nowrap;
    }
    .node .text {
      overflow: hidden;
      text-overflow: ellipsis;
    }
    .node .meta {
      color: var(--wa-color-text-quiet);
      font-size: var(--wa-font-size-xs);
      padding-left: 8px;
      /* Zero basis: meta only gets the space the name leaves over. Full text is in the node's title. */
      flex: 1 1 0;
      text-align: right;
      white-space: nowrap;
      min-width: 0;
      overflow: hidden;
      text-overflow: ellipsis;
    }
    .node wa-icon {
      color: var(--wa-color-text-quiet);
      flex: none;
    }
    .node .actions {
      display: none;
      margin-left: auto;
      gap: 2px;
    }
    wa-tree-item:hover > .node .actions,
    .node:hover .actions {
      display: flex;
    }
    /* Leaf rows are narrow: on hover the actions take the meta's place, so the name keeps its room. */
    .node:has(.actions):hover .meta {
      display: none;
    }
    .actions wa-button::part(base) {
      padding: 0 4px;
      height: 20px;
      min-width: 0;
      width: auto;
    }
    .node wa-icon.prod {
      color: var(--wa-color-danger-fill-loud);
    }
    .online {
      flex: none;
      width: 7px;
      height: 7px;
      border-radius: 50%;
      background: var(--wa-color-success-fill-loud);
    }
    wa-icon[data-spin] {
      animation: spin 1s linear infinite;
    }
    @keyframes spin {
      to {
        transform: rotate(360deg);
      }
    }
    .error {
      color: var(--wa-color-danger-fill-loud);
      font-size: var(--wa-font-size-xs);
      white-space: normal;
    }
    .empty {
      padding: var(--wa-space-m);
      color: var(--wa-color-text-quiet);
      font-size: var(--wa-font-size-s);
      text-align: center;
    }
  `;

  render() {
    const connections = store.connections;
    return html`
      <div class="head">
        <span>Connections</span>
        <wa-button size="small" appearance="plain" title="New connection" @click=${() => emit(this, 'lm-edit-connection', { connectionId: null })}>
          <wa-icon name="plus" label="New connection"></wa-icon>
        </wa-button>
      </div>
      <div class="search">
        <wa-input size="small" placeholder="Filter objects…" with-clear .value=${this.filter} @input=${(e: Event) => (this.filter = (e.target as HTMLInputElement).value)}>
          <wa-icon slot="start" name="magnifying-glass"></wa-icon>
        </wa-input>
      </div>
      <div class="scroll">
        ${connections.length === 0
          ? html`<div class="empty">
              No connections yet.<br /><br />
              <wa-button size="small" variant="brand" @click=${() => emit(this, 'lm-edit-connection', { connectionId: null })}>Add connection</wa-button>
            </div>`
          : html`<wa-tree selection="leaf">${this.renderGroups(connections)}</wa-tree>`}
      </div>
    `;
  }

  /**
   * Groups (e.g. Dev, Prod) start collapsed, so you open the one you mean on purpose.
   * Ungrouped connections go in "No group", last. With no groups at all the list stays flat.
   */
  private renderGroups(connections: Connection[]) {
    if (!connections.some((c) => c.group)) return connections.map((c) => this.renderConnection(c));
    const groups = new Map<string | null, Connection[]>();
    for (const c of connections) {
      let list = groups.get(c.group);
      if (!list) groups.set(c.group, (list = []));
      list.push(c);
    }
    const names = [...groups.keys()].sort((a, b) => (a === null ? 1 : b === null ? -1 : a.localeCompare(b)));
    return repeat(
      names,
      (name) => name ?? '',
      (name) => html`
        <wa-tree-item>
          <div class="node">
            <wa-icon name=${name === null ? 'folder-minus' : 'folder'}></wa-icon>
            <span class="text">${name ?? 'No group'}</span>
            <span class="meta">${groups.get(name)!.length}</span>
          </div>
          ${repeat(groups.get(name)!, (c) => c.id, (c) => this.renderConnection(c))}
        </wa-tree-item>
      `,
    );
  }

  private renderConnection(c: Connection) {
    const dbs = this.databases.get(c.id);
    return html`
      <wa-tree-item ?lazy=${!dbs} @wa-lazy-load=${(e: Event) => this.onLazy(e, () => this.loadDatabases(c.id))}>
        <div class="node" @dblclick=${(e: Event) => this.openQuery(e, c.id, c.database)}>
          <wa-icon name="server" class=${c.production ? 'prod' : ''}></wa-icon>
          <span class="text" title="${c.host}${c.production ? ' (production)' : ''}">${c.name}</span>
          ${store.connected.has(c.id) ? html`<span class="online" title="Connected"></span>` : nothing}
          <span class="actions">
            <wa-button size="small" appearance="plain" title="New query" @click=${(e: Event) => this.openQuery(e, c.id, c.database)}>
              <wa-icon name="file-circle-plus" label="New query"></wa-icon>
            </wa-button>
            <wa-button size="small" appearance="plain" title="Refresh" @click=${(e: Event) => this.refresh(e, c.id)}>
              <wa-icon name="arrows-rotate" label="Refresh"></wa-icon>
            </wa-button>
            ${store.connected.has(c.id)
              ? html`<wa-button size="small" appearance="plain" title="Disconnect" @click=${(e: Event) => this.disconnect(e, c.id)}>
                  <wa-icon name="plug-circle-xmark" label="Disconnect"></wa-icon>
                </wa-button>`
              : nothing}
            <wa-button size="small" appearance="plain" title="Edit" @click=${(e: Event) => this.stop(e, () => emit(this, 'lm-edit-connection', { connectionId: c.id }))}>
              <wa-icon name="pen" label="Edit"></wa-icon>
            </wa-button>
            <wa-button size="small" appearance="plain" title="Delete" @click=${(e: Event) => this.stop(e, () => this.deleteConnection(c))}>
              <wa-icon name="trash" label="Delete"></wa-icon>
            </wa-button>
          </span>
        </div>
        ${dbs?.state === 'error' ? html`<wa-tree-item><span class="error">${dbs.message}</span></wa-tree-item>` : nothing}
        ${dbs?.state === 'ok' ? dbs.value.map((db) => this.renderDatabase(c, db)) : nothing}
      </wa-tree-item>
    `;
  }

  private renderDatabase(c: Connection, db: string) {
    const key = `${c.id}|${db}`;
    const schema = this.schemas.get(key);
    return html`
      <wa-tree-item ?lazy=${!schema} @wa-lazy-load=${(e: Event) => this.onLazy(e, () => this.loadSchema(c.id, db))}>
        <div class="node" @dblclick=${(e: Event) => this.openQuery(e, c.id, db)}>
          <wa-icon name="database"></wa-icon>
          <span class="text">${db}</span>
          <span class="actions">
            <wa-button size="small" appearance="plain" title="New query" @click=${(e: Event) => this.openQuery(e, c.id, db)}>
              <wa-icon name="file-circle-plus" label="New query"></wa-icon>
            </wa-button>
          </span>
        </div>
        ${schema?.state === 'error' ? html`<wa-tree-item><span class="error">${schema.message}</span></wa-tree-item>` : nothing}
        ${schema?.state === 'ok' ? this.renderFolders(c, db, schema.value) : nothing}
      </wa-tree-item>
    `;
  }

  private renderFolders(c: Connection, db: string, info: SchemaInfo) {
    const f = this.filter.trim().toLowerCase();
    const all = info.schemas.flatMap((s) => s.objects.map((o) => ({ schema: s.name, o })));
    const matches = f ? all.filter(({ schema, o }) => `${schema}.${o.name}`.toLowerCase().includes(f)) : all;

    return (['table', 'view'] as const).map((type) => {
      const items = matches.filter((x) => x.o.type === type);
      const key = `${c.id}|${db}|${type}`;
      const open = this.expanded.has(key) || !!f;
      return html`
        <wa-tree-item ?lazy=${!open && items.length > 0} ?expanded=${!!f && items.length > 0} @wa-lazy-load=${(e: Event) => this.onLazy(e, async () => this.expanded.add(key))}>
          <div class="node">
            <wa-icon name=${type === 'table' ? 'table' : 'eye'}></wa-icon>
            <span class="text">${type === 'table' ? 'Tables' : 'Views'}</span>
            <span class="meta">${items.length}</span>
          </div>
          ${open ? items.map(({ schema, o }) => this.renderObject(c, db, info, schema, o)) : nothing}
        </wa-tree-item>
      `;
    });
  }

  private renderObject(c: Connection, db: string, info: SchemaInfo, schema: string, o: SchemaObject) {
    const key = `${c.id}|${db}|${schema}.${o.name}`;
    const open = this.expanded.has(key);
    const d = dialectOf(c);
    const sql = d.selectTop(`${d.quote(schema)}.${d.quote(o.name)}`, 1000);
    const isTable = o.type === 'table';
    // Tables also fetch their details on first expand; views only have columns.
    const load = isTable
      ? async () => {
          this.expanded.add(key);
          this.expanded.add(`${key}|columns`);
          await this.loadDetails(key, c.id, db, schema, o.name);
        }
      : async () => void this.expanded.add(key);
    return html`
      <wa-tree-item ?lazy=${!open} @wa-lazy-load=${(e: Event) => this.onLazy(e, load)}>
        <div class="node" @dblclick=${(e: Event) => this.selectTop(e, c.id, db, sql)}>
          <span class="text" title="${schema}.${o.name}">${schema}.${o.name}</span>
          <span class="actions">
            <wa-button size="small" appearance="plain" title="Select top 1000" @click=${(e: Event) => this.selectTop(e, c.id, db, sql)}>
              <wa-icon name="play" label="Select top 1000"></wa-icon>
            </wa-button>
            <wa-button
              size="small"
              appearance="plain"
              title="Refresh columns, keys, indexes, …"
              ?disabled=${this.refreshing.has(key)}
              @click=${(e: Event) => this.stop(e, () => this.refreshObject(c.id, db, schema, o.name, key))}
            >
              <wa-icon name="arrows-rotate" label="Refresh" ?data-spin=${this.refreshing.has(key)}></wa-icon>
            </wa-button>
          </span>
        </div>
        ${!open ? nothing : isTable ? this.renderTableFolders(c, db, info, schema, o, key) : this.renderColumns(o)}
      </wa-tree-item>
    `;
  }

  private renderColumns(o: SchemaObject) {
    const fkColumns = new Set(o.foreignKeys.flatMap((fk) => fk.columns));
    return o.columns.map((col) => {
      const icon = col.isPrimaryKey ? 'key' : fkColumns.has(col.name) ? 'link' : 'minus';
      return html`
        <wa-tree-item>
          <div class="node">
            <wa-icon name=${icon} style="font-size:0.8em"></wa-icon>
            <span class="text">${col.name}</span>
            <span class="meta">${col.dataType}${col.nullable ? '' : ' not null'}</span>
          </div>
        </wa-tree-item>
      `;
    });
  }

  private renderTableFolders(c: Connection, db: string, info: SchemaInfo, schema: string, o: SchemaObject, key: string) {
    const details = this.details.get(key);
    const ok = details?.state === 'ok' ? details.value : null;
    const constraints = ok?.constraints ?? [];
    const keyConstraints = constraints.filter((k) => k.type === 'primary' || k.type === 'unique');
    const otherConstraints = constraints.filter((k) => !['primary', 'unique', 'foreign'].includes(k.type));
    const fkDdl = new Map(constraints.filter((k) => k.type === 'foreign').map((k) => [k.name, k.ddl]));
    const incoming = incomingKeys(info).get(`${schema}.${o.name}`) ?? [];
    const d = dialectOf(c);
    const table = `${d.quote(schema)}.${d.quote(o.name)}`;
    const cols = (names: string[]) => names.join(', ');

    // Every action opens SQL in a new tab; none runs it, except "open table" (a SELECT, like the table node).
    const write = (sql: string) => emit(this, 'lm-open-query', { connectionId: c.id, database: db, sql });
    const definition = (ddl: string): LeafAction => ({ icon: 'code', title: 'Show definition', run: () => write(ddl.endsWith('\n') ? ddl : ddl + '\n') });
    const drop = (title: string, sql: string): LeafAction => ({ icon: 'trash', title, run: () => write(sql) });
    const dropConstraint = (name: string) => drop('Drop (opens script)', `ALTER TABLE ${table} DROP CONSTRAINT ${d.quote(name)};\n`);
    const openTable = (s: string, t: string): LeafAction => ({
      icon: 'table',
      title: `Open ${s}.${t}`,
      run: () => emit(this, 'lm-open-query', { connectionId: c.id, database: db, sql: d.selectTop(`${d.quote(s)}.${d.quote(t)}`, 1000), run: true }),
    });

    return html`
      ${this.folder(`${key}|columns`, 'table-columns', 'Columns', o.columns.length, () => this.renderColumns(o))}
      ${details?.state === 'error' ? html`<wa-tree-item><span class="error">${details.message}</span></wa-tree-item>` : nothing}
      ${this.folder(`${key}|keys`, 'key', 'Keys', keyConstraints.length + o.foreignKeys.length, () => [
        ...keyConstraints.map((k) =>
          this.leaf(k.type === 'primary' ? 'key' : 'fingerprint', k.name, `(${cols(k.columns)})`, `${k.type === 'primary' ? 'Primary key' : 'Unique'} (${cols(k.columns)})`, [
            definition(k.ddl),
            dropConstraint(k.name),
          ]),
        ),
        ...o.foreignKeys.map((fk) => {
          const ddl = fkDdl.get(fk.name);
          return this.leaf(
            'link',
            fk.name,
            `→ ${fk.refSchema}.${fk.refTable}`,
            `(${cols(fk.columns)}) → ${fk.refSchema}.${fk.refTable} (${cols(fk.refColumns)})`,
            [...(ddl ? [definition(ddl)] : []), openTable(fk.refSchema, fk.refTable), dropConstraint(fk.name)],
          );
        }),
      ])}
      ${this.folder(`${key}|refby`, 'arrow-right-to-bracket', 'Referenced by', incoming.length, () =>
        // Each row stands for the referencing table, so it acts like a table node.
        incoming.map(({ schema: s, table: t, fk }) =>
          this.leaf('link', `${s}.${t}`, `(${cols(fk.columns)})`, `${fk.name}: ${s}.${t} (${cols(fk.columns)}) → (${cols(fk.refColumns)})`, [openTable(s, t)]),
        ),
      )}
      ${this.folder(`${key}|constraints`, 'circle-check', 'Constraints', ok ? otherConstraints.length : null, () =>
        otherConstraints.map((k) =>
          this.leaf('circle-check', k.name, k.columns.length ? `(${cols(k.columns)})` : k.type, k.definition ?? k.type, [definition(k.ddl), dropConstraint(k.name)]),
        ),
      )}
      ${this.folder(`${key}|indexes`, 'list', 'Indexes', ok ? ok.indexes.length : null, () =>
        ok!.indexes.map((ix) =>
          this.leaf(ix.isPrimaryKey ? 'key' : 'list', ix.name, `${ix.isUnique ? 'unique ' : ''}${ix.kind}`, `${ix.isUnique ? 'Unique ' : ''}${ix.kind} (${cols(ix.columns)})`, [
            definition(ix.ddl),
            // An index behind a constraint can only go with its constraint.
            ix.isConstraint ? dropConstraint(ix.name) : drop('Drop (opens script)', d.dropIndex(schema, table, ix.name)),
          ]),
        ),
      )}
      ${this.folder(`${key}|triggers`, 'bolt', 'Triggers', ok ? ok.triggers.length : null, () =>
        ok!.triggers.map((tr) => {
          const when = `${tr.timing} ${tr.events.join(', ')}`;
          const toggle = tr.enabled ? 'DISABLE' : 'ENABLE';
          return this.leaf('bolt', tr.name, tr.enabled ? when : `${when} (disabled)`, when, [
            definition(tr.ddl),
            {
              icon: tr.enabled ? 'toggle-on' : 'toggle-off',
              title: `${tr.enabled ? 'Disable' : 'Enable'} (opens script)`,
              run: () => write(`ALTER TABLE ${table} ${toggle} TRIGGER ${d.quote(tr.name)};\n`),
            },
            drop('Drop (opens script)', d.dropTrigger(schema, table, tr.name)),
          ]);
        }),
      )}
    `;
  }

  /**
   * Folder node with a count. Children render only once expanded (same lazy pattern as the type folders).
   * count null = details not loaded (failed); the folder then shows no count and no children.
   */
  private folder(key: string, icon: string, label: string, count: number | null, children: () => TemplateResult[]) {
    const open = this.expanded.has(key);
    const hasItems = !!count;
    return html`
      <wa-tree-item
        ?lazy=${!open && hasItems}
        ?expanded=${open && hasItems}
        ?data-open=${open && hasItems}
        @wa-lazy-load=${(e: Event) => this.onLazy(e, async () => this.expanded.add(key))}
      >
        <div class="node">
          <wa-icon name=${icon}></wa-icon>
          <span class="text">${label}</span>
          <span class="meta">${count ?? ''}</span>
        </div>
        ${open && hasItems ? children() : nothing}
      </wa-tree-item>
    `;
  }

  /** Leaf row. Actions show on hover; dblclick runs the first action (show definition, open table, ...). */
  private leaf(icon: string, text: string, meta: string, title: string, actions: LeafAction[] = []) {
    return html`
      <wa-tree-item>
        <div class="node" title=${`${text}\n${title}`} @dblclick=${actions[0] ? (e: Event) => this.stop(e, actions[0].run) : nothing}>
          <wa-icon name=${icon} style="font-size:0.8em"></wa-icon>
          <span class="text">${text}</span>
          <span class="meta">${meta}</span>
          ${actions.length
            ? html`<span class="actions">
                ${actions.map(
                  (a) => html`<wa-button size="small" appearance="plain" title=${a.title} @click=${(e: Event) => this.stop(e, a.run)}>
                    <wa-icon name=${a.icon} label=${a.title}></wa-icon>
                  </wa-button>`,
                )}
              </span>`
            : nothing}
        </div>
      </wa-tree-item>
    `;
  }

  // ---- Data loading ------------------------------------------------------------

  /** Run a loader for a lazy node, then re-render so the node gets its children (which ends its loading state). */
  private async onLazy(e: Event, load: () => Promise<unknown>) {
    e.stopPropagation();
    // Read the target before awaiting: the DOM clears it after dispatch for targets inside a shadow root.
    const item = e.target as HTMLElement & { lazy: boolean; loading: boolean; expanded: boolean };
    await load();
    this.requestUpdate();
    await this.updateComplete;
    item.loading = false;
    item.lazy = false;
    item.expanded = true;
    // wa-tree-item forces expanded=false on children that connect under a collapsed parent,
    // so folders meant to start open (e.g. Columns) are opened here, once the parent is.
    for (const child of item.querySelectorAll<HTMLElement & { expanded: boolean }>(':scope > wa-tree-item[data-open]'))
      child.expanded = true;
  }

  private async loadDatabases(connectionId: string) {
    try {
      this.databases.set(connectionId, { state: 'ok', value: await api.databases(connectionId) });
    } catch (e) {
      this.databases.set(connectionId, { state: 'error', message: (e as Error).message });
    }
  }

  private async loadDetails(key: string, connectionId: string, db: string, schema: string, name: string) {
    try {
      this.details.set(key, { state: 'ok', value: await api.objectDetails(connectionId, db, schema, name) });
    } catch (e) {
      this.details.set(key, { state: 'error', message: (e as Error).message });
    }
  }

  private async loadSchema(connectionId: string, db: string) {
    try {
      this.schemas.set(`${connectionId}|${db}`, { state: 'ok', value: await store.schema(connectionId, db) });
    } catch (e) {
      this.schemas.set(`${connectionId}|${db}`, { state: 'error', message: (e as Error).message });
    }
  }

  /**
   * Refresh one table/view. Columns and FKs come from the database-wide schema, so that is reloaded
   * (one query; it also brings in FKs from other tables and updates editor autocomplete), plus this
   * table's details. The old data stays on screen until the new data is in, so nothing collapses.
   */
  private async refreshObject(connectionId: string, db: string, schema: string, name: string, key: string) {
    this.refreshing.add(key);
    this.requestUpdate();
    try {
      store.invalidateSchema(connectionId, db);
      const [info] = await Promise.all([
        store.schema(connectionId, db),
        this.details.has(key) ? this.loadDetails(key, connectionId, db, schema, name) : undefined,
      ]);
      this.schemas.set(`${connectionId}|${db}`, { state: 'ok', value: info });
    } catch (e) {
      // Keep the old tree; show the failure under the table.
      this.details.set(key, { state: 'error', message: (e as Error).message });
    } finally {
      this.refreshing.delete(key);
      this.requestUpdate();
    }
  }

  private refresh(e: Event, connectionId: string) {
    e.stopPropagation();
    this.forget(connectionId);
    store.invalidateSchema(connectionId);
  }

  /** Close the server sessions and collapse the connection: expanding it again reconnects. */
  private async disconnect(e: Event, connectionId: string) {
    e.stopPropagation();
    const item = (e.currentTarget as HTMLElement).closest('wa-tree-item') as (HTMLElement & { expanded: boolean }) | null;
    if (item) item.expanded = false;
    this.forget(connectionId);
    await store.disconnect(connectionId);
  }

  /** Drop everything loaded below a connection node. */
  private forget(connectionId: string) {
    this.databases.delete(connectionId);
    for (const map of [this.schemas, this.details]) for (const k of [...map.keys()]) if (k.startsWith(connectionId)) map.delete(k);
    for (const k of [...this.expanded]) if (k.startsWith(connectionId)) this.expanded.delete(k);
    this.requestUpdate();
  }

  // ---- Actions -------------------------------------------------------------------

  private stop(e: Event, fn: () => void) {
    e.stopPropagation();
    fn();
  }

  private openQuery(e: Event, connectionId: string, database: string | null) {
    e.stopPropagation();
    emit(this, 'lm-open-query', { connectionId, database });
  }

  private selectTop(e: Event, connectionId: string, database: string, sql: string) {
    e.stopPropagation();
    emit(this, 'lm-open-query', { connectionId, database, sql, run: true });
  }

  private deleteConnection(c: Connection) {
    return confirmAction({
      label: 'Delete connection',
      message: `Delete the connection "${c.name}"?`,
      action: async () => {
        await api.deleteConnection(c.id);
        this.databases.delete(c.id);
        await store.loadConnections();
      },
    });
  }
}

customElements.define('lm-connection-tree', LmConnectionTree);

declare global {
  interface HTMLElementTagNameMap {
    'lm-connection-tree': LmConnectionTree;
  }
}
