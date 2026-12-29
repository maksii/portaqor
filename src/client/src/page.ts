import type { ClientOptions } from './types.ts';
import { createController, now, seconds, since, times, touch, type Moment } from './time.ts';

export interface PageHooks {
  /** Input after a time without any that was long enough to stop renewing. */
  active(): void;
  /** `hidden` has a new value. */
  hidden(): void;
  /** Revalidate the session and refresh subscriptions after an extended absence. */
  returned(stale: boolean): void;
}

const inputs = ['pointerdown', 'pointermove', 'touchstart', 'keydown', 'input', 'wheel'] as const;

/** False in Node and in workers. Without a page nobody is away, and there are no tabs to talk to. */
export function hasPage(): boolean {
  return typeof document !== 'undefined';
}

/** Watches input, tab visibility, suspension and restores from the browser's back-forward cache. */
export class PageWatch {
  readonly #hooks: PageHooks;
  readonly #listening = createController();
  readonly #input = now();
  readonly #idleAfter: number | undefined;
  readonly #hiddenAfter: number | undefined;
  readonly #hiddenLevel: number;
  #background: Moment | undefined;
  #timer: ReturnType<typeof setTimeout> | undefined;
  #cached = false;
  #frozen = false;
  /** 1 keeps counted scopes connected while hidden. 2 pauses even counted scopes, including on browser suspension. */
  hidden = 0;

  constructor(hooks: PageHooks, { idleAfter, hiddenAfter, frameInput = true, keepPresenceWhenHidden = hiddenAfter !== 0 }: ClientOptions) {
    this.#hooks = hooks;
    this.#idleAfter = seconds(idleAfter);
    this.#hiddenAfter = seconds(hiddenAfter, 0);
    this.#hiddenLevel = keepPresenceWhenHidden ? 1 : 2;
    if (!hasPage()) return;
    const { signal } = this.#listening;
    const active = () => this.#touch();
    const options = { capture: true, passive: true, signal };
    // Dialogs on Power Pages are often frames, and their input does not reach this window. A frame that loads tells its document
    // so. One in a shadow root does not, but this window loses the focus to it. Listening twice is the same as once.
    const watch = (view: Window) => {
      try {
        for (const name of inputs) view.addEventListener(name, active, options);
        if (!frameInput) return;
        view.document.addEventListener('load', loaded, options);
        for (const child of Array.from(view)) watch(child);
      } catch {
        // A frame of another origin.
      }
    };
    // A picture, stylesheet or script should not revisit every frame. This works across same-origin realms.
    const loaded = ({ target }: Event) => {
      const child = (target as HTMLIFrameElement | null)?.contentWindow;
      if (child) watch(child);
    };
    const listening = { signal };
    const watchAll = () => watch(globalThis as unknown as Window);
    watchAll();
    if (frameInput) addEventListener('blur', watchAll, listening);
    addEventListener('focus', active, listening);
    addEventListener('online', () => { if (!this.hidden && !this.#background) this.#hooks.returned(false); }, listening);
    addEventListener('pagehide', () => {
      this.#cached = true;
      this.#pause(2);
    }, listening);
    addEventListener('pageshow', event => {
      if (!event.persisted) return;
      this.#cached = this.#frozen = false;
      this.#visibility(true);
    }, listening);
    document.addEventListener('freeze', () => {
      this.#frozen = true;
      this.#pause(2);
    }, listening);
    document.addEventListener('resume', () => {
      // The persisted pageshow may already have restored this same frozen page.
      if (!this.#frozen) return;
      this.#frozen = false;
      this.#visibility(true);
    }, listening);
    document.addEventListener('visibilitychange', () => this.#visibility(), listening);
    // Opened in the background, restored with the window or prerendered: nobody has seen this page yet.
    if (document.visibilityState === 'hidden') {
      this.#background = now();
      this.hidden = this.#hiddenLevel;
    }
  }

  get idle(): boolean {
    return hasPage() && since(this.#input) >= (this.#idleAfter ?? times.idle);
  }

  close(): void {
    this.#listening.abort();
    clearTimeout(this.#timer);
  }

  #touch(returning = false, stale = false): void {
    if (this.hidden || this.#background) return;
    const elapsed = touch(this.#input);
    const idle = elapsed >= (this.#idleAfter ?? times.idle);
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
        const delay = this.#hiddenAfter ?? times.hidden;
        if (!delay) this.#pause(this.#hiddenLevel);
        else if (!this.hidden) this.#timer = setTimeout(() => this.#pause(this.#hiddenLevel), delay);
      }
      return;
    }
    clearTimeout(this.#timer);
    // A throttled or frozen tab can return before its hidden timer runs.
    const stale = restored || !!this.hidden || (this.#background !== undefined && since(this.#background) >= (this.#hiddenAfter ?? times.hidden));
    this.#background = undefined;
    this.hidden = 0;
    this.#touch(true, stale);
  }
}
