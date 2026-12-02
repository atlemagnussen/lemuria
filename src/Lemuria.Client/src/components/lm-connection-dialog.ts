import { LitElement, css, html, nothing } from 'lit';
import { api, ApiError, type AuthType, type Connection, type ConnectionInput } from '../api.js';
import { store } from '../store.js';

type TestState = { kind: 'idle' } | { kind: 'testing' } | { kind: 'ok'; version?: string } | { kind: 'error'; message: string };

const blank = (): ConnectionInput => ({
  id: null,
  name: '',
  group: null,
  production: false,
  provider: 'sqlserver',
  host: 'localhost',
  port: null,
  database: null,
  authType: 'sql',
  username: '',
  password: '',
  encrypt: true,
  trustServerCertificate: false,
});

const authLabels: Record<AuthType, string> = {
  sql: 'SQL login',
  entra: 'Microsoft Entra ID (user account)',
  'entra-sp': 'Microsoft Entra ID (service principal)',
};

/** Labels for the username and password fields per auth type; no password label = no password field. */
const authFields: Record<AuthType, { username: string; password?: string }> = {
  sql: { username: 'Username', password: 'Password' },
  entra: { username: 'Account' },
  'entra-sp': { username: 'Application (client) ID', password: 'Client secret' },
};

/** Group select values. Real groups get a prefix, so no group name can clash with the two special values. */
const NO_GROUP = 'none';
const NEW_GROUP = 'new';
const groupValue = (g: string) => `g:${g}`;

const defaultPorts: Record<string, string> = { sqlserver: '1433', postgres: '5432' };

/** Create / edit a connection. Open with `edit(connection | null)`. */
export class LmConnectionDialog extends LitElement {
  static properties = {
    open: { state: true },
    form: { state: true },
    existing: { state: true },
    test: { state: true },
    saving: { state: true },
    error: { state: true },
    newGroup: { state: true },
  };

  declare open: boolean;
  declare form: ConnectionInput;
  declare existing: Connection | null;
  declare test: TestState;
  declare saving: boolean;
  declare error: string | null;
  /** True while the user types a new group name instead of picking one. */
  declare newGroup: boolean;

  constructor() {
    super();
    this.open = false;
    this.form = blank();
    this.existing = null;
    this.test = { kind: 'idle' };
    this.saving = false;
    this.error = null;
    this.newGroup = false;
  }

  static styles = css`
    form {
      display: grid;
      grid-template-columns: 1fr 120px;
      gap: var(--wa-space-m);
    }
    .full {
      grid-column: 1 / -1;
    }
    .hint {
      font-size: var(--wa-font-size-s);
      color: var(--wa-color-text-quiet);
    }
    .checks {
      display: flex;
      gap: var(--wa-space-l);
    }
    .test {
      font-size: var(--wa-font-size-s);
    }
    .test.ok {
      color: var(--wa-color-success-fill-loud, green);
    }
    .test.error {
      color: var(--wa-color-danger-fill-loud);
    }
    .footer {
      display: flex;
      gap: var(--wa-space-s);
      width: 100%;
      align-items: center;
    }
    .footer .spacer {
      flex: 1;
    }
  `;

  edit(connection: Connection | null) {
    this.existing = connection;
    this.form = connection ? { ...connection, password: null } : blank();
    this.test = { kind: 'idle' };
    this.error = null;
    this.newGroup = false;
    this.open = true;
  }

