import { asRecord, asText, codeOf, isPassing, parseRecord, PortaqorError, report } from './errors.ts';
import { isFinal, isJobState } from './job.ts';
import { pause } from './pace.ts';
import { EventParser } from './sse.ts';
import { now, onAbort, orAborted, since, sleep, sleepUntil, times, touch, type Moment } from './time.ts';
import { encodeInput } from './transport.ts';
import type { ClientOptions, FollowHandlers, Following, JobState, LiveMode, RefusedTopic, Scope, ShownJob } from './types.ts';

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
  /** 1 when the tab was hidden for a while, 2 when the browser has suspended it. */
  hidden(): number;
  /** Opt-in delivery across browsers. Only the server can decide which session has the lease. */
  subscribe?(types: readonly string[], scopes: () => readonly Scope[], handlers: FollowHandlers, signal: AbortSignal): void;
  notify?(): void;
  pause?(): void;
  /** Waits for the turn of the next `sendPresence`. */
  turnPresence?(signal: AbortSignal): Promise<void>;
  /** Tells the server what this page says about its user, with safe repeats. */
  sendPresence?(json: string, signal: AbortSignal): Promise<unknown>;
}

/** Why a stream ended without an answer of the server. */
class Lost {
  readonly reason: 'closed' | 'silent' | 'held';
  constructor(reason: 'closed' | 'silent' | 'held') {
    this.reason = reason;
  }
}

type Progress = Pick<JobState, 'state' | 'version' | 'type' | 'can'>;

interface Follower {
  handlers: FollowHandlers;
  messages: boolean;
  notifications: readonly string[];
  /** Followed jobs with the newest state the page has seen. */
  jobs: Map<string, Progress | undefined>;
  scopes: Map<string, Scope>;
  /** The page has been told to read the current state. */
  ready: boolean;
  /** What the page was told last. Undefined until the first answer or the first failure. */
  mode: LiveMode | undefined;
  closed: AbortController;
  /** The shown jobs that the page was told last, by scope, as JSON. */
  shown: Map<string, string>;
  /** From `setPresence`, as JSON. */
  details?: { json: string; set: Moment; order: number };
}

/** The topics of one request, in the order in which the server counts them. */
interface Asked {
  jobs: string[];
  scopes: Scope[];
}

/** What the page says about its user in one scope. */
interface Said {
  id: string;
  scope: Scope;
  json: string;
  age: number;
}

/** Shown jobs with the version that the server gave last. */
type ShownList = Map<string, { version: number; job?: ShownJob }>;

const topicsOf = ({ jobs, scopes }: Pick<Follower, 'jobs' | 'scopes'>) => [...jobs.keys(), ...scopes.keys()];
const scopeId = (scope: Scope) => `${scope.name}\n${scope.key}`;

export interface LivePolicy {
  presenceDetails?: boolean | undefined;
  liveTransport?: ClientOptions['liveTransport'];
  pollInterval?: number | undefined;
  hiddenPollInterval?: number | undefined;
}

/** One connection that carries everything a page follows: a stream, or repeated questions where streams do not get through. */
export class Live {
  readonly #host: LiveHost;
  readonly #policy: LivePolicy;
  readonly #followers = new Set<Follower>();
  /** One topic can have many component subscribers. A visitor's job and key have their own Live. */
  readonly #byTopic = new Map<string, Set<Follower>>();
  /** Survives suspension, so a late subscriber never sees a state older than one the page already knows. */
  readonly #versions = new Map<string, number>();
  readonly #reading = new Map<string, { stop: AbortController; again: boolean }>();
  /** Everything that belongs to the current connection or wait. Aborting it starts the next round at once. */
  #round = new AbortController();
  #running = false;
  #gathering: ReturnType<typeof setTimeout> | undefined;
  #mode: LiveMode = 'connecting';
  /** Topics of the current request, without the refused ones. */
  #carried: Set<string> | undefined;
  #notices = false;
  #open = false;
  #position: string | null = null;
  readonly #heard: Moment = now();
  #refreshDue = false;
  /** Why the last attempt failed, until one succeeds. */
  #outage: PortaqorError | undefined;
  #resting = false;
  /** Others see who follows one of these scopes, so the connection stays while the tab is only hidden. */
  #present = false;
  /** Name of this page for its presence details. The server gives one only when a followed scope takes them. */
  #page: string | undefined;
  /** Topics for which the server knows that name. Between two questions of a page that polls it knows it as well. */
  #reached: Set<string> | undefined;
  /** Details that the server has for that name, by scope. */
  #told = new Map<string, string>();
  #telling = false;
  #order = 0;
  /** Jobs that the followed scopes show, by scope and type. The server sends each list once and then the changes. */
  readonly #shown = new Map<string, Map<string, ShownList>>();
  /** The next lists are those of a new connection, and what they do not name is not shown any more. */
  #renewing = false;

