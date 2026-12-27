import { asRecord, isJson, PortaqorError, problemError, readError } from './errors.ts';
import { now, orAborted, since, sleep, times, type Moment } from './time.ts';
import type { TokenSource } from './token.ts';
import { randomText } from './token.ts';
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
  /** Once, after sign-in and before the first send. */
  sending?: (key: string) => void;
  /** A retry or sibling may already have done this work despite a refusal. */
  uncertain?: boolean;
}

/** Reads an answer. It also gets the key that the call was sent with. */
export type Read<T> = (response: Response, key: string | undefined) => Promise<T>;

export interface CallLimits {
  signal?: AbortSignal | undefined;
  /** Seconds without an answer after which the call counts as lost. */
  timeout?: number | undefined;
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
  readonly #information: string | undefined;
  readonly #tokens: TokenSource | undefined;
  #stop = new AbortController();
  #open: OpenCall[] = [];

  constructor(base: string, information: string | undefined, tokens: TokenSource | undefined) {
    this.#base = base;
    this.#information = information;
    this.#tokens = tokens;
  }

  /** Ends every running call with this error and forgets all keys. Later calls work again. */
  stop(error: PortaqorError): void {
    this.#open = [];
    this.#stop.abort(error);
    this.#stop = new AbortController();
  }

  /** Validate before Headers can trim or coerce a key and change which work the caller can recover. */
  validateKey(key: string | undefined, jobKey?: string): void {
    if (key === undefined) return;
    if (!isJobKey(key, !this.#tokens || jobKey !== undefined)) throw new PortaqorError('invalid', 'Invalid idempotency key.');
  }

  /** Runs a call to its end, with safe repeats. */
  async call<T>(request: Request, limits: CallLimits, read: Read<T>): Promise<T> {
    limits.signal?.throwIfAborted();
    this.validateKey(request.key, request.jobKey);
    const open = request.json !== undefined && request.key === undefined ? this.#takeKey(request) : undefined;
    let settled = true;
    try {
      request.key ??= open?.key;
      return await this.#repeat(request, limits, read);
    } catch (error) {
      // Even after a lost response, outcome_unknown is final for this key.
      const code = !limits.signal?.aborted && error instanceof PortaqorError ? error.code : undefined;
      settled = code === 'outcome_unknown';
      if (open && !request.sending) {
        if (request.uncertain || !code || uncertainCodes.has(code)) {
          open.uncertain = true;
        }
        request.uncertain = open.uncertain || open.running > 1;
      }
      throw error;
    } finally {
      if (open) {
        this.#releaseKey(open, settled);
      }
    }
  }

  /** Sends one request. A refused token is replaced once, because the server refuses it before it does anything. */
  async send(request: Request, signal: AbortSignal, checkTime?: () => void): Promise<Response> {
    const tokens = request.jobKey === undefined ? this.#tokens : undefined;
    for (let repeated = false; ; repeated = true) {
      signal.throwIfAborted();
      const token = tokens && (await orAborted(tokens.get(times.tokenForCall), signal));
      checkTime?.();
      let response: Response;
      try {
        const content = this.#content(request, token);
        if (request.sending && request.key) {
          request.sending(request.key);
          delete request.sending;
          signal.throwIfAborted();
        }
        response = await fetch(this.#base + request.path, {
          ...content,
          mode: 'cors',
          // No `cache` here: Chromium would then also ask for permission (CORS) before every single call.
          // The server forbids storing its answers.
          credentials: 'omit',
          redirect: 'error',
          signal,
        });
      } catch {
        signal.throwIfAborted();
        throw unreachable();
      }
      if (signal.aborted) {
        void response.body?.cancel().catch(() => undefined);
        throw signal.reason;
      }
      if (response.ok) {
        return response;
      }
      if (response.status !== 401 || !token) {
        throw await readError(response);
      }
      tokens?.discard(token);
      if (repeated) throw await readError(response);
      await response.body?.cancel();
    }
  }

  async #repeat<T>(request: Request, limits: CallLimits, read: Read<T>): Promise<T> {
    const stop = limits.signal ? AbortSignal.any([limits.signal, this.#stop.signal]) : this.#stop.signal;
    const started = now();
    let previous: PortaqorError | undefined;
    // Timers can pause for days, including while a token is being renewed. Never send
    // old work automatically beyond the window in which we reuse its key.
    const checkTime = () => {
      const elapsed = since(started);
      if (elapsed >= times.keepKey || (previous?.code === 'in_progress' && elapsed >= times.inProgress)) {
        throw previous ?? unreachable();
      }
    };
    for (let failures = 0; ; ) {
      try {
        stop.throwIfAborted();
        return await this.#once(request, limits.timeout, stop, read, checkTime);
      } catch (error) {
        stop.throwIfAborted();
        if (!(error instanceof PortaqorError)) {
          throw error;
        }
        // A suspension can interrupt either a short transport retry or a longer wait in Live.
        if (error.retryAfter) request.defer?.(error.retryAfter);
        previous = error;
        checkTime();
        const wait = retryDelay(error, failures);
        if (wait === undefined) {
          throw error;
        }
        // A failed sign-in before the first send cannot have started a remembered job.
        if (!request.sending) request.uncertain = true;
        if (error.code !== 'in_progress') {
          failures++;
        }
        await sleep(wait, stop);
        checkTime();
      }
    }
  }

  async #once<T>(
    request: Request,
    timeout: number | undefined,
    stop: AbortSignal,
    read: Read<T>,
    checkTime: () => void,
  ): Promise<T> {
    const silence = new AbortController();
    // The length of an upload says nothing about the server, so a call with a file has no limit by default.
    const limit = timeout === undefined ? (request.file ? undefined : times.call) : timeout * 1000;
    const timer = limit === undefined ? undefined : setTimeout(() => silence.abort(), limit);
    try {
      const signal = AbortSignal.any([stop, silence.signal]);
      const response = await this.send(request, signal, checkTime);
      if (!isJson(response) || isFile(response)) {
        // A download may take as long as it needs once it has started.
        clearTimeout(timer);
      }
      const result = await read(response, request.key);
      signal.throwIfAborted();
      return result;
    } catch (error) {
      // Whatever is not an answer is a lost connection: the silence, or a body that broke off.
      throw error instanceof PortaqorError ? error : unreachable();
    } finally {
      clearTimeout(timer);
    }
  }

  #content(request: Request, token: string | undefined): RequestInit {
    const headers = new Headers({ 'Portaqor-Client': version, Accept: request.accept ?? 'application/json' });
    const optional = {
      Authorization: token && `Bearer ${token}`,
      'Portaqor-Job-Key': request.jobKey,
      'Idempotency-Key': request.key,
      'Portaqor-Info': this.#information,
    };
    for (const [name, value] of Object.entries(optional)) {
      if (value !== undefined) {
        headers.set(name, value);
      }
    }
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
  #takeKey(request: Request): OpenCall {
    const id = `${request.path}\n${request.jobKey ?? ''}\n${request.json}`;
    this.#open = this.#open.filter(call => call.running > 0 || since(call.touched) < times.keepKey);
    let call = this.#open.find(other => other.id === id && other.file === request.file);
    if (!call) {
      call = { id, file: request.file, key: newKey(), running: 0, uncertain: false, touched: now() };
      this.#open.push(call);
    }
    // A saved start stays unresolved until the page receives its ID or looks it up.
    if (!call.running && !request.sending) call.uncertain = false;
    call.running++;
    return call;
  }

