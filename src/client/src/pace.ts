import { now, since, sleepUntil, times, type Moment } from './time.ts';

interface Line {
  /** When the allowance for requests without a wait is full again. */
  full: number;
  retryAt: number;
  /** Connections in a row that ended for the page without the server having accepted one. */
  ends: number;
  /** The last of them, and how long to wait after it. */
  ended: Moment | undefined;
  wait: number;
}

/**
 * The one rule that keeps the client from asking in a tight loop, whatever a page does in its callbacks.
 *
 * Everything that the client asks for by itself (a portal token, the events of a connection, the state of a followed
 * job) first takes its turn here. Each of these may be asked `burst` times at once, and then once every `refill`.
 * After a connection has ended for the page, the next one also waits, longer each time. Closing, following again and
 * signing out do not reset this, because a `Pace` lives as long as the client. Calls that the page makes itself are
 * not counted.
 */
export class Pace {
  readonly #lines = new Map<string, Line>();
  #added = 0;

  /** Resolves when `what` may be asked for now, and counts it. An aborted wait counts nothing. */
  async turn(what: string, signal: AbortSignal = new AbortController().signal): Promise<void> {
    for (;;) {
      signal.throwIfAborted();
      const line = this.#line(what);
      const earliest = line.full - (times.burst - 1) * times.refill;
      const resting = line.ended ? line.wait - since(line.ended) : 0;
      const current = performance.now();
      const deadline = Math.max(earliest, current + resting, line.retryAt);
      if (deadline <= current) {
        line.full = Math.max(line.full, current) + times.refill;
        return;
      }
      await sleepUntil(deadline, signal);
    }
  }

  /** Retry-After also applies when the page unmounts and immediately follows the same job again. */
  defer(what: string, seconds: number): void {
    const line = this.#line(what);
    line.retryAt = Math.max(line.retryAt, performance.now() + seconds * 1000);
  }

  /** The connection has ended and the page was told so. */
  ended(what: string): void {
    const line = this.#line(what);
    line.ended = now();
    line.wait = pause(++line.ends);
  }

  /** The server has accepted a connection. */
  accepted(what: string): void {
    const line = this.#line(what);
    line.ends = 0;
    line.ended = undefined;
  }

  #line(what: string): Line {
    let line = this.#lines.get(what);
    if (!line) {
      // A long-running page can visit many jobs. Retire only fully replenished, idle entries.
      if (++this.#added % 64 === 0) {
        const current = performance.now();
        for (const [key, value] of this.#lines) {
          if (value.full <= current && value.retryAt <= current &&
              (!value.ended || since(value.ended) >= times.reconnectMost)) this.#lines.delete(key);
        }
      }
      line = { full: 0, retryAt: 0, ends: 0, ended: undefined, wait: 0 };
      this.#lines.set(what, line);
    }
    return line;
  }
}

/** Random, so that a restart of the server does not bring every page back in the same moment. */
export function pause(lost: number): number {
  return Math.random() * Math.min(times.reconnectMost, times.reconnect * 2 ** Math.max(0, lost - 1));
}
