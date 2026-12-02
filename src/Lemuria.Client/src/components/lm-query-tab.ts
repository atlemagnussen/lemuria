import { LitElement, css, html, nothing, type PropertyValues } from 'lit';
import { api, ApiError, type QueryResponse } from '../api.js';
import { store, StoreController, type SchemaInvalidated } from '../store.js';
import type { LmSqlEditor, RunDetail } from './lm-sql-editor.js';
import './lm-sql-editor.js';
import './lm-results.js';

export interface QueryTabModel {
  id: string;
  connectionId: string | null;
  database: string | null;
  sql: string;
  /**
   * Production connections are read-only unless this is on. Per tab, off when the tab's connection changes,
   * and never saved, so a reload is read-only again.
   */
  allowWrites?: boolean;
  /** Run once the editor is ready (used by "Select top 1000"). */
  runOnOpen?: boolean;
}

/** One query document: toolbar (connection + database + run), editor on top, results below. */
export class LmQueryTab extends LitElement {
  static properties = {
    model: { attribute: false },
    databases: { state: true },
    running: { state: true },
    response: { state: true },
    failure: { state: true },
    notice: { state: true },
  };

  declare model: QueryTabModel;
  declare databases: string[];
  declare running: boolean;
  declare response: QueryResponse | null;
  declare failure: string | null;
  /** Short toolbar message that does not replace the results (e.g. a format error). */
  declare notice: string | null;
  private noticeTimer = 0;

  private abort?: AbortController;
  private schemaRequest = 0;

  constructor() {
    super();
    new StoreController(this);
    this.databases = [];
    this.running = false;
    this.response = null;
    this.failure = null;
    this.notice = null;
  }

  static styles = css`
    :host {
      display: flex;
      flex-direction: column;
      height: 100%;
      min-height: 0;
    }
    .toolbar {
      display: flex;
      align-items: center;
      gap: var(--wa-space-xs);
      padding: var(--wa-space-2xs) var(--wa-space-s);
      border-bottom: 1px solid var(--wa-color-surface-border);
      flex: none;
    }
    .toolbar.prod.writes {
      background: var(--wa-color-danger-fill-normal);
    }
    .toolbar.prod {
      background: var(--wa-color-danger-fill-quiet);
      box-shadow: inset 0 3px 0 var(--wa-color-danger-fill-loud);
    }
    .toolbar wa-select {
      width: 220px;
    }
    .toolbar .notice {
      font-size: var(--wa-font-size-s);
      color: var(--wa-color-danger-fill-loud);
      white-space: nowrap;
      overflow: hidden;
      text-overflow: ellipsis;
      min-width: 0;
    }
    .toolbar .hint {
      margin-left: auto;
      font-size: var(--wa-font-size-xs);
      color: var(--wa-color-text-quiet);
    }
    wa-split-panel {
      flex: 1;
      min-height: 0;
      --min: 80px;
      --max: calc(100% - 80px);
    }
    wa-split-panel::part(divider) {
      background: var(--wa-color-surface-border);
    }
    [slot] {
      min-height: 0;
      overflow: hidden;
    }
  `;

  private get editor() {
    return this.renderRoot.querySelector<LmSqlEditor>('lm-sql-editor')!;
  }

  render() {
    const m = this.model;
    const dbIndex = m.database ? this.databases.indexOf(m.database) : -1;
    const production = !!store.connection(m.connectionId)?.production;
    return html`
      <div class="toolbar ${production ? 'prod' : ''} ${production && m.allowWrites ? 'writes' : ''}">
        <wa-button size="small" variant="brand" ?loading=${this.running} ?disabled=${!m.connectionId} @click=${() => this.run(this.editor.getRunTarget())}>
          <wa-icon slot="start" name="play"></wa-icon>Run
        </wa-button>
        <wa-button size="small" appearance="outlined" ?disabled=${!this.running} @click=${this.cancel}>
          <wa-icon slot="start" name="stop"></wa-icon>Cancel
        </wa-button>
        <wa-button size="small" appearance="outlined" title="Format SQL (Shift+Alt+F)" @click=${() => this.editor.format()}>
          <wa-icon slot="start" name="align-left"></wa-icon>Format
        </wa-button>
        <wa-select
          size="small"
          placeholder="Connection"
          value=${m.connectionId ?? ''}
          @change=${(e: Event) => this.setConnection((e.target as HTMLSelectElement).value || null)}
        >
          ${store.connections.map((c) => html`<wa-option value=${c.id}>${c.group ? `${c.group} / ` : ''}${c.name}</wa-option>`)}
        </wa-select>
        <wa-select
          size="small"
          placeholder="Database"
          value=${dbIndex >= 0 ? String(dbIndex) : ''}
          ?disabled=${!m.connectionId}
          @change=${(e: Event) => this.setDatabase(this.databases[Number((e.target as HTMLSelectElement).value)] ?? null)}
        >
          ${this.databases.map((d, i) => html`<wa-option value=${String(i)}>${d}</wa-option>`)}
        </wa-select>
        ${production
          ? html`<wa-badge variant="danger">PRODUCTION</wa-badge>
              <wa-switch
                size="small"
                title="Production is read-only: queries that can change data or schema are blocked."
                ?checked=${!!m.allowWrites}
                @change=${(e: Event) => this.setAllowWrites((e.target as HTMLInputElement).checked)}
                >Allow writes</wa-switch
              >`
          : nothing}
        ${this.notice ? html`<span class="notice" title=${this.notice}>${this.notice}</span>` : nothing}
        <span class="hint">Ctrl+Enter / F5 to run · Ctrl+Space for suggestions · Shift+Alt+F to format</span>
      </div>
      <wa-split-panel orientation="vertical" position="45">
        <lm-sql-editor slot="start" .value=${m.sql} @lm-run=${(e: CustomEvent<RunDetail>) => this.run(e.detail)}
          @lm-format-error=${(e: CustomEvent<string>) => this.showNotice(e.detail)}
        ></lm-sql-editor>
        <lm-results slot="end" .response=${this.response} .running=${this.running} .failure=${this.failure}></lm-results>
      </wa-split-panel>
    `;
  }