  #releaseKey(call: OpenCall, settled: boolean): void {
    call.running--;
    call.touched = now();
    // A refusal says nothing about a sibling still running
    // or interrupted, no matter which response arrived first.
    if (settled || (!call.running && !call.uncertain)) {
      this.#open = this.#open.filter(other => other !== call);
    }
  }

  /** A job lookup can confirm an earlier call whose answer never reached the page. */
  recovered(type: string, key: string): void {
    this.#open = this.#open.filter(other => other.key !== key || !other.id.startsWith(`/jobs/${type}\n`));
  }
}

/** After these, and after an abort, the work may be done or still to do. Only the same key tells the server so. */
const uncertainCodes = new Set<string>(['network', 'in_progress', 'unavailable', 'limited']);

/** A missing JSON string would turn a POST into a GET. */
export function encodeInput(input: unknown): string {
  try {
    const json = JSON.stringify(input);
    if (json !== undefined) return json;
  } catch {
    // Cycles and bigint values cannot be sent as JSON either.
  }
  throw new PortaqorError('invalid', 'The input cannot be sent as JSON.');
}

export function isJobKey(value: unknown, visitor = true): value is string {
  return typeof value === 'string' && (visitor ? /^[\w-]{43}$/ : /^[\w-]{16,128}$/).test(value);
}

/** A new idempotency key: 32 random bytes, as public visitors need them. */
export function newKey(): string {
  return randomText(32);
}

function unreachable(): PortaqorError {
  return new PortaqorError('network', 'Portaqor could not be reached.');
}

/** Milliseconds until the same request may be sent again, or undefined when it must not be repeated. */
function retryDelay(error: PortaqorError, failures: number): number | undefined {
  const told = (error.retryAfter ?? 0) * 1000;
  if (told > times.retryAfter) {
    return undefined;
  }
  if (error.code === 'in_progress') {
    return Math.max(told, times.retry);
  }
  const temporary = error.code === 'network' || (error.code === 'unavailable' && error.retryAfter !== undefined);
  return temporary && failures < 3 ? Math.max(told, times.retry * 2 ** failures * (1 + Math.random())) : undefined;
}

/** Reads a JSON result. Undefined means that the work was done by an earlier attempt whose result is not kept. */
export async function readResult(response: Response): Promise<unknown> {
  if (response.status === 204) {
    return undefined;
  }
  if (!isJson(response)) {
    await response.body?.cancel();
    throw new PortaqorError('failed', 'The answer is not JSON.', { status: response.status });
  }
  // A body that breaks off throws here and counts as a lost connection.
  const result: unknown = JSON.parse(await response.text());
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

const problemMembers = new Set(['type', 'title', 'status', 'code', 'reference']);

/** An operation may have a result member named `code`, so the whole shape must be that of a problem. */
function isAlreadyDone(result: unknown): boolean {
  const record = asRecord(result);
  return record['code'] === 'already_done' && Object.keys(record).every(name => problemMembers.has(name));
}
