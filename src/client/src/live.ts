import { asRecord, PortaqorError } from './errors.ts';
import { isFinal, isJobState } from './job.ts';
import { pause } from './pace.ts';
import { EventParser, type StreamEvent } from './sse.ts';
import { now, orAborted, since, sleep, sleepUntil, times, type Moment } from './time.ts';
import type { FollowHandlers, JobState, LiveMode, RefusedTopic, Scope, Subscription } from './types.ts';

/** What the live connection needs from the client. */
export interface LiveHost {
  /**
   * Waits for the connection's turn and gets a token that lasts for a whole stream, so that the wait for it does not
   * count as silence of the server.
   */
  prepare(signal: AbortSignal): Promise<unknown>;
  /** The connection has ended for good, and the page is told. */
  ended(): void;
  /** The server has accepted the request. */
  accepted(): void;
  /** Keep a server-directed pause across changes to the subscription. */
  defer(seconds: number): void;
  /** The last subscriber has left. */
  unused(): void;
  /** Opens the stream, or asks for the new events when `accept` is JSON. */
  open(json: string, accept: string, signal: AbortSignal): Promise<Response>;
  /** Reads a job, with safe repeats. */
  readJob(id: string, signal: AbortSignal): Promise<JobState>;
  /** True while the connection has to rest because the tab is hidden. */
  hidden(): boolean;
}

/** Why a stream ended without an answer of the server. */
class Lost {
  readonly reason: 'closed' | 'silent' | 'held';
  constructor(reason: 'closed' | 'silent' | 'held') {
    this.reason = reason;
  }
}

interface Follower {
  handlers: FollowHandlers;
  messages: boolean;
  /** Followed jobs with the newest state the page has seen. */
  jobs: Map<string, JobState | undefined>;
  /** One read loop per job. A refusal stops just that job, even while the subscription keeps receiving messages. */
  reading: Map<string, { stop: AbortController; again: boolean; minimum: number }>;
  scopes: Map<string, Scope>;
  /** The page has been told to read the current state. */
  ready: boolean;
  mode: LiveMode;
  closed: AbortController;
}

/** The topics of one request, in the order in which the server counts them. */
interface Asked {
  jobs: string[];
  scopes: Scope[];
}

const scopeId = (scope: Scope) => `${scope.name}\n${scope.key}`;

/** One connection that carries everything a page follows: a stream, or repeated questions where streams do not get through. */
export class Live {
  readonly #host: LiveHost;
  readonly #followers = new Set<Follower>();
  /** Everything that belongs to the current connection or wait. Aborting it starts the next round at once. */
  #round = new AbortController();
  #running = false;
  #gathering: ReturnType<typeof setTimeout> | undefined;
  #mode: LiveMode = 'connecting';
  /** Topics of the current request, without the refused ones. */
  #carried: Set<string> | undefined;
  #open = false;
  #position: string | null = null;
  #heard: Moment = now();

  constructor(host: LiveHost) {
    this.#host = host;
  }

  /** True while a followed job runs. A state that is not known yet counts as running. */
  get busy(): boolean {
    return [...this.#followers].some(({ jobs }) =>
      [...jobs.values()].some(job => !job || job.state === 'queued' || job.state === 'running'),
    );
  }

