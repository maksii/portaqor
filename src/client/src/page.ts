import { now, since, times } from './time.ts';

export interface PageHooks {
  /** Input after a time without any that was long enough to stop renewing. */
  active(): void;
  /** The tab has been hidden for a while. */
  hidden(): void;
  /** The tab is visible again, or the network is back. */
  returned(): void;
}

const inputs = ['pointerdown', 'pointermove', 'touchstart', 'keydown', 'wheel'] as const;

/** Watches whether the user is there: input and visibility of the tab. */
export class PageWatch {
  readonly #hooks: PageHooks;
  readonly #listening = new AbortController();
  #input = now();
  #timer: ReturnType<typeof setTimeout> | undefined;
  /** True after the tab has been hidden for a while. */
  hidden = false;

  constructor(hooks: PageHooks) {
    this.#hooks = hooks;
    const { signal } = this.#listening;
    for (const name of inputs) {
      addEventListener(name, () => this.#touch(), { capture: true, passive: true, signal });
    }
    addEventListener('online', () => this.#hooks.returned(), { signal });
    document.addEventListener('visibilitychange', () => this.#visibility(), { signal });
    if (document.visibilityState === 'hidden') {
      this.#visibility();
    }
  }

  get idle(): boolean {
    return since(this.#input) >= times.idle;
  }

  close(): void {
    this.#listening.abort();
    clearTimeout(this.#timer);
  }

  #touch(): void {
    const wasIdle = this.idle;
    this.#input = now();
    if (wasIdle) {
      this.#hooks.active();
    }
  }

  #visibility(): void {
    clearTimeout(this.#timer);
    if (document.visibilityState === 'hidden') {
      this.#timer = setTimeout(() => {
        this.hidden = true;
        this.#hooks.hidden();
      }, times.hidden);
    } else {
      this.hidden = false;
      // Only the user can bring a tab to the front.
      this.#touch();
      this.#hooks.returned();
    }
  }
}
