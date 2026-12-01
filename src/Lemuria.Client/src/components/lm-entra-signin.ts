import { LitElement, css, html, nothing } from 'lit';
import { api, setSignInHandler, type DeviceCodeFlow, type SignInRequest } from '../api.js';

const POLL_MS = 2000;

/**
 * Microsoft Entra ID sign-in with the device code flow. Mount once: it registers itself as the api
 * sign-in handler, so any API call that needs a sign-in opens this dialog and retries when it is done.
 */
export class LmEntraSignin extends LitElement {
  static properties = {
    open: { state: true },
    request: { state: true },
    flow: { state: true },
    error: { state: true },
    copied: { state: true },
  };

  declare open: boolean;
  declare request: SignInRequest | null;
  declare flow: DeviceCodeFlow | null;
  declare error: string | null;
  declare copied: boolean;

  private settle: { resolve: () => void; reject: (e: Error) => void } | null = null;
  private pollTimer = 0;

  constructor() {
    super();
    this.open = false;
    this.request = null;
    this.flow = null;
    this.error = null;
    this.copied = false;
  }

  static styles = css`
    .body {
      display: grid;
      gap: var(--wa-space-m);
    }
    .code {
      display: flex;
      align-items: center;
      justify-content: center;
      gap: var(--wa-space-s);
      font-family: var(--wa-font-family-code);
      font-size: var(--wa-font-size-2xl);
      font-weight: 600;
      letter-spacing: 0.1em;
      padding: var(--wa-space-m);
      border-radius: var(--wa-border-radius-m);
      background: var(--wa-color-surface-lowered);
      user-select: all;
    }
    .waiting {
      display: flex;
      align-items: center;
      gap: var(--wa-space-xs);
      color: var(--wa-color-text-quiet);
      font-size: var(--wa-font-size-s);
    }
    .footer {
      display: flex;
      gap: var(--wa-space-s);
      justify-content: flex-end;
      width: 100%;
    }
  `;

  connectedCallback() {
    super.connectedCallback();
    setSignInHandler((req) => this.signIn(req));
  }

  disconnectedCallback() {
    super.disconnectedCallback();
    clearTimeout(this.pollTimer);
  }

  /** Show the dialog and run one device code flow. Resolves when signed in, rejects on cancel or error. */
  signIn(req: SignInRequest): Promise<void> {
    this.request = req;
    this.flow = null;
    this.error = null;
    this.copied = false;
    this.open = true;
    const done = new Promise<void>((resolve, reject) => (this.settle = { resolve, reject }));
    this.start();
    return done;
  }

  render() {
    const f = this.flow;
    return html`
      <wa-dialog label="Sign in to Microsoft Entra ID" ?open=${this.open} @wa-after-hide=${this.onHide} style="--width: 28rem">
        <div class="body">
          <div>The connection uses <strong>${this.request?.username}</strong>. Sign in as this account to continue.</div>
          ${f?.userCode
            ? html`
                <div>
                  1. Open
                  <a href=${f.verificationUri ?? 'https://microsoft.com/devicelogin'} target="_blank" rel="noopener">${f.verificationUri}</a><br />
                  2. Enter this code:
                </div>
                <div class="code">
                  ${f.userCode}
                  <wa-button size="small" appearance="plain" title="Copy code" @click=${this.copy}>
                    <wa-icon name=${this.copied ? 'check' : 'copy'} label="Copy code"></wa-icon>
                  </wa-button>
                </div>
              `
            : nothing}
          ${this.error
            ? html`<wa-callout variant="danger">${this.error}</wa-callout>`
            : html`<div class="waiting"><wa-spinner></wa-spinner> ${f?.userCode ? 'Waiting for you to sign in…' : 'Getting a code from Microsoft…'}</div>`}
        </div>
        <div slot="footer" class="footer">
          ${this.error ? html`<wa-button appearance="outlined" @click=${this.start}>Try again</wa-button>` : nothing}
          <wa-button appearance="plain" @click=${() => (this.open = false)}>Cancel</wa-button>
        </div>
      </wa-dialog>
    `;
  }

  private start = async () => {
    clearTimeout(this.pollTimer);
    this.error = null;
    this.flow = null;
    try {
      this.flow = await api.startDeviceCode(this.request!);
      this.check(this.flow);
    } catch (e) {
      this.error = e instanceof Error ? e.message : String(e);
    }
  };

  private poll = async () => {
    const id = this.flow?.id;
    if (!id || !this.open) return;
    try {
      this.check(await api.deviceCode(id));
    } catch (e) {
      this.error = e instanceof Error ? e.message : String(e);
    }
  };

  private check(flow: DeviceCodeFlow) {
    this.flow = flow;
    switch (flow.state) {
      case 'pending':
        this.pollTimer = window.setTimeout(this.poll, POLL_MS);
        break;
      case 'done':
        this.settle?.resolve();
        this.settle = null;
        this.open = false;
        break;
      default:
        this.error = flow.error ?? 'The sign-in was cancelled or expired.';
    }
  }

  private copy = async () => {
    await navigator.clipboard.writeText(this.flow?.userCode ?? '');
    this.copied = true;
  };

  private onHide = (e: Event) => {
    if (e.target !== e.currentTarget) return;
    this.open = false;
    clearTimeout(this.pollTimer);
    if (this.flow?.state === 'pending') api.cancelDeviceCode(this.flow.id).catch(() => {});
    this.settle?.reject(new Error('Sign-in cancelled.'));
    this.settle = null;
  };
}

customElements.define('lm-entra-signin', LmEntraSignin);

declare global {
  interface HTMLElementTagNameMap {
    'lm-entra-signin': LmEntraSignin;
  }
}
