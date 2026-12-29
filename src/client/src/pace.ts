import { now, since, sleep, times, type Moment } from './time.ts';

interface Line {
  /** When the allowance for requests without a wait is full again. */
  full?: Moment;
  retryAt?: Moment;
  /** Connections in a row that ended for the page without the server having accepted one. */
  ends: number;
  /** The last of them, and how long to wait after it. */
  ended?: Moment | undefined;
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
  #swept = now();

  /** Resolves when `what` may be asked for now, and counts it. An aborted wait counts nothing. */
  async turn(what: string, signal: AbortSignal = new AbortController().signal): Promise<void> {
    for (;;) {
      signal.throwIfAborted();
      const line = this.#line(what);
      const full = remaining(line.full);
      const earliest = full - (times.burst - 1) * times.refill;
      const resting = line.ended ? line.wait - since(line.ended) : 0;
      const delay = Math.max(earliest, resting, remaining(line.retryAt));
      if (delay <= 0) {
        line.full = after(full + times.refill);
        return;
      }
      // A timer can wake after the computer has slept for days. Check both clocks on every turn.
      await sleep(delay, signal);
    }
  }

  /** Retry-After also applies when the page unmounts and immediately follows the same job again. */
  defer(what: string, seconds: number): void {
    const line = this.#line(what);
    const delay = seconds * 1000;
    if (Number.isFinite(delay) && delay > remaining(line.retryAt)) line.retryAt = after(delay);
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
    // A long-running page can visit many jobs. Retire only fully replenished, idle entries.
    if (this.#lines.size >= 64 && since(this.#swept) >= times.refill) {
      this.#swept = now();
      for (const [key, value] of this.#lines) {
        if (!remaining(value.full) && !remaining(value.retryAt) &&
            (!value.ended || since(value.ended) >= times.reconnectMost)) this.#lines.delete(key);
      }
    }
    let line = this.#lines.get(what);
    if (!line) {
      line = { ends: 0, wait: 0 };
      this.#lines.set(what, line);
    }
    return line;
  }
}

function after(delay: number): Moment {
  const { steady, wall } = now();
  return { steady: steady + delay, wall: wall + delay };
}

function remaining(deadline?: Moment): number {
  return deadline ? Math.max(0, -since(deadline)) : 0;
}

/** Random, so that a restart of the server does not bring every page back in the same moment. */
export function pause(lost: number): number {
  return Math.random() * Math.min(times.reconnectMost, times.reconnect * 2 ** Math.max(0, lost - 1));
}

/** Spread reconnects over the allowed interval. */
export function jitter(interval: number): number {
  return interval * crypto.getRandomValues(new Uint32Array(1))[0]! / 0x100000000;
}
