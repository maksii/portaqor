import { now, since, sleep, times, type Moment } from './time.ts';

interface Line {
  /** When the allowance for requests without a wait is full again. */
  full: number;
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

  /** Resolves when `what` may be asked for now, and counts it. An aborted wait counts nothing. */
  async turn(what: string, signal: AbortSignal = new AbortController().signal): Promise<void> {
    const line = this.#line(what);
    for (;;) {
      signal.throwIfAborted();
      const early = line.full - (times.burst - 1) * times.refill - performance.now();
      const resting = line.ended ? line.wait - since(line.ended) : 0;
      const left = Math.max(early, resting);
      if (left <= 0) {
        break;
      }
      await sleep(left, signal);
    }
    line.full = Math.max(line.full, performance.now()) + times.refill;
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
      line = { full: 0, ends: 0, ended: undefined, wait: 0 };
      this.#lines.set(what, line);
    }
    return line;
  }
}

/** Random, so that a restart of the server does not bring every page back in the same moment. */
export function pause(lost: number): number {
  return Math.random() * Math.min(times.reconnectMost, times.reconnect * 2 ** Math.max(0, lost - 1));
}
