import { html, nothing, render } from 'lit';

export interface ConfirmOptions {
  label: string;
  message: string;
  confirmText?: string;
  /** Runs when the user confirms. The dialog stays open with a spinner until it ends, and shows the error if it fails. */
  action: () => Promise<void>;
}

/**
 * Ask the user to confirm an action, in a wa-dialog (the native confirm() is silently blocked in some
 * browsers and webviews). Resolves true when the action ran, false when the user cancelled.
 */
export function confirmAction({ label, message, confirmText = 'Delete', action }: ConfirmOptions): Promise<boolean> {
  const host = document.createElement('div');
  document.body.append(host);

  return new Promise<boolean>((resolve) => {
    let busy = false;
    let error: string | null = null;
    let done = false;

    const close = (ok: boolean) => {
      done = ok;
      host.querySelector('wa-dialog')!.open = false;
    };

    const confirm = async () => {
      if (busy) return;
      busy = true;
      error = null;
      draw();
      try {
        await action();
        close(true);
      } catch (e) {
        error = e instanceof Error ? e.message : String(e);
      } finally {
        busy = false;
        draw();
      }
    };

    const afterHide = (e: Event) => {
      if (e.target !== e.currentTarget) return;
      render(nothing, host);
      host.remove();
      resolve(done);
    };

    const draw = () =>
      render(
        html`
          <wa-dialog label=${label} open @wa-after-hide=${afterHide} style="--width: 26rem">
            <div>${message}</div>
            ${error ? html`<wa-callout variant="danger" style="margin-top: var(--wa-space-m)">${error}</wa-callout>` : nothing}
            <div slot="footer" style="display: flex; gap: var(--wa-space-s); justify-content: flex-end; width: 100%">
              <wa-button appearance="plain" @click=${() => close(false)}>Cancel</wa-button>
              <wa-button variant="danger" ?loading=${busy} @click=${confirm} autofocus>${confirmText}</wa-button>
            </div>
          </wa-dialog>
        `,
        host,
      );

    draw();
  });
}
