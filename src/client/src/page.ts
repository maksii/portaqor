import { now, since, times, type Moment } from './time.ts';

export interface PageHooks {
  /** Input after a time without any that was long enough to stop renewing. */
  active(): void;
  /** `hidden` has a new value. */
  hidden(): void;
  /** Revalidate the session and refresh subscriptions after an extended absence. */
  returned(stale: boolean): void;
}

const inputs = ['pointerdown', 'pointermove', 'touchstart', 'keydown', 'wheel'] as const;

/** Watches input, tab visibility, suspension and restores from the browser's back-forward cache. */
export class PageWatch {
  readonly #hooks: PageHooks;
  readonly #listening = new AbortController();
  readonly #input = now();
  #background: Moment | undefined;
  #timer: ReturnType<typeof setTimeout> | undefined;
  #cached = false;
  #frozen = false;
  /** 1 after a long absence. 2 when the browser has suspended the page, so no connection can live on. */
  hidden = 0;

  constructor(hooks: PageHooks) {
    this.#hooks = hooks;
    const { signal } = this.#listening;
    const touch = () => this.#touch();
    for (const name of inputs) addEventListener(name, touch, { capture: true, passive: true, signal });
    addEventListener('focus', touch, { signal });
    addEventListener('online', () => { if (!this.hidden && !this.#background) this.#hooks.returned(false); }, { signal });
    addEventListener('pagehide', () => {
      this.#cached = true;
      this.#pause(2);
    }, { signal });
    addEventListener('pageshow', event => {
      if (!event.persisted) return;
      this.#cached = this.#frozen = false;
      this.#visibility(true);
    }, { signal });
    document.addEventListener('freeze', () => {
      this.#frozen = true;
      this.#pause(2);
    }, { signal });
    document.addEventListener('resume', () => {
      // The persisted pageshow may already have restored this same frozen page.
      if (!this.#frozen) return;
      this.#frozen = false;
      this.#visibility(true);
    }, { signal });
    document.addEventListener('visibilitychange', () => this.#visibility(), { signal });
    // Opened in the background, restored with the window or prerendered: nobody has seen this page yet.
    if (document.visibilityState === 'hidden') {
      this.#background = now();
      this.hidden = 1;
    }
  }

  get idle(): boolean {
    return since(this.#input) >= times.idle;
  }

  close(): void {
    this.#listening.abort();
    clearTimeout(this.#timer);
  }

  #touch(returning = false, stale = false): void {
    if (this.hidden || this.#background) return;
    // The pointer can move hundreds of times a second. Update two numbers in place, without a timer or allocation.
    const steady = performance.now(), wall = Date.now();
    const elapsed = Math.max(steady - this.#input.steady, wall - this.#input.wall);
    this.#input.steady = steady;
    this.#input.wall = wall;
    const idle = elapsed >= times.idle;
    // Some devices sleep without ever hiding the tab. Check the session before an active handler can make calls.
    if (returning || idle || elapsed >= times.silence) this.#hooks.returned(stale || idle);
    if (idle) this.#hooks.active();
  }

  #pause(hidden: number): void {
    clearTimeout(this.#timer);
    if (this.hidden >= hidden) return;
    this.hidden = hidden;
    this.#hooks.hidden();
  }

  #visibility(restored = false): void {
    if (this.#cached || this.#frozen) return;
    if (document.visibilityState === 'hidden') {
      if (!this.#background) {
        this.#background = now();
        if (!this.hidden) this.#timer = setTimeout(() => this.#pause(1), times.hidden);
      }
      return;
    }
    clearTimeout(this.#timer);
    // A throttled or frozen tab can return before its hidden timer runs.
    const stale = restored || !!this.hidden || (this.#background !== undefined && since(this.#background) >= times.hidden);
    this.#background = undefined;
    this.hidden = 0;
    this.#touch(true, stale);
  }
}
