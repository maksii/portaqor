import { asRecord, codeOf, invalid, isJson, PortaqorError, problemError, readError, report } from './errors.ts';
import { checkAbort, createController, now, orAborted, seconds, since, sleep, times, type Moment } from './time.ts';
import { jitter } from './pace.ts';
import type { CallOptions, ClientOptions, StreamTransport } from './types.ts';
import type { TokenSource } from './token.ts';
import { randomText } from './token.ts';
import { sendFile, type UploadProgress } from './upload.ts';
import { version } from './version.ts';

export interface Request {
  path: string;
  /** The JSON to send. Without it the call is a GET. */
  json?: string;
  file?: Blob | undefined;
  /** Idempotency key. The caller of `call` leaves it out to get one made here. */
  key?: string | undefined;
  /** Key of a visitor's job. It replaces the token. */
  jobKey?: string | undefined;
  accept?: string | undefined;
  /** Automatic reads keep server pauses across cancellation and resubscription. */
  defer?: (seconds: number) => void;
  /** Each attempt of a queued write must be within its delivery period. */
  checkExpiry?: () => void;
  /** Once, after sign-in and before the first send. */
  sending?: (key: string) => void;
  /** An earlier attempt or an equal call may already have done this work despite a refusal. */
  uncertain?: boolean;
  /** True from the send to the answer, false after a refusal, missing before the first send. */
  pending?: boolean;
  onUploadProgress?: UploadProgress | undefined;
}

/** Reads an answer. It also gets the key that the call was sent with. */
export type Read<T> = (response: Response, key: string | undefined) => Promise<T>;

export interface CallLimits extends CallOptions {
  onUploadProgress?: UploadProgress | undefined;
}

interface Clock {
  stop: AbortSignal;
  started: Moment;
  limit: number;
  attempt: number | undefined;
  retry: boolean;
  allowLongDownload: boolean;
  downloading: boolean;
}

function timing({ timeout, attemptTimeout, slowAfter, onSlow, retry }: CallOptions) {
  if (retry !== undefined && typeof retry !== 'boolean') throw invalid('Invalid retry option.');
  if (onSlow !== undefined && onSlow !== false && typeof onSlow !== 'function') throw invalid('Invalid slow callback.');
  return { total: seconds(timeout), attempt: seconds(attemptTimeout), slow: seconds(slowAfter), onSlow, retry };
}

/** A call whose key is used again when the same content is sent once more before its end is known. */
interface OpenCall {
  id: string;
  file: Blob | undefined;
  key: string;
  running: number;
  uncertain: boolean;
  touched: Moment;
}

/** Sends calls to Portaqor: headers, token, one key for each piece of work, and safe repeats. */
export class Transport {
  readonly #base: string;
  readonly #timing;
  readonly #stream: StreamTransport | undefined;
  readonly #information: string | undefined;
  readonly #tokens: TokenSource | undefined;
  #stop = createController();
  readonly #open = new Set<OpenCall>();
  /** Calls with a file that have not ended. */
  uploads = 0;

  constructor(base: string, information: string | undefined, tokens: TokenSource | undefined, options: CallOptions & Pick<ClientOptions, 'liveTransport'> = {}) {
    if (typeof options.liveTransport === 'function') this.#stream = options.liveTransport;
    this.#timing = timing(options);
    this.#base = base;
    this.#information = information;
    this.#tokens = tokens;
  }

  /** Ends every running call with this error and forgets all keys. Later calls work again. */
  stop(error: PortaqorError): void {
    this.#open.clear();
    this.#stop.abort(error);
    this.#stop = createController();
  }