  follow(jobs: string[], scopes: Scope[], handlers: FollowHandlers, messages: boolean): Subscription {
    const follower: Follower = {
      handlers,
      messages,
      jobs: new Map(jobs.map(id => [id, undefined])),
      reading: new Map(),
      scopes: new Map(scopes.map(scope => [scopeId(scope), scope])),
      ready: false,
      mode: 'connecting',
      closed: new AbortController(),
    };
    this.#followers.add(follower);
    if (!this.#running) {
      void this.#run();
    } else {
      this.#gathering ??= setTimeout(() => this.#join(), times.gather);
    }
    return { close: () => this.#remove(follower) };
  }

  /** Starts the next round now, unless the connection is alive. */
  wake(): void {
    if (this.#mode !== 'live' || since(this.#heard) > times.silence) {
      this.#round.abort();
    }
  }

  /** Ends the current connection. The loop decides what comes next. */
  interrupt(): void {
    this.#round.abort();
  }

  /** Ends everything for good. */
  end(error: PortaqorError): void {
    this.#host.ended();
    for (const follower of [...this.#followers]) {
      this.#remove(follower, error);
    }
  }

  #remove(follower: Follower, error?: PortaqorError): void {
    // The handler may close the entire client and end this connection again.
    if (!this.#followers.delete(follower)) return;
    if (error) tell(follower, 'onEnd', error);
    follower.closed.abort();
    if (this.#followers.size === 0) {
      // A page can follow again before this round unwinds, even from a handler. That starts a new visit.
      this.#position = null;
      this.#round.abort();
      this.#host.unused();
    } else if (follower.scopes.size) {
      // An open stream also marks presence. Drop scopes no longer followed by any view.
      this.#gathering ??= setTimeout(() => this.#join(), times.gather);
    }
  }

  /** New followers need a new request only when the open one does not carry their topics. */
  #join(): void {
    this.#gathering = undefined;
    const carried = this.#carried;
    const followers = [...this.#followers];
    const waiting = followers.filter(follower => !follower.ready);
    const released = carried && [...carried].some(id => id.includes('\n') && !followers.some(follower => follower.scopes.has(id)));
    if (carried && !released && waiting.every(follower => this.#carries(follower))) {
      // Before the connection is open, its `ready` starts them.
      if (this.#open) {
        this.#setMode(this.#mode);
        waiting.forEach(follower => this.#start(follower));
      }
    } else {
      this.#round.abort();
    }
  }

  #carries({ jobs, scopes }: Follower): boolean {
    return [...jobs.keys(), ...scopes.keys()].every(id => this.#carried?.has(id));
  }

  async #run(): Promise<void> {
    this.#running = true;
    this.#position = null;
    let lost = 0;
    let silent = 0;
    let pollingSince: Moment | undefined;
    // Several calls of `follow` in one piece of page code share the first request.
    await Promise.resolve();

    while (this.#followers.size > 0) {
      this.#round = new AbortController();
      const { signal } = this.#round;
      let opened = now();
      let delay: number;
      let broken = true;
      try {
        if (this.#host.hidden()) {
          await this.#rest(signal);
        }
        if (pollingSince && since(pollingSince) >= times.streamAgain) {
          pollingSince = undefined;
          silent = 0;
        }
        await orAborted(this.#host.prepare(signal), signal);
        opened = now();
        if (pollingSince) {
          await this.#poll(signal);
          lost = 0;
          delay = times.poll;
          broken = false;
        } else {
          const reason = await this.#stream(signal);
          silent = 0;
          lost = since(opened) >= times.healthy ? 0 : lost + 1;
          broken = reason !== 'time';
          delay = broken || lost > 0 ? pause(lost) : Math.random() * times.retry;
        }
      } catch (error) {
        if (signal.aborted) {
          continue;
        }
        if (error instanceof Lost) {
          silent = error.reason === 'closed' ? 0 : silent + 1;
          if (error.reason === 'held' || silent >= 2) {
            pollingSince = now();
            continue;
          }
          lost = since(opened) >= times.healthy ? 0 : lost + 1;
          delay = pause(lost);
        } else if (error instanceof PortaqorError && error.code === 'idle') {
          // Waits for the user, who wakes this loop up.
          await this.#rest(signal).catch(() => undefined);
          continue;
        } else if (error instanceof PortaqorError && (error.code === 'limited' || error.code === 'network' || error.code === 'unavailable')) {
          if (error.retryAfter) this.#host.defer(error.retryAfter);
          if (error.code === 'limited') {
            // Too many streams of this user. Questions do not need one.
            pollingSince ??= now();
            delay = times.poll;
          } else {
            delay = pause(++lost);
          }
        } else {
          this.end(error instanceof PortaqorError ? error : new PortaqorError('failed', String(error)));
          // The page may have followed again from its `onEnd`. That follower gets its own request, after the pause
          // that `prepare` keeps: following cuts the sleep below short.
          this.#position = null;
          delay = 0;
        }
      } finally {
        this.#carried = undefined;
        this.#open = false;
      }
      if (broken) {
        this.#setMode('connecting');
      }
      await sleep(delay, signal).catch(() => undefined);
    }
    this.#running = false;
    this.#mode = 'connecting';
  }

  /** Waits until the round is aborted. */
  async #rest(signal: AbortSignal): Promise<never> {
    this.#setMode('paused');
    return orAborted(new Promise<never>(() => undefined), signal);
  }

  /** Reads one stream to its end and returns the reason that the server gave. */
  async #stream(signal: AbortSignal): Promise<unknown> {
    const asked = this.#ask();
    const first = this.#position === null;
    const watch = new AbortController();
    let resetEarly = false;
    let behind: ReturnType<typeof setInterval> | undefined;
    let timer = setTimeout(() => watch.abort(new Lost('held')), times.ready);
    const both = AbortSignal.any([signal, watch.signal]);
    try {
      const response = await this.#host.open(this.#body(asked), 'text/event-stream', both);
      if (!response.body) {
        throw new Lost('closed');
      }
      const reader = response.body.pipeThrough(new TextDecoderStream()).getReader();
      const parser = new EventParser();
      for (;;) {
        // The signal of the request alone does not end a read in every browser.
        const { done, value } = await orAborted(reader.read(), both);
        if (done) {
          // WebKit reports a broken connection like a normal end. Only the `end` event is a normal end.
          throw new Lost('closed');
        }
        this.#heard = now();
        for (const event of parser.push(value)) {
          signal.throwIfAborted();
          const data = parse(event);
          if (event.event === 'end') {
            return data['reason'];
          }
          if (event.event === 'ready') {
            // A ready after a delay asks the page to read again. A replay checkpoint only moves the position.
            const readAgain = behind !== undefined || (!this.#open && first);
            clearInterval(behind);
            behind = undefined;
            this.#opened(asked, data['refused'], 'live');
            this.#announce(resetEarly, readAgain);
            resetEarly = false;
          } else if (event.event === 'reset') {
            if (data['reason'] === 'position') {
              this.#position = null;
            }
            if (!this.#open) {
              // Changes between this event and `ready` would be missed if the page read its state now.
              resetEarly = true;
            } else {
              this.#announce(true, false);
              if (data['reason'] === 'delayed') {
                clearInterval(behind);
                behind = setInterval(() => this.#announce(true, false), times.poll);
              }
            }
          } else {
            this.#deliver(event.event, data);
          }
          signal.throwIfAborted();
          if (event.id !== undefined) {
            this.#position = event.id;
          }
        }
        // Signals before `ready` do not extend the wait for it: a proxy may let only the first bytes through.
        if (this.#open) {
          clearTimeout(timer);
          timer = setTimeout(() => watch.abort(new Lost('silent')), times.silence);
        }
      }
    } catch (error) {
      signal.throwIfAborted();
      if (watch.signal.aborted) {
        throw watch.signal.reason;
      }
      throw error instanceof Lost || error instanceof PortaqorError ? error : new Lost('closed');
    } finally {
      clearTimeout(timer);
      clearInterval(behind);
      // Closes the connection, so that it does not count against the user's limit.
      watch.abort();
    }
  }

  /** Asks once for everything new. */
  async #poll(signal: AbortSignal): Promise<void> {
    const asked = this.#ask();
    const first = this.#position === null;
    const limit = AbortSignal.any([signal, AbortSignal.timeout(times.tokenRequest)]);
    let answer: Record<string, unknown>;
    try {
      // Unlike a one-off JSON read, an active poll renews presence on registered scopes.
      const response = await this.#host.open(this.#body(asked), 'application/json; presence=1', limit);
      answer = asRecord(await response.json());
    } catch (error) {
      signal.throwIfAborted();
      throw error instanceof PortaqorError ? error : new PortaqorError('network');
    }
    signal.throwIfAborted();
    this.#heard = now();
    this.#opened(asked, answer['refused'], 'polling');
    this.#announce(typeof answer['reset'] === 'string', first);
    for (const item of Array.isArray(answer['events']) ? answer['events'] : []) {
      signal.throwIfAborted();
      const { event, data } = asRecord(item);
      this.#deliver(event, asRecord(data));
    }
    signal.throwIfAborted();
    this.#position = typeof answer['position'] === 'string' ? answer['position'] : null;
  }

  #ask(): Asked {
    const jobs = new Set<string>();
    const scopes = new Map<string, Scope>();
    for (const follower of this.#followers) {
      follower.jobs.forEach((_, id) => jobs.add(id));
      follower.scopes.forEach((scope, id) => scopes.set(id, scope));
    }
    this.#carried = new Set([...jobs, ...scopes.keys()]);
    return { jobs: [...jobs], scopes: [...scopes.values()] };
  }

  #body(asked: Asked): string {
    return JSON.stringify({ ...asked, after: this.#position });
  }

  /** The server has accepted the request. */
  #opened({ jobs, scopes }: Asked, refused: unknown, mode: LiveMode): void {
    const topics: RefusedTopic[] = [...jobs.map(job => ({ job })), ...scopes];
    for (const index of Array.isArray(refused) ? refused : []) {
      const topic: RefusedTopic | undefined = topics[index];
      if (topic) {
        this.#carried?.delete('job' in topic ? topic.job : scopeId(topic));
        this.#refuse(topic);
        // A refusal handler may have replaced the entire subscription.
        this.#round.signal.throwIfAborted();
      }
    }
    this.#open = true;
    this.#host.accepted();
    this.#setMode(mode);
    this.#round.signal.throwIfAborted();
  }

  #refuse(topic: RefusedTopic): void {
    for (const follower of [...this.#followers]) {
      const followed = 'job' in topic ? follower.jobs.delete(topic.job) : follower.scopes.delete(scopeId(topic));
      if (followed) {
        if ('job' in topic) {
          follower.reading.get(topic.job)?.stop.abort();
        }
        tell(follower, 'onRefused', [topic]);
        if (!follower.messages && follower.jobs.size + follower.scopes.size === 0) {
          this.#remove(follower);
        }
      }
    }
  }

  /**
   * Tells the pages to read their state: new ones always, the others after a gap. A new one whose topics the request
   * does not carry waits for `#join`: started now, it would count as followed and would never get an event.
   */
  #announce(reset: boolean, readAgain: boolean): void {
    for (const follower of [...this.#followers]) {
      if (follower.ready ? readAgain && !reset : this.#carries(follower)) {
        this.#start(follower);
      } else if (follower.ready && reset) {
        tell(follower, 'onReset');
        this.#readJobs(follower);
      }
    }
  }

  #start(follower: Follower): void {
    follower.ready = true;
    tell(follower, 'onReady');
    this.#readJobs(follower);
  }

  #deliver(event: unknown, data: Record<string, unknown>): void {
    for (const follower of [...this.#followers]) {
      const { jobs, scopes } = follower;
      const { id, scope, key } = data;
      const inScope = typeof scope === 'string' && typeof key === 'string' && scopes.has(scopeId({ name: scope, key }));
      if (event === 'job' && typeof id === 'string' && jobs.has(id) && isJobState(data)) {
        // A newly joined follower reads every job on ready, after any refusals.
        if (follower.ready) this.#jobEvent(follower, id, data);
      } else if (event === 'changed' && inScope) {
        tell(follower, 'onChanged', { scope, key });
      } else if (event === 'state' && inScope) {
        tell(follower, 'onState', { name: String(data['name']), scope, key });
      } else if (event === 'message' && (inScope || scope === undefined)) {
        const place = inScope ? { scope, key } : {};
        tell(follower, 'onMessage', { type: String(data['type']), ...place, data: data['data'] });
      }
    }
  }

  #jobEvent(follower: Follower, id: string, state: JobState): void {
    const seen = follower.jobs.get(id);
    if (!isNewer(state, seen)) {
      return;
    }
    if (isFinal(state.state) || state.state === 'waiting') {
      // The event has no result and no name of the input.
      void this.#readJob(follower, id, state.version);
    } else {
      this.#showJob(follower, id, { ...(seen?.type === undefined ? {} : { type: seen.type }), ...state });
    }
  }

