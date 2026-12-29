import { invalid } from './errors.ts';

/** Every waiting time in milliseconds. Tests shorten them; pages cannot reach this object. */
export const times = {
  /** Total deadline for ordinary calls. */
  call: 60_000,
  slow: 5_000,
  tokenRequest: 15_000,
  /** A token with less time left than this is renewed before a call. */
  tokenForCall: 60_000,
  /** A stream lives up to 200 seconds, unless the server is set otherwise, and never longer than its token. */
  tokenForStream: 210_000,
  /** A token older than this is renewed when the user returns to the tab. */
  tokenOnReturn: 30_000,
  /** First delay before a lost call is repeated. It doubles each time. */
  retry: 1_000,
  /** First delay before the start of a saved job is looked up again. It doubles each time. */
  resume: 1_000,
  resumeMost: 30_000,
  /** Longest wait that a repeated call accepts from `Retry-After`. */
  retryAfter: 30_000,
  /** How long a call waits while the same request is still running. */
  inProgress: 120_000,
  /** How long the key of a call with an unknown end is used again for the same content. */
  keepKey: 600_000,
  /** Longest wait for `ready`, counted from the start of the request. */
  ready: 5_000,
  silence: 40_000,
  poll: 5_000,
  streamAgain: 300_000,
  reconnect: 5_000,
  reconnectMost: 30_000,
  /** The same after a healthy stream of a page that hears who comes and goes. */
  presence: 700,
  /** A stream that lived this long was healthy, so the next reconnect starts with a short delay. */
  healthy: 10_000,
  hidden: 30_000,
  /** A hidden tab renews details and visit-bound state halfway through the 30-second lease. */
  hiddenRenew: 15_000,
  idle: 1_800_000,
  /** Collects several `follow` calls into one reconnect. */
  gather: 50,
  /** What the client asks for by itself may be asked this often at once (see `Pace`). */
  burst: 10,
  /** After the burst, once in this time. Shorter than `poll`, so that the regular questions never wait. */
  refill: 3_000,
};

/** A moment on two clocks: the steady one can stop while the computer sleeps, the other one can be set by the user. */
export interface Moment {
  steady: number;
  wall: number;
}

export function now(): Moment {
  return { steady: performance.now(), wall: Date.now() };
}

/** Milliseconds since a moment. The larger of both clocks, so a token is never taken for younger than it is. */
export function since(moment: Moment, current = now()): number {
  return Math.max(current.steady - moment.steady, current.wall - moment.wall);
}

/** Milliseconds since a moment, which then becomes now. It changes in place, because the pointer can move hundreds of times a second. */
export function touch(moment: Moment): number {
  const steady = performance.now();
  const wall = Date.now();
  const elapsed = Math.max(steady - moment.steady, wall - moment.wall);
  moment.steady = steady;
  moment.wall = wall;
  return elapsed;
}

/** A fresh controller for each lifetime. Keeping cancellation helpers here also shrinks both browser scripts. */
export function createController(): AbortController {
  return new AbortController();
}

/** An absent signal never cancels the caller. Keep the original reason, including a session error. */
export function checkAbort(signal?: AbortSignal): void {
  signal?.throwIfAborted();
}

export function onAbort(signal: AbortSignal, abort: () => void): void {
  if (signal.aborted) abort();
  else signal.addEventListener('abort', abort, { once: true });
}

/** Rejects with the signal's reason as soon as it is aborted, otherwise settles like the promise. */
export function orAborted<T>(promise: Promise<T>, signal: AbortSignal): Promise<T> {
  return new Promise<T>((resolve, reject) => {
    const abort = () => reject(signal.reason);
    onAbort(signal, abort);
    // Both handlers settle the outer promise and return normally. No extra promise chain for finally.
    void promise.then(resolve, reject).then(() => signal.removeEventListener('abort', abort));
  });
}

export function sleep(milliseconds: number, signal: AbortSignal): Promise<void> {
  return new Promise<void>((resolve, reject) => {
    // A browser timer ends at once above this limit. Whoever waits for longer has to look again.
    const timer = setTimeout(() => {
      signal.removeEventListener('abort', abort);
      resolve();
    }, Math.min(2_147_483_647, Math.ceil(milliseconds)));
    const abort = () => {
      clearTimeout(timer);
      reject(signal.reason);
    };
    onAbort(signal, abort);
  });
}

/** Retry-After can exceed the largest delay a browser timer accepts. */
export async function sleepUntil(deadline: number, signal: AbortSignal): Promise<void> {
  while (performance.now() < deadline) {
    await sleep(deadline - performance.now(), signal);
  }
}

export function seconds(value: number | undefined, min = 0.001, max = 2_147_483): number | undefined {
  if (value === undefined) return;
  if (!Number.isFinite(value) || value < min || value > max) throw invalid('Invalid interval.');
  return value * 1000;
}