  /** Validate before Headers can trim or coerce a key and change which work the caller can recover. */
  validateKey(key: string | undefined, jobKey?: string): void {
    if (key === undefined) return;
    if (!isJobKey(key, !this.#tokens || jobKey !== undefined)) throw invalid('Invalid key.');
  }

  /** Runs a call to its end, with safe repeats. */
  async call<T>(request: Request, limits: CallLimits, read: Read<T>): Promise<T> {
    const { signal } = limits;
    checkAbort(signal);
    const options = timing(limits);
    this.validateKey(request.key, request.jobKey);
    const started = now();
    const open = request.json !== undefined ? this.#takeKey(request, started) : undefined;
    if (request.file) {
      request.onUploadProgress = limits.onUploadProgress;
      this.uploads++;
    }
    let keep = false;
    try {
      request.key ??= open?.key;
      return await this.#bounded(request, signal, read, options, started);
    } catch (error) {
      const code = signal?.aborted ? undefined : codeOf(error);
      const lost = isLost(request, error);
      if (open) keep = keepKey(open, request, lost, code);
      throw withOutcome(request, lost, code, error);
    } finally {
      if (request.file) this.uploads--;
      if (open) {
        open.running--;
        if (keep) open.touched = now();
        else this.#open.delete(open);
      }
    }
  }

  /** Sends one request. A refused token is replaced once, because the server refuses it before it does anything. */
  async send(request: Request, signal: AbortSignal, checkTime?: () => void): Promise<Response> {
    const tokens = request.jobKey === undefined ? this.#tokens : undefined;
    for (let repeated = false; ; repeated = true) {
      checkAbort(signal);
      const token = tokens && (await orAborted(tokens.get(times.tokenForCall), signal));
      checkTime?.();
      request.checkExpiry?.();
      let response: Response;
      try {
        response = await this.#dispatch(request, token, signal);
      } catch {
        checkAbort(signal);
        throw unreachable();
      }
      if (signal.aborted) {
        void response.body?.cancel().catch(() => undefined);
        throw signal.reason;
      }
      if (response.ok) {
        return response;
      }
      request.pending = false;
      if (response.status !== 401 || !token) {
        throw await readError(response);
      }
      tokens?.discard(token);
      if (repeated) throw await readError(response);
      await response.body?.cancel();
    }
  }

  #dispatch(request: Request, token: string | undefined, signal: AbortSignal): Promise<Response> {
    const content = this.#content(request, token);
    if (request.sending && request.key) {
      request.sending(request.key);
      delete request.sending;
      checkAbort(signal);
    }
    request.pending = true;
    if (this.#stream && request.path === '/events') {
      return this.#stream(this.#base, content.headers, request.json!, signal);
    }
    const url = this.#base + request.path;
    const init: RequestInit = {
      ...content,
      mode: 'cors',
      // No `cache` here: Chromium would then also ask for permission (CORS) before every single call.
      // The server forbids storing its answers.
      credentials: 'omit',
      redirect: 'error',
      signal,
    };
    return request.file && request.onUploadProgress
      ? sendFile(url, init, request.file, request.onUploadProgress) : fetch(url, init);
  }

  /** The deadline and the slow warning belong to the call, including token renewal and backoff. */
  async #bounded<T>(request: Request, signal: AbortSignal | undefined, read: Read<T>,
    options: ReturnType<typeof timing>, started: Moment): Promise<T> {
    const defaults = this.#timing;
    const { total = defaults.total, attempt = defaults.attempt, retry = defaults.retry ?? true,
      slow = defaults.slow ?? times.slow, onSlow = defaults.onSlow } = options;
    const deadline = createController();
    const signals = [this.#stop.signal, deadline.signal];
    if (signal) signals.push(signal);
    const clock: Clock = {
      stop: AbortSignal.any(signals),
      started,
      limit: total ?? (request.file ? Infinity : times.call),
      attempt, retry,
      allowLongDownload: total === undefined,
      downloading: false,
    };
    const timer = Number.isFinite(clock.limit) ? setTimeout(() => {
      if (!clock.downloading) deadline.abort(unreachable());
    }, clock.limit) : undefined;
    const warning = onSlow ? setTimeout(() => { void Promise.resolve().then(onSlow).catch(report); }, slow) : undefined;
    try {
      return await this.#repeat(request, read, clock);
    } finally {
      clearTimeout(timer);
      clearTimeout(warning);
    }
  }

  async #repeat<T>(request: Request, read: Read<T>, clock: Clock): Promise<T> {
    const { stop, started } = clock;
    let previous: PortaqorError | undefined;
    // Timers can pause for days, including while a token is being renewed. Never send
    // old work automatically beyond the window in which we reuse its key.
    const checkTime = () => {
      const elapsed = since(started);
      if (elapsed >= clock.limit) throw unreachable();
      if (elapsed >= times.keepKey || (previous?.code === 'in_progress' && elapsed >= times.inProgress)) {
        throw previous ?? unreachable();
      }
    };
    for (let failures = 0; ; ) {
      try {
        checkAbort(stop);
        return await this.#once(request, clock, read, checkTime);
      } catch (error) {
        checkAbort(stop);
        if (!(error instanceof PortaqorError)) {
          throw error;
        }
        // A suspension can interrupt either a short transport retry or a longer wait in Live.
        if (error.retryAfter) request.defer?.(error.retryAfter);
        previous = error;
        checkTime();
        const wait = retryDelay(request, clock, error, failures);
        if (error.code !== 'in_progress') failures++;
        await sleep(wait, stop);
        checkTime();
      }
    }
  }

