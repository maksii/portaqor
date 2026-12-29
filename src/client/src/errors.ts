/** Every reason for which a call can fail. The first group comes from Portaqor, the second from this client. */
export type ErrorCode =
  | 'invalid'
  | 'sign_in'
  | 'denied'
  | 'conflict'
  | 'in_progress'
  | 'outcome_unknown'
  | 'too_large'
  | 'wrong_type'
  | 'key_reused'
  | 'limited'
  | 'unavailable'
  | 'failed'
  | 'already_done'
  // Made by this client
  | 'network'
  | 'configuration'
  | 'other_user'
  | 'idle'
  | 'closed'
  | 'expired';

/**
 * Whether the work of a failed call may have been done. `not_done` is certain. `unknown` means that nobody can tell from this error:
 * the answer was lost, also when a repetition was refused later, or the server stopped in the middle.
 */
export type ErrorOutcome = 'not_done' | 'unknown';

/**
 * What a page can offer. `retry`: the same call with the same input, which is never done twice, because the client keeps its key for
 * 10 minutes. `reload`: read the current state before anything else. `none`: nothing that the user can do here.
 */
export type ErrorAction = 'retry' | 'sign_in' | 'reload' | 'fix_input' | 'none';

/** Details of a {@link PortaqorError}. */
export interface ErrorDetails {
  /** HTTP status, or 0 when there was no answer. */
  status?: number;
  /** Reference that staff can search for. */
  reference?: string | undefined;
  /** Input fields that were refused, each with its messages. */
  fields?: Record<string, string[]>;
  /** Seconds to wait before the next attempt. */
  retryAfter?: number | undefined;
  /** Reason that your backend chose. */
  reason?: string | undefined;
  /** Data that your backend added to the reason. */
  details?: unknown;
  /** Whether the work may have been done. By default the code decides. */
  outcome?: ErrorOutcome;
}

/** A code that is missing here is new or says nothing: its outcome is unknown, and there is nothing to offer. */
const actions = new Map<string, ErrorAction>([
  ['network', 'retry'],
  ['limited', 'retry'],
  ['unavailable', 'retry'],
  ['in_progress', 'retry'],
  ['idle', 'retry'],
  ['conflict', 'reload'],
  ['outcome_unknown', 'reload'],
  ['already_done', 'reload'],
  ['other_user', 'reload'],
  ['invalid', 'fix_input'],
  ['too_large', 'fix_input'],
  ['wrong_type', 'fix_input'],
  ['sign_in', 'sign_in'],
  ['denied', 'none'],
  ['key_reused', 'none'],
  ['configuration', 'none'],
  ['closed', 'none'],
  ['expired', 'none'],
]);
const unknown = new Set(['network', 'in_progress', 'outcome_unknown', 'already_done']);

/**
 * The error of every failed call.
 *
 * Decide by `code`, `reason`, `outcome` and `action`, never by `message`. All texts come from outside the page: show them with
 * `textContent`.
 */
export class PortaqorError extends Error {
  /** Why the call failed. A newer server may send a code that is not in the list. */
  declare readonly code: ErrorCode | (string & {});
  /** HTTP status, or 0 when there was no answer. */
  declare readonly status: number;
  /** Reference that staff can search for, when the server gave one. */
  declare readonly reference: string | undefined;
  /** Input fields that were refused, each with its messages. Empty for every code but `invalid`. */
  declare readonly fields: Readonly<Record<string, string[]>>;
  /** Seconds to wait before the next attempt, when the server gave a time. */
  declare readonly retryAfter: number | undefined;
  /** Reason that your backend chose, such as `lines_closed`. */
  declare readonly reason: string | undefined;
  /** Data that your backend added to the reason. Missing above 4 KB. */
  declare readonly details: unknown;
  /** Whether the work may have been done. */
  declare readonly outcome: ErrorOutcome;
  /** What the page can offer now. */
  declare readonly action: ErrorAction;