  #readJobs(follower: Follower): void {
    for (const id of follower.jobs.keys()) {
      void this.#readJob(follower, id);
    }
  }

  /**
   * Repeats until it succeeds, because no further event comes when this was the last change of the job. Each job has at
   * most one such loop: the server can ask for a new read every few seconds, also while every read fails.
   */
  async #readJob(follower: Follower, id: string, minimum = 0): Promise<void> {
    const { reading, closed } = follower;
    const active = reading.get(id);
    if (active) {
      active.again = true;
      active.minimum = Math.max(active.minimum, minimum);
      return;
    }
    const read = { stop: new AbortController(), again: false, minimum };
    reading.set(id, read);
    const signal = AbortSignal.any([closed.signal, read.stop.signal]);
    while (!signal.aborted) {
      read.again = false;
      try {
        const state = await this.#host.readJob(id, signal);
        // A final event may be the last one. An older read cannot complete that notification.
        if (state.version < read.minimum) {
          if (!read.again) await sleep(times.poll, signal);
          continue;
        }
        this.#showJob(follower, id, state);
        // A read that was asked for meanwhile: the answer can be older than the question.
        if (!read.again) {
          break;
        }
      } catch (error) {
        if (signal.aborted) break;
        if (error instanceof PortaqorError && error.code === 'denied') {
          this.#refuse({ job: id });
          break;
        }
        // Over the limit for calls, many jobs that are read again at once would stay over it.
        const told = error instanceof PortaqorError ? (error.retryAfter ?? 0) * 1000 : 0;
        await sleepUntil(performance.now() + Math.max(told, times.poll), signal).catch(() => undefined);
      }
    }
    reading.delete(id);
  }

  #showJob(follower: Follower, id: string, state: JobState): void {
    if (follower.jobs.has(id) && isNewer(state, follower.jobs.get(id))) {
      follower.jobs.set(id, state);
      tell(follower, 'onJob', state);
    }
  }

  #setMode(mode: LiveMode): void {
    this.#mode = mode;
    for (const follower of [...this.#followers]) {
      if (follower.mode !== mode) {
        follower.mode = mode;
        tell(follower, 'onMode', mode);
      }
    }
  }
}

/** Events can arrive in another order than the changes happened. Only the version tells which state is newer. */
function isNewer(state: JobState, seen: JobState | undefined): boolean {
  return typeof state.version === 'number' && state.version > (seen?.version ?? -1);
}

function parse(event: StreamEvent): Record<string, unknown> {
  try {
    return asRecord(JSON.parse(event.data));
  } catch {
    return {};
  }
}

/** Calls a function of the page. An error in it must not stop the updates of the others. */
function tell<K extends keyof FollowHandlers>(
  follower: Follower,
  name: K,
  ...values: Parameters<NonNullable<FollowHandlers[K]>>
): void {
  // Another function of the page may have closed this one a moment ago.
  if (follower.closed.signal.aborted) {
    return;
  }
  try {
    const handler = follower.handlers[name] as ((...all: typeof values) => void) | undefined;
    handler?.(...values);
  } catch (error) {
    reportError(error);
  }
}