  /** Waits between two calls. Ends at once, like a call, when the session does. */
  rest(milliseconds: number, signal: AbortSignal | undefined): Promise<void> {
    const stop = this.#stop.signal;
    return sleep(milliseconds, signal ? AbortSignal.any([signal, stop]) : stop);
  }

  async #once<T>(request: Request, clock: Clock, read: Read<T>, checkTime: () => void): Promise<T> {
    const silence = clock.attempt === undefined ? undefined : createController();
    const signal = silence ? AbortSignal.any([clock.stop, silence.signal]) : clock.stop;
    const timer = silence ? setTimeout(() => silence.abort(), clock.attempt) : undefined;
    const exchange = async () => {
      const response = await this.send(request, signal, checkTime);
      checkAbort(signal);
      clock.downloading = clock.allowLongDownload && isFile(response);
      const result = await read(response, request.key);
      checkAbort(signal);
      if (!clock.downloading && since(clock.started) >= clock.limit) throw unreachable();
      return result;
    };
    try {
      // A stalled response reader may ignore the fetch signal.
      return await orAborted(exchange(), signal);
    } catch (error) {
      throw error instanceof PortaqorError ? error : unreachable();
    } finally {
      clock.downloading = false;
      clearTimeout(timer);
    }
  }

  #content(request: Request, token: string | undefined): RequestInit & { headers: Headers } {
    const headers = new Headers({ 'Portaqor-Client': version, Accept: request.accept ?? 'application/json' });
    if (token) headers.set('Authorization', `Bearer ${token}`);
    if (request.jobKey !== undefined) headers.set('Portaqor-Job-Key', request.jobKey);
    if (request.key !== undefined) headers.set('Idempotency-Key', request.key);
    if (this.#information !== undefined) headers.set('Portaqor-Info', this.#information);
    if (request.json === undefined) {
      return { method: 'GET', headers };
    }
    if (!request.file) {
      headers.set('Content-Type', 'application/json');
      return { method: 'POST', headers, body: request.json };
    }
    // The server decides from `input` before it reads the file, so the order is part of the contract.
    const form = new FormData();
    form.append('input', new Blob([request.json], { type: 'application/json' }));
    form.append('file', request.file);
    return { method: 'POST', headers, body: form };
  }

  /** A double click, or a second try after a lost connection, sends the same content: it gets the same key. */
  #takeKey(request: Request, touched: Moment): OpenCall {
    // Explicit keys identify work themselves, including after a file is selected again.
    const id = `${request.path}\n${request.jobKey ?? ''}\n${request.key === undefined ? request.json : '#' + request.key}`;
    const file = request.key === undefined ? request.file : undefined;
    // Compare every retained key to the same instant, even after a long offline period.
    let call: OpenCall | undefined;
    for (const other of this.#open) {
      if (!other.running && since(other.touched, touched) >= times.keepKey) this.#open.delete(other);
      else if (other.id === id && other.file === file) call = other;
    }
    if (!call) {
      call = { id, file, key: request.key ?? newKey(), running: 0, uncertain: false, touched };
      this.#open.add(call);
    }
    call.running++;
    return call;
  }

  /** A job lookup can confirm an earlier call whose answer never reached the page. */
  recovered(type: string, key: string): void {
    for (const call of this.#open) {
      if (call.key === key && call.id.startsWith(`/jobs/${type}\n`)) this.#open.delete(call);
    }
  }
}