  /** Creates an error. Pages only read errors; tests of a page may create them. */
  constructor(code: ErrorCode | (string & {}), message: string = code, details: ErrorDetails = {}) {
    super(message);
    let action = actions.get(code);
    // Without a waiting time the server cannot say that nothing has happened, and the same call would not run again.
    const stopped = code === 'unavailable' && details.retryAfter === undefined;
    if (stopped) action = 'reload';
    const outcome = !action || stopped || unknown.has(code) ? 'unknown' : 'not_done';
    Object.assign(this, { status: 0, fields: {}, outcome }, details, { name: 'PortaqorError', code, action: action ?? 'none' });
  }
}

/** Shows an error of the page like an uncaught one. Node has no function for this. */
export function report(error: unknown): void {
  if (typeof reportError === 'function') reportError(error);
  else console.error(error);
}

export function invalid(message: string): PortaqorError {
  return new PortaqorError('invalid', message);
}

/** Undefined for everything that is not an error of this client. */
export function codeOf(error: unknown): string | undefined {
  return error instanceof PortaqorError ? error.code : undefined;
}

/** The same request can succeed a moment later. */
export function isPassing(error: unknown): error is PortaqorError {
  return ['limited', 'network', 'unavailable'].includes(codeOf(error)!);
}

const codeOfStatus: Record<number, ErrorCode> = {
  400: 'invalid',
  401: 'sign_in',
  403: 'denied',
  409: 'conflict',
  413: 'too_large',
  415: 'wrong_type',
  422: 'key_reused',
  429: 'limited',
  // Without Portaqor's own answer these come from a proxy that did not reach it.
  502: 'network',
  503: 'network',
  504: 'network',
};

/** Reads an answer that is not a success. Anything unexpected still gives a usable error. */
export async function readError(response: Response): Promise<PortaqorError> {
  if (isJson(response)) return problemError(parseRecord(await response.text()), response);
  await response.body?.cancel();
  return problemError({}, response);
}

export function problemError(problem: Record<string, unknown>, response: Response): PortaqorError {
  const { code, title, reference, errors, reason, details } = problem;
  return new PortaqorError(
    asText(code) ?? codeOfStatus[response.status] ?? 'failed',
    asText(title),
    {
      status: response.status,
      reference: asText(reference),
      fields: readFields(errors),
      retryAfter: retryAfter(response),
      reason: asText(reason),
      details,
    },
  );
}

/** A delay in seconds or an HTTP date. Prefer the server's clock when the browser exposes it. */
export function retryAfter(response: Response): number | undefined {
  const value = response.headers.get('Retry-After');
  if (!value) return undefined;
  if (/^\d+$/.test(value)) return Number(value);
  if (!/^[a-z]{3}/i.test(value)) return undefined;
  const target = Date.parse(value);
  const server = Date.parse(response.headers.get('Date') ?? '');
  const start = Number.isFinite(server) ? server : Date.now();
  return Number.isFinite(target) ? Math.max(0, Math.ceil((target - start) / 1000)) : undefined;
}

function readFields(errors: unknown): Record<string, string[]> {
  return Object.fromEntries(
    Object.entries(asRecord(errors)).flatMap(([field, messages]) =>
      Array.isArray(messages) ? [[field, messages.filter(message => typeof message === 'string')]] : [],
    ),
  );
}

export function isJson(response: Response): boolean {
  return /^application\/([\w.-]+\+)?json\b/i.test(response.headers.get('Content-Type') ?? '');
}

export function asRecord(value: unknown): Record<string, unknown> {
  return typeof value === 'object' && value !== null ? (value as Record<string, unknown>) : {};
}

export function asText(value: unknown): string | undefined {
  return typeof value === 'string' ? value : undefined;
}

/** Empty for a text that is no JSON object. */
export function parseRecord(text: string): Record<string, unknown> {
  try {
    return asRecord(JSON.parse(text));
  } catch {
    return {};
  }
}