  connectedCallback() {
    super.connectedCallback();
    store.addEventListener('schema-invalidated', this.onSchemaInvalidated);
  }

  disconnectedCallback() {
    super.disconnectedCallback();
    store.removeEventListener('schema-invalidated', this.onSchemaInvalidated);
  }

  /** Reload autocomplete when the tree refreshes this tab's database (a null database may be any of them). */
  private onSchemaInvalidated = (e: Event) => {
    const { connectionId, database } = (e as CustomEvent<SchemaInvalidated>).detail;
    const m = this.model;
    if (m.connectionId === connectionId && (database === undefined || m.database === null || m.database === database)) this.loadSchema();
  };

  firstUpdated() {
    this.loadDatabases();
    this.loadSchema();
    if (this.model.runOnOpen) {
      this.model.runOnOpen = false;
      requestAnimationFrame(() => this.run(this.editor.getRunTarget()));
    }
  }

  updated(changed: PropertyValues<this>) {
    if (changed.has('model') && changed.get('model')) {
      this.loadDatabases();
      this.loadSchema();
    }
  }

  focusEditor() {
    this.editor?.focus();
  }

  private changed() {
    this.model.sql = this.editor.value;
    this.dispatchEvent(new CustomEvent('lm-tab-change', { bubbles: true, composed: true }));
    this.requestUpdate();
  }

  private setConnection(id: string | null) {
    if (id === this.model.connectionId) return;
    this.model.connectionId = id;
    this.model.database = store.connection(id)?.database ?? null;
    this.model.allowWrites = false;
    this.databases = [];
    this.changed();
    this.loadDatabases();
    this.loadSchema();
  }

  private setAllowWrites(on: boolean) {
    this.model.allowWrites = on;
    this.changed();
  }

  private setDatabase(db: string | null) {
    if (db === this.model.database) return;
    this.model.database = db;
    this.changed();
    this.loadSchema();
  }

  private async loadDatabases() {
    const id = this.model.connectionId;
    if (!id) return;
    try {
      const dbs = await api.databases(id);
      if (id !== this.model.connectionId) return;
      this.databases = dbs;
      if (!this.model.database) {
        this.model.database = store.connection(id)?.database ?? null;
        this.changed();
      }
    } catch {
      this.databases = [];
    }
  }

  private async loadSchema() {
    const { connectionId, database } = this.model;
    const req = ++this.schemaRequest;
    await this.updateComplete;
    if (!connectionId) {
      this.editor.setSchema('sqlserver', null);
      return;
    }
    const provider = store.connection(connectionId)?.provider ?? 'sqlserver';
    try {
      const schema = await store.schema(connectionId, database);
      if (req === this.schemaRequest) this.editor.setSchema(provider, schema);
    } catch {
      if (req === this.schemaRequest) this.editor.setSchema(provider, null);
    }
  }

  private async run(target: RunDetail) {
    const { connectionId, database } = this.model;
    if (!connectionId || this.running || !target.sql.trim()) return;
    this.model.sql = this.editor.value;

    this.abort = new AbortController();
    this.running = true;
    this.failure = null;
    this.response = null;
    try {
      const res = await api.query(connectionId, database, target.sql, !!this.model.allowWrites, this.abort.signal);
      this.response = res;
      if (res.error?.line) this.editor.markError(target.startLine + res.error.line - 1);
    } catch (e) {
      if ((e as Error).name === 'AbortError') this.failure = 'Query cancelled.';
      else this.failure = e instanceof ApiError ? e.message : String(e);
    } finally {
      this.running = false;
      this.abort = undefined;
    }
  }

  private cancel = () => this.abort?.abort();

  private showNotice(message: string) {
    this.notice = message;
    clearTimeout(this.noticeTimer);
    this.noticeTimer = window.setTimeout(() => (this.notice = null), 8000);
  }
}

customElements.define('lm-query-tab', LmQueryTab);

declare global {
  interface HTMLElementTagNameMap {
    'lm-query-tab': LmQueryTab;
  }
}