/** An uncertain call or a rate limit may require the same key even after a refusal. */
function keepKey(open: OpenCall, request: Request, lost: boolean, code: string | undefined): boolean {
  if (lost) open.uncertain = true;
  request.uncertain ||= open.uncertain || open.running > 1;
  if (code === 'outcome_unknown' || code === 'already_done') return false;
  return request.uncertain || code === 'limited' || code === 'unavailable';
}

/** The same error ends all calls of a session. Only each call knows whether something of it had been sent. */
function withOutcome(request: Request, lost: boolean, code: string | undefined, error: unknown): unknown {
  if (!code) return error;
  const outcome = request.json !== undefined && (lost || request.uncertain) ? 'unknown' : 'not_done';
  const { message, ...details } = error as PortaqorError;
  return details.outcome === outcome ? error : new PortaqorError(code, message, { ...details, outcome });
}

/** The last attempt has left and nobody knows what became of it. Before the first send this is never so. */
function isLost({ pending }: Request, error: unknown): boolean {
  return pending || (pending === false && (error as Partial<PortaqorError>).outcome === 'unknown');
}

/** A missing JSON string would turn a POST into a GET. */
export function encodeInput(input: unknown): string {
  try {
    const json = JSON.stringify(input);
    if (json !== undefined) return json;
  } catch {
    // Cycles and bigint values cannot be sent as JSON either.
  }
  throw invalid('Invalid JSON input.');
}

export function isJobKey(value: unknown, visitor = true): value is string {
  return typeof value === 'string' && (visitor ? /^[\w-]{43}$/ : /^[\w-]{16,128}$/).test(value);
}

/** A new idempotency key: 32 random bytes, as public visitors need them. */
export function newKey(): string {
  return randomText(32);
}

function unreachable(): PortaqorError {
  return new PortaqorError('network', 'Portaqor unavailable.');
}

/** Determine the next delay or preserve the server's refusal when no retry fits. */
function retryDelay(request: Request, clock: Clock, error: PortaqorError, failures: number): number {
  // The queue owns retries so that a server delay and the expiry also survive navigation.
  const told = (error.retryAfter ?? 0) * 1000;
  if (request.checkExpiry || !clock.retry || told > times.retryAfter) throw error;
  let delay = times.retry;
  if (error.code !== 'in_progress') {
    const temporary = error.code === 'network' || (error.code === 'unavailable' && error.retryAfter !== undefined);
    if (!temporary || failures >= 3) throw error;
    delay *= 2 ** failures;
    delay += jitter(delay);
  }
  const wait = Math.max(told, delay);
  if (told && wait >= clock.limit - since(clock.started)) throw error;
  if (isLost(request, error)) request.uncertain = true;
  return wait;
}

/** Reads a JSON result. Undefined means that the work was done by an earlier attempt whose result is not kept. */
export async function readResult(response: Response): Promise<unknown> {
  if (response.status === 204) {
    return undefined;
  }
  if (!isJson(response)) {
    await response.body?.cancel();
    throw new PortaqorError('failed', 'Expected JSON.', { status: response.status });
  }
  // A body that breaks off throws here and counts as a lost connection.
  const result: unknown = await response.json();
  return isAlreadyDone(result) ? undefined : result;
}

/** Like {@link readResult}, for answers that must have a content. */
export async function readRecord(response: Response): Promise<Record<string, unknown>> {
  const result = await readResult(response);
  if (result === undefined) {
    throw problemError({ code: 'already_done' }, response);
  }
  return asRecord(result);
}

/** A file always comes as an attachment, also when it is a JSON file. */
export function isFile(response: Response): boolean {
  return response.headers.has('Content-Disposition');
}

/** An operation may have a result member named `code`, so the whole shape must be that of a problem. */
function isAlreadyDone(result: unknown): boolean {
  const record = asRecord(result);
  return record['code'] === 'already_done' && Object.keys(record).every(name => /^(type|title|status|code|reference)$/.test(name));
}