  render() {
    const f = this.form;
    const fields = authFields[f.authType];
    const isEdit = !!this.existing;
    return html`
      <wa-dialog label=${isEdit ? `Edit connection` : 'New connection'} ?open=${this.open} @wa-after-hide=${this.onHide} style="--width: 34rem">
        <form id="form" @submit=${this.save} @input=${() => (this.test = { kind: 'idle' })}>
          <wa-input class="full" label="Name" required .value=${f.name} @input=${this.bind('name')} autofocus></wa-input>
          ${this.renderGroup()}
          <wa-checkbox class="full" ?checked=${f.production} hint="Marks the connection and its query tabs in red." @change=${this.bindCheck('production')}
            >Production</wa-checkbox
          >
          <wa-select class="full" label="Type" .value=${f.provider} @change=${this.setProvider}>
            <wa-option value="sqlserver">SQL Server</wa-option>
            <wa-option value="postgres">PostgreSQL</wa-option>
          </wa-select>
          <wa-input label="Host" required .value=${f.host} @input=${this.bind('host')}></wa-input>
          <wa-input label="Port" type="number" placeholder=${defaultPorts[f.provider] ?? ''} .value=${f.port?.toString() ?? ''} @input=${this.bindPort}></wa-input>
          <wa-input
            class="full"
            label="Default database"
            placeholder=${f.provider === 'postgres' ? 'postgres' : '(server default)'}
            .value=${f.database ?? ''}
            @input=${this.bind('database')}
          ></wa-input>
          ${f.provider === 'sqlserver'
            ? html`<wa-select class="full" label="Authentication" .value=${f.authType} @change=${this.setAuthType}>
                ${Object.entries(authLabels).map(([value, label]) => html`<wa-option value=${value}>${label}</wa-option>`)}
              </wa-select>`
            : nothing}
          <wa-input
            class="full"
            label=${fields.username}
            placeholder=${f.authType === 'entra' ? 'name@company.com' : ''}
            required
            autocomplete="off"
            .value=${f.username ?? ''}
            @input=${this.bind('username')}
          ></wa-input>
          ${fields.password
            ? html`<wa-input
                class="full"
                label=${fields.password}
                type="password"
                password-toggle
                autocomplete="new-password"
                placeholder=${isEdit && this.existing?.hasPassword && this.existing.authType === f.authType ? '(unchanged)' : ''}
                .value=${f.password ?? ''}
                @input=${(e: Event) => (this.form = { ...this.form, password: (e.target as HTMLInputElement).value })}
              ></wa-input>`
            : nothing}
          ${f.authType === 'entra'
            ? html`<div class="full hint">You sign in to Microsoft with a device code the first time Lemuria connects. The sign-in is kept until it expires.</div>`
            : nothing}
          <div class="full checks">
            <wa-checkbox ?checked=${f.encrypt} @change=${this.bindCheck('encrypt')}>Encrypt</wa-checkbox>
            <wa-checkbox ?checked=${f.trustServerCertificate} @change=${this.bindCheck('trustServerCertificate')}>Trust server certificate</wa-checkbox>
          </div>
          ${this.error ? html`<wa-callout class="full" variant="danger">${this.error}</wa-callout>` : nothing}
        </form>
        <div slot="footer" class="footer">
          <wa-button appearance="outlined" ?loading=${this.test.kind === 'testing'} @click=${this.runTest}>Test</wa-button>
          ${this.renderTest()}
          <span class="spacer"></span>
          <wa-button appearance="plain" @click=${() => (this.open = false)}>Cancel</wa-button>
          <wa-button variant="brand" ?loading=${this.saving} @click=${this.save}>Save</wa-button>
        </div>
      </wa-dialog>
    `;
  }

  /** Pick an existing group, or "New group…" to type a name. A group exists while a connection uses it. */
  private renderGroup() {
    const groups = [...new Set(store.connections.map((c) => c.group).filter((g): g is string => !!g))].sort((a, b) => a.localeCompare(b));
    if (this.newGroup)
      return html`<wa-input
        class="full"
        label="Group"
        placeholder="e.g. Dev, Prod"
        hint="Connections with the same group show in one folder."
        with-clear
        .value=${this.form.group ?? ''}
        @input=${this.bind('group')}
        @wa-clear=${() => (this.newGroup = false)}
      ></wa-input>`;
    return html`<wa-select class="full" label="Group" .value=${this.form.group ? groupValue(this.form.group) : NO_GROUP} @change=${this.setGroup}>
      <wa-option value=${NO_GROUP}>(No group)</wa-option>
      ${groups.map((g) => html`<wa-option value=${groupValue(g)}>${g}</wa-option>`)}
      <wa-divider></wa-divider>
      <wa-option value=${NEW_GROUP}>New group…</wa-option>
    </wa-select>`;
  }