  constructor(host: LiveHost, policy: LivePolicy = {}) {
    this.#host = host;
    this.#policy = policy;
  }

  /** True while a followed job runs. A state that is not known yet counts as running. */
  get busy(): boolean {
    for (const { jobs } of this.#followers) {
      for (const job of jobs.values()) if (!job || job.state === 'queued' || job.state === 'running') return true;
    }
    return false;
  }

  follow(jobs: string[], scopes: Scope[], handlers: FollowHandlers, messages: boolean,
    notifications: readonly string[] = [], presenceDetails = true): Following {
    const follower: Follower = {
      handlers,
      messages,
      notifications,
      jobs: new Map(jobs.map(id => [id, undefined])),
      scopes: new Map(scopes.map(scope => [scopeId(scope), scope])),
      ready: false,
      mode: undefined,
      closed: new AbortController(),
      shown: new Map(),
    };
    this.#followers.add(follower);
    for (const topic of topicsOf(follower)) {
      let group = this.#byTopic.get(topic);
      if (!group) this.#byTopic.set(topic, group = new Set());
      group.add(follower);
    }
    if (!this.#running) {
      void this.#run();
    } else {
      this.#gathering ??= setTimeout(() => this.#join(), times.gather);
    }
    return {
      close: () => this.#remove(follower),
      setPresence: value => {
        if (!presenceDetails || this.#policy.presenceDetails === false) return;
        const json = encodeInput(value ?? null);
        if (follower.closed.signal.aborted) return;
        // Two editors may update the same scope in the same clock tick.
        follower.details = { json, set: now(), order: ++this.#order };
        void this.#tellPresence();
      },
    };
  }

  /**
   * Sends what has changed. The server keeps it for as long as the connection is there, so nothing is repeated before
   * the next connection. In between only the newest value counts.
   */
  async #tellPresence(): Promise<void> {
    if (this.#telling) return;
    this.#telling = true;
    // Several calls of `setPresence` in one piece of page code are one request.
    await Promise.resolve();
    try {
      while (this.#page && this.#host.sendPresence && this.#untold().length) {
        const { signal } = this.#round;
        let told = this.#told;
        let changes: Said[] = [];
        try {
          await this.#host.turnPresence?.(signal);
          // The value can change during the wait for the turn. Only the newest one is sent.
          told = this.#told;
          changes = this.#untold();
          if (!changes.length) return;
          const scopes = changes.map(({ scope, json, age }) => ({ ...scope, details: JSON.parse(json) as unknown, age }));
          await this.#host.sendPresence(JSON.stringify({ page: this.#page, scopes }), signal);
        } catch (error) {
          if (signal.aborted) {
            // Lets the round end. The next connection sends it.
            await new Promise(resolve => setTimeout(resolve));
            continue;
          }
          const code = codeOf(error);
          if (code !== 'invalid' && code !== 'denied') {
            // Only a gap in the connection explains it, or a server that is behind.
            await sleep(times.poll, signal).catch(() => undefined);
            continue;
          }
          // The same value would be refused again.
          report(error);
        }
        for (const { id, json } of changes) told.set(id, json);
      }
    } finally {
      this.#telling = false;
    }
  }

  /** Of several views on one scope the one that has set its details last speaks for the page. */
  #untold(): Said[] {
    const changes: Said[] = [];
    for (const [id, group] of this.#byTopic) {
      if (!this.#reached?.has(id)) continue;
      let newest: Follower['details'];
      for (const { details } of group) {
        if (details && details.json !== 'null' && (!newest || details.order > newest.order)) newest = details;
      }
      // When the last editor closes, clear its details for the remaining readers.
      const json = newest?.json ?? 'null';
      if (json === (this.#told.get(id) ?? 'null')) continue;
      const scope = group.values().next().value!.scopes.get(id);
      if (scope) changes.push({ id, scope, json, age: newest ? Math.max(0, Math.round(since(newest.set))) : 0 });
    }
    return changes;
  }

  /** Reopen after a long absence, even if a frozen connection still appears live. */
  wake(stale = false): void {
    if (!this.#followers.size) return;
    if (this.#refreshDue && !stale && this.#mode === 'paused' && !this.#resting) return;
    // An outage that pages know of goes on. Without a connection there is none that could be frozen.
    if (stale || (this.#mode !== 'connecting' && since(this.#heard) > times.silence)) this.#pause();
    if (this.#mode !== 'live') this.#round.abort();
  }

  /** The tab is hidden. Ends the current connection unless somebody counts on it. */
  interrupt(): void {
    if (!this.#away()) return;
    if (this.#followers.size) this.#pause();
    this.#round.abort();
  }

  #away(): boolean {
    return this.#host.hidden() > (this.#present ? 1 : 0);
  }

  #pause(): void {
    this.#open = false;
    // Polls normally keep the accepted scopes between replies. A paused visit may no longer post details.
    this.#reached = undefined;
    this.#refreshDue = true;
    this.#host.pause?.();
    this.#pauseReads();
    this.#setMode('paused');
  }

  /** Ends everything for good. */
  end(error: PortaqorError): void {
    this.#host.ended();
    for (const follower of [...this.#followers]) {
      this.#remove(follower, error);
    }
  }

  #release(follower: Follower, topic: string): void {
    const group = this.#byTopic.get(topic);
    if (!group?.delete(follower) || group.size) return;
    this.#byTopic.delete(topic);
    this.#versions.delete(topic);
    this.#shown.delete(topic);
    const read = this.#reading.get(topic);
    if (read) {
      this.#reading.delete(topic);
      read.stop.abort();
    }
  }

  #remove(follower: Follower, error?: PortaqorError): void {
    // The handler may close the entire client and end this connection again.
    if (!this.#followers.delete(follower)) return;
    for (const id of topicsOf(follower)) this.#release(follower, id);
    if (error) tell(follower, 'onEnd', error);
    follower.closed.abort();
    if (this.#followers.size === 0) {
      // A page can follow again before this round unwinds, even from a handler. That starts a new visit.
      this.#position = null;
      clearTimeout(this.#gathering);
      this.#gathering = undefined;
      this.#round.abort();
      this.#host.unused();
    } else if (follower.scopes.size || follower.jobs.size || follower.notifications.length) {
      // Stop following jobs and reporting presence for topics no view needs any more.
      this.#gathering ??= setTimeout(() => this.#join(), times.gather);
      if (follower.details) void this.#tellPresence();
    }
  }

  /** New followers need a new request only when the open one does not carry their topics. */
  #join(): void {
    this.#gathering = undefined;
    // The next attempt can be minutes away.
    if (this.#outage && this.#mode === 'connecting') this.#setMode('connecting', this.#outage);
    const followers = [...this.#followers];
    const waiting = followers.filter(follower => !follower.ready);
    // Between polls a closed duplicate view leaves the accepted topics unchanged. New views still require a fresh check.
    const carried = this.#carried ?? (!waiting.length && this.#mode === 'polling' ? this.#reached : undefined);
    const released = carried && [...carried].some(id => !this.#byTopic.has(id));
    if (carried && !released && this.#notices === followers.some(f => f.notifications.length) &&
        waiting.every(follower => this.#carries(follower))) {
      // Before the connection is open, its `ready` starts them.
      if (this.#open) {
        this.#setMode(this.#mode);
        waiting.forEach(follower => this.#start(follower));
      }
    } else {
      this.#round.abort();
    }
  }

  #carries(follower: Follower): boolean {
    return (!follower.notifications.length || this.#notices) && topicsOf(follower).every(id => this.#carried?.has(id));
  }

  async #run(): Promise<void> {
    this.#running = true;
    this.#position = null;
    const { liveTransport, pollInterval, hiddenPollInterval } = this.#policy;
    let lost = 0;
    let silent = 0;
    let pollingSince: Moment | undefined;
    // Several calls of `follow` in one piece of page code share the first request.
    await Promise.resolve();

    while (this.#followers.size > 0) {
      this.#round = new AbortController();
      const { signal } = this.#round;
      let opened: Moment | undefined;
      let delay: number;
      let broken = true;
      let cause: PortaqorError | undefined;
      let switching = false;
      try {
        if (this.#away()) {
          await this.#rest(signal);
        }
        if (liveTransport === 'poll') pollingSince ??= now();
        else if (pollingSince && since(pollingSince) >= times.streamAgain) {
          pollingSince = undefined;
          silent = 0;
        }
        await orAborted(this.#host.prepare(signal), signal);
        opened = now();
        if (pollingSince) {
          const short = await this.#poll(signal);
          lost = 0;
          const visible = pollInterval ?? times.poll;
          const hidden = hiddenPollInterval ?? times.hidden;
          delay = !this.#host.hidden() ? visible : short ? Math.max(visible, Math.min(hidden, times.hiddenRenew) - since(opened)) : hidden;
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
          if (liveTransport !== 'stream' && (error.reason === 'held' || silent >= 2)) {
            pollingSince = now();
            continue;
          }
          lost = since(opened!) >= times.healthy ? 0 : lost + 1;
          // Others may see this page as gone when it is away for longer than a second.
          delay = lost || ![...this.#followers].some(({ handlers }) => handlers.onPresence) ? pause(lost) : Math.random() * times.presence;
          cause = new PortaqorError('network');
        } else if (codeOf(error) === 'idle') {
          // Waits for the user, who wakes this loop up.
          await this.#rest(signal).catch(() => undefined);
          continue;
        } else if (isPassing(error)) {
          cause = error;
          if (error.retryAfter) this.#host.defer(error.retryAfter);
          if (liveTransport !== 'stream' && opened && error.code === 'limited') {
            // Too many streams of this user. Questions do not need one, so for a new page this is no outage yet.
            switching = !pollingSince;
            pollingSince ??= now();
            delay = pollInterval ?? times.poll;
          } else {
            // When not even a question is answered, no proxy holds streams back. Try one again.
            pollingSince = undefined;
            delay = pause(++lost);
          }
        } else {
          this.end(error instanceof PortaqorError ? error : new PortaqorError('failed', String(error)));
          // The page may have followed again from its `onEnd`. That follower gets its own request, after the pause
          // that `prepare` keeps: following cuts the sleep below short.
          this.#position = null;
          // Nothing has failed yet for that follower.
          this.#mode = 'connecting';
          this.#outage = undefined;
          broken = false;
          delay = 0;
        }
        // Only a lost connection misses nothing: the next one goes on at its position.
        if (!this.#open && broken && !switching) this.#outage = cause;
      } finally {
        this.#carried = undefined;
        this.#open = false;
        if (!pollingSince) this.#reached = undefined;
      }
      if (broken) {
        this.#setMode('connecting', cause, switching);
      }
      await sleep(delay, signal).catch(() => undefined);
    }
    this.#running = false;
    this.#mode = 'connecting';
    this.#outage = undefined;
  }

  /** Waits until the round is aborted. */
  async #rest(signal: AbortSignal): Promise<never> {
    this.#resting = true;
    try {
      this.#pause();
      return await new Promise<never>((_, reject) => onAbort(signal, reject));
    } finally {
      this.#resting = false;
    }
  }

  /** After sleep a buffered answer can beat both the browser's resume event and the silence timer. */
  #received(previous: Moment): void {
    if (since(previous) > times.silence) {
      this.#pause();
      throw new Lost('silent');
    }
    touch(this.#heard);
  }

  /** Reads one stream to its end and returns the reason that the server gave. */
  async #stream(signal: AbortSignal): Promise<unknown> {
    const asked = this.#ask();
    const started = now();
    const first = this.#position === null;
    const watch = new AbortController();
    let resetEarly = false;
    let behind: ReturnType<typeof setInterval> | undefined;
    let timer = setTimeout(() => watch.abort(new Lost('held')), times.ready);
    // At most one timer for the entire silence window, regardless of the incoming frame rate.
    let checking = false;
    const silence = () => {
      const remaining = times.silence - since(this.#heard);
      if (remaining > 0) timer = setTimeout(silence, Math.ceil(remaining));
      else watch.abort(new Lost('silent'));
    };
    const both = AbortSignal.any([signal, watch.signal]);
    try {
      const response = await this.#host.open(this.#body(asked), 'text/event-stream', both);
      if (!response.body) {
        throw new Lost('closed');
      }
      const reader = response.body.getReader();
      const decoder = new TextDecoder();
      // One listener for the stream. Cancelling its reader also settles a pending read when fetch ignores abort.
      onAbort(both, () => { void reader.cancel().catch(() => undefined); });
      const parser = new EventParser();
      for (;;) {
        const { done, value } = await reader.read();
        both.throwIfAborted();
        if (done) {
          // WebKit reports a broken connection like a normal end. Only the `end` event is a normal end.
          throw new Lost('closed');
        }
        this.#received(this.#open ? this.#heard : started);
        for (const event of parser.push(decoder.decode(value, { stream: true }))) {
          signal.throwIfAborted();
          const data = parseRecord(event.data);
          if (event.event === 'end') {
            return data['reason'];
          }
          if (event.event === 'ready') {
            // A ready after a delay asks the page to read again. A replay checkpoint only moves the position.
            const opening = !this.#open;
            const readAgain = behind !== undefined || (opening && (first || !!this.#outage));
            clearInterval(behind);
            behind = undefined;
            this.#opened(asked, data, 'live', opening);
            this.#announce(resetEarly, readAgain, opening);
            resetEarly = false;
            if (opening) {
              this.#renewing = data['shown'] === true;
              // Also after a server that does not know shown jobs: nobody would tell the end of the old ones.
              if (!this.#renewing) this.#showLists([], true);
            }
          } else if (event.event === 'reset') {
            if (data['reason'] === 'position') {
              this.#position = null;
            }
            // The server may have lost what it knew.
            this.#told = new Map();
            if (!this.#open) {
              // Changes between this event and `ready` would be missed if the page read its state now.
              resetEarly = true;
            } else {
              this.#announce(true, false);
              void this.#tellPresence();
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
        if (this.#open && !checking) {
          checking = true;
          clearTimeout(timer);
          timer = setTimeout(silence, times.silence);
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
  async #poll(signal: AbortSignal): Promise<boolean> {
    const asked = this.#ask();
    const started = now();
    const first = this.#position === null || !!this.#outage;
    const limit = AbortSignal.any([signal, AbortSignal.timeout(times.tokenRequest)]);
    let answer: Record<string, unknown>;
    try {
      // Unlike a one-off JSON read, an active poll renews presence on registered scopes. 2 asks for longer, because
      // browsers slow the timers of a hidden tab.
      const response = await this.#host.open(this.#body(asked), `application/json; presence=${this.#host.hidden() + 1}${this.#page ? `; page=${this.#page}` : ''}`, limit);
      answer = asRecord(await response.json());
    } catch (error) {
      signal.throwIfAborted();
      throw error instanceof PortaqorError ? error : new PortaqorError('network');
    }
    signal.throwIfAborted();
    this.#received(started);
    this.#opened(asked, answer, 'polling', true);
    this.#announce(typeof answer['reset'] === 'string', first);
    for (const item of Array.isArray(answer['events']) ? answer['events'] : []) {
      signal.throwIfAborted();
      const { event, data } = asRecord(item);
      this.#deliver(event, asRecord(data));
    }
    this.#showLists(answer['shown'], true);
    signal.throwIfAborted();
    this.#position = asText(answer['position']) ?? null;
    return answer['shortLease'] === true;
  }

  #ask(): Asked {
    const jobs: string[] = [];
    const scopes: Scope[] = [];
    this.#notices = [...this.#followers].some(f => f.notifications.length);
    // Each group has one or more views of the same job or scope.
    for (const [id, group] of this.#byTopic) {
      const scope = group.values().next().value!.scopes.get(id);
      if (scope) scopes.push(scope);
      else jobs.push(id);
    }
    this.#carried = new Set(this.#byTopic.keys());
    return { jobs, scopes };
  }

  #body(asked: Asked): string {
    return JSON.stringify({ ...asked, after: this.#position, notices: this.#notices || undefined });
  }

  /** The server has accepted the request. */
  #opened({ jobs, scopes }: Asked, { refused, present, page }: Record<string, unknown>, mode: LiveMode, opening: boolean): void {
    // Details end with their connection. Repeated questions keep them, unless too much time was between two.
    if (mode === 'live' || page !== this.#page || this.#outage) this.#told = new Map();
    // A later ready of the same stream says nothing about it.
    if (opening) {
      this.#present = present === true;
      this.#page = asText(page);
    }
    for (const index of Array.isArray(refused) ? refused : []) {
      const job = jobs[index];
      const topic = job ? { job } : scopes[index - jobs.length];
      if (topic) {
        this.#carried?.delete('job' in topic ? topic.job : scopeId(topic));
        this.#refuse(topic);
        // A refusal handler may have replaced the entire subscription.
        this.#round.signal.throwIfAborted();
      }
    }
    // A changed scope set may no longer keep a hidden tab present. Pause before starting reads or sending details.
    if (this.#away()) {
      this.interrupt();
      this.#round.signal.throwIfAborted();
    }
    this.#open = true;
    this.#host.accepted();
    this.#reached = this.#carried;
    void this.#tellPresence();
    this.#setMode(mode);
    this.#round.signal.throwIfAborted();
  }

  #refuse(topic: RefusedTopic): void {
    const id = 'job' in topic ? topic.job : scopeId(topic);
    const group = this.#byTopic.get(id);
    if (!group) return;
    for (const follower of [...group]) {
      const followed = 'job' in topic ? follower.jobs.delete(id) : follower.scopes.delete(id);
      if (followed) {
        this.#release(follower, id);
        tell(follower, 'onRefused', [{ ...topic }]);
        // Pending deliveries must recheck their owners even when this view keeps other scopes.
        if (follower.ready && !('job' in topic)) this.#subscribe(follower, true);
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
  #announce(reset: boolean, readAgain: boolean, opening = false): void {
    // Recovery needs a snapshot even when the cursor is valid and the server has no missed events.
    reset ||= this.#refreshDue;
    this.#outage = undefined;
    this.#refreshDue = false;
    for (const follower of [...this.#followers]) {
      if (follower.ready ? readAgain && !reset : this.#carries(follower)) {
        this.#start(follower);
      } else if (follower.ready && reset) {
        tell(follower, 'onReset');
        this.#readJobs(follower);
      }
    }
    if (this.#open && (opening || reset || readAgain)) this.#host.notify?.();
  }

  #start(follower: Follower): void {
    const first = !follower.ready;
    follower.ready = true;
    tell(follower, 'onReady');
    if (first) this.#subscribe(follower);
    if ('onShownJobs' in follower.handlers) for (const id of follower.scopes.keys()) this.#tellShown(id, [follower]);
    this.#readJobs(follower, true);
  }

  #subscribe(follower: Follower, replace = false): void {
    const { notifications, closed, scopes, handlers } = follower;
    if (!notifications.length || closed.signal.aborted) return;
    if (replace) follower.closed = new AbortController();
    this.#host.subscribe?.(notifications, () => [...scopes.values()], handlers, follower.closed.signal);
    if (replace) closed.abort();
  }

  #deliver(event: unknown, data: Record<string, unknown>): void {
    if (event === 'notice') {
      if (this.#open) this.#host.notify?.();
      return;
    }
    if (event === 'job') {
      if (isJobState(data)) this.#showJob(data, true);
      return;
    }

    if (event === 'shown' && 'lists' in data) {
      this.#showLists(data['lists'], this.#renewing);
      this.#renewing = false;
      return;
    }

    const { scope, key } = data;
    const scoped = typeof scope === 'string' && typeof key === 'string';
    const group = scoped ? this.#byTopic.get(scopeId({ name: scope, key }))
      : event === 'message' && scope === undefined ? this.#followers : undefined;
    if (!group) return;
    // Callbacks can add or remove subscriptions. Only subscribers present at dispatch get this event.
    if (event === 'message') {
      const type = String(data['type']);
      const recipients = [...group].filter(follower => 'onMessage' in follower.handlers &&
        (!follower.notifications.length || follower.notifications.includes(type)));
      const payload = data['data'];
      for (const [index, follower] of recipients.entries()) {
        // One owner can use the original parsed object. Other components get independent values.
        const value = index + 1 === recipients.length ? payload : structuredClone(payload);
        tell(follower, 'onMessage', scoped ? { type, scope, key, data: value } : { type, data: value });
      }
    } else if (scoped && event === 'shown') {
      const id = scopeId({ name: scope, key });
      const job = asRecord(data['job']);
      const type = String(data['type']);
      if (this.#keepShown(this.#shownOf(id, type), type, job)) this.#tellShown(id);
    } else if (scoped) {
      for (const follower of [...group]) {
        if (event === 'changed') tell(follower, 'onChanged', { scope, key });
        else if (event === 'presence') tell(follower, 'onPresence', { scope, key });
        else if (event === 'state') tell(follower, 'onState', { name: String(data['name']), scope, key });
      }
    }
  }

  #shownOf(scope: string, type: string): ShownList {
    let types = this.#shown.get(scope);
    if (!types) this.#shown.set(scope, types = new Map());
    let list = types.get(type);
    if (!list) types.set(type, list = new Map());
    return list;
  }

  /** The complete lists of some topics, or with `all` of every topic of the connection. */
  #showLists(lists: unknown, all: boolean): void {
    const changed = new Set<string>();
    if (all) {
      for (const id of this.#shown.keys()) changed.add(id);
      this.#shown.clear();
    }
    for (const item of Array.isArray(lists) ? lists : []) {
      const { scope, key, type, jobs } = asRecord(item);
      const id = scopeId({ name: String(scope), key: String(key) });
      // A view can have closed since the request.
      if (!this.#byTopic.has(id)) continue;
      const list = this.#shownOf(id, String(type));
      list.clear();
      for (const job of Array.isArray(jobs) ? jobs : []) this.#keepShown(list, String(type), asRecord(job));
      changed.add(id);
    }
    for (const id of changed) this.#tellShown(id);
  }

  /** Events that were on their way when the server read the list arrive after it, so an older version changes nothing. */
  #keepShown(list: ShownList, type: string, { id, state, version, percent, startedBy }: Record<string, unknown>): boolean {
    if (typeof id !== 'string' || typeof version !== 'number' || version < (list.get(id)?.version ?? 0)) return false;
    if (state === 'queued' || state === 'running' || state === 'waiting') {
      const job = {
        id, type, state,
        ...(typeof percent === 'number' && { percent }),
        ...(typeof startedBy === 'string' && { startedBy }),
      } satisfies ShownJob;
      list.set(id, { version, job });
    } else {
      // Until the next snapshot, an older event must not bring a finished job back.
      list.set(id, { version });
    }
    return true;
  }

  /** Tells each page of a scope its list when it differs from what the page knows. */
  #tellShown(id: string, followers = [...(this.#byTopic.get(id) ?? [])]): void {
    followers = followers.filter(f => f.ready && 'onShownJobs' in f.handlers);
    if (!followers.length) return;
    const jobs: ShownJob[] = [];
    for (const list of this.#shown.get(id)?.values() ?? []) {
      for (const { job } of list.values()) if (job) jobs.push(job);
    }
    const json = JSON.stringify(jobs.sort((a, b) => a.id < b.id ? -1 : 1));
    const [scope, key] = id.split('\n') as [string, string];
    for (const follower of followers) {
      if ((follower.shown.get(id) ?? '[]') === json) continue;
      follower.shown.set(id, json);
      // The list contains only scalar fields. Give each callback its own entries.
      tell(follower, 'onShownJobs', { scope, key, jobs: jobs.map(job => ({ ...job })) });
    }
  }

  #showJob(state: JobState, fromEvent: boolean): void {
    const { id, version } = state;
    const group = this.#byTopic.get(id);
    if (!group || version < (this.#versions.get(id) ?? 0)) return;
    this.#versions.set(id, version);
    const recipients = [...group];
    for (const [index, follower] of recipients.entries()) {
      const seen = follower.jobs.get(id);
      if (!follower.ready || !follower.jobs.has(id) || follower.closed.signal.aborted) continue;
      // A full read can supply a missing or changed permission without changing the job itself.
      if (seen && (version < seen.version || (version === seen.version && (fromEvent || state.can?.cancel === seen.can?.cancel)))) continue;
      if (fromEvent && (isFinal(state.state) || state.state === 'waiting' || (seen && isFinal(seen.state)))) {
        // One read supplies the missing result, input name or rights after a retry to every interested component.
        void this.#readJob(id);
        return;
      }
      const type = state.type ?? seen?.type;
      // An event is the same for everybody, so it says only when nobody can cancel any more.
      const can = fromEvent ? state.can ?? seen?.can : state.can;
      // Do not retain consumer-owned result objects or depend on a callback leaving them unmodified.
      follower.jobs.set(id, { state: state.state, version, ...(type === undefined ? {} : { type }), ...(can && { can }) });
      if (!('onJob' in follower.handlers)) continue;
      const value = index + 1 === recipients.length ? state : structuredClone(state);
      if (type !== undefined) value.type = type;
      if (can) value.can = { ...can };
      tell(follower, 'onJob', value);
    }
  }

  #readJobs(follower: Follower, joining = false): void {
    if (follower.closed.signal.aborted) return;
    for (const id of follower.jobs.keys()) {
      // Joining an existing read needs no second request. A reset during a read still requires a fresh answer.
      if (!joining || !this.#reading.has(id)) void this.#readJob(id);
    }
  }

  #pauseReads(): void {
    for (const read of this.#reading.values()) read.stop.abort();
    this.#reading.clear();
  }

  /**
   * Repeats until it succeeds, because no further event comes when this was the last change of the job. Each job has at
   * most one such loop: the server can ask for a new read every few seconds, also while every read fails.
   */
  async #readJob(id: string): Promise<void> {
    if (this.#refreshDue) return;
    const active = this.#reading.get(id);
    if (active) {
      active.again = true;
      return;
    }
    const read = { stop: new AbortController(), again: false };
    this.#reading.set(id, read);
    const { signal } = read.stop;
    // Coalesce all requests from one ready or reset frame before reading.
    await Promise.resolve();
    while (!signal.aborted) {
      read.again = false;
      try {
        const before = this.#versions.get(id);
        const state = await this.#host.readJob(id, signal);
        if (signal.aborted) break;
        // A final event may be the last one. An older read cannot complete that notification.
        const latest = this.#versions.get(id);
        if (latest !== undefined && state.version < latest) {
          // A progress event may already have satisfied everyone. Polling a stale copy would
          // hold the next final notification behind that retry. Final and waiting events
          // only advance a follower's version after a full read.
          if (!read.again && [...this.#byTopic.get(id)!].every(f => !f.ready || f.jobs.get(id)?.version === latest)) break;
          // Read immediately if a newer event arrived during the request. Pace a server still behind it.
          if (!read.again && before === latest) await sleep(times.poll, signal);
          continue;
        }
        this.#showJob(state, false);
        // A read that was asked for meanwhile: the answer can be older than the question.
        if (!read.again) {
          break;
        }
      } catch (error) {
        if (signal.aborted) break;
        if (codeOf(error) === 'denied') {
          this.#refuse({ job: id });
          break;
        }
        // Over the limit for calls, many jobs that are read again at once would stay over it.
        const told = error instanceof PortaqorError ? (error.retryAfter ?? 0) * 1000 : 0;
        await sleepUntil(performance.now() + Math.max(told, times.poll), signal).catch(() => undefined);
      }
    }
    if (this.#reading.get(id) === read) this.#reading.delete(id);
  }

  /** Each page hears of a mode once, however many attempts fail in it. */
  #setMode(mode: LiveMode, cause?: PortaqorError, knownOnly = false): void {
    this.#mode = mode;
    for (const follower of [...this.#followers]) {
      if (follower.mode !== mode && (follower.mode || !knownOnly)) {
        follower.mode = mode;
        tell(follower, 'onMode', mode, cause);
      }
    }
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
    const handler = follower.handlers[name] as ((...all: typeof values) => unknown) | undefined;
    const result = handler?.(...values);
    if (result) observe(result);
  } catch (error) {
    report(error);
  }
}

/** A void callback may return a promise. Observe failures without making other subscribers wait. */
export function observe(result: unknown, onError?: (error: unknown) => void, signal?: AbortSignal): void {
  if (!result || typeof (result as PromiseLike<unknown>).then !== 'function') return;
  const pending = Promise.resolve(result);
  if (onError) {
    void pending.catch(error => {
      if (!signal?.aborted) return onError(error);
    }).catch(report);
  } else {
    void pending.catch(report);
  }
}