  private setGroup = (e: Event) => {
    const value = (e.target as HTMLSelectElement).value;
    if (value === NEW_GROUP) {
      this.newGroup = true;
      this.form = { ...this.form, group: null };
      this.updateComplete.then(() => this.shadowRoot?.querySelector<HTMLElement>('wa-input[label="Group"]')?.focus());
    } else this.form = { ...this.form, group: value === NO_GROUP ? null : value.slice(2) };
  };

  private renderTest() {
    switch (this.test.kind) {
      case 'ok':
        return html`<span class="test ok">✓ Connected${this.test.version ? ` (v${this.test.version})` : ''}</span>`;
      case 'error':
        return html`<span class="test error" title=${this.test.message}>✗ ${truncate(this.test.message, 60)}</span>`;
      default:
        return nothing;
    }
  }

  private bind = (key: keyof ConnectionInput) => (e: Event) => {
    const value = (e.target as HTMLInputElement).value;
    this.form = { ...this.form, [key]: (key === 'database' || key === 'group') && !value ? null : value };
  };

  private setProvider = (e: Event) => {
    const provider = (e.target as HTMLSelectElement).value;
    if (provider === this.form.provider) return;
    // Local Postgres servers often have no TLS, so a new Postgres connection starts with Encrypt off
    // (TLS is still used when the server offers it). Edits keep whatever the user chose.
    const encrypt = this.existing ? this.form.encrypt : provider === 'sqlserver';
    // Entra ID is SQL Server only.
    const authType = provider === 'sqlserver' ? this.form.authType : 'sql';
    this.form = { ...this.form, provider, encrypt, authType };
    this.test = { kind: 'idle' };
  };

  private setAuthType = (e: Event) => {
    const authType = (e.target as HTMLSelectElement).value as AuthType;
    if (authType === this.form.authType) return;
    // A secret means something else per type, so never reuse the stored one across types.
    this.form = { ...this.form, authType, password: authFields[authType].password ? '' : null };
    this.test = { kind: 'idle' };
  };

  private bindCheck = (key: 'encrypt' | 'trustServerCertificate' | 'production') => (e: Event) => {
    this.form = { ...this.form, [key]: (e.target as HTMLInputElement).checked };
  };

  private bindPort = (e: Event) => {
    const v = (e.target as HTMLInputElement).value;
    this.form = { ...this.form, port: v ? Number(v) : null };
  };

  private input(): ConnectionInput {
    return { ...this.form, id: this.existing?.id ?? null };
  }

  private runTest = async () => {
    this.test = { kind: 'testing' };
    try {
      const res = await api.testConnection(this.input());
      this.test = res.ok ? { kind: 'ok', version: res.serverVersion } : { kind: 'error', message: res.error ?? 'Failed' };
    } catch (e) {
      this.test = { kind: 'error', message: errorText(e) };
    }
  };

  private save = async (e: Event) => {
    e.preventDefault();
    if (this.saving) return;
    this.saving = true;
    this.error = null;
    try {
      const input = this.input();
      const saved = this.existing ? await api.updateConnection(this.existing.id, input) : await api.createConnection(input);
      await store.loadConnections();
      store.invalidateSchema(saved.id);
      this.dispatchEvent(new CustomEvent('lm-connection-saved', { detail: saved, bubbles: true, composed: true }));
      this.open = false;
    } catch (err) {
      this.error = errorText(err);
    } finally {
      this.saving = false;
    }
  };

  private onHide = (e: Event) => {
    // wa-after-hide bubbles from nested components (e.g. select menus) — only react to the dialog itself.
    if (e.target === e.currentTarget) this.open = false;
  };
}

function errorText(e: unknown) {
  if (e instanceof ApiError && e.details && typeof e.details === 'object' && 'errors' in e.details) {
    return Object.values(e.details.errors as Record<string, string[]>).flat().join(' ');
  }
  return e instanceof Error ? e.message : String(e);
}

function truncate(s: string, n: number) {
  return s.length > n ? s.slice(0, n) + '…' : s;
}

customElements.define('lm-connection-dialog', LmConnectionDialog);

declare global {
  interface HTMLElementTagNameMap {
    'lm-connection-dialog': LmConnectionDialog;
  }
}
