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
  | 'closed';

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
}

/**
 * The error of every failed call.
 *
 * Decide by `code` and `reason`, never by `message`. All texts come from outside the page: show them with `textContent`.
 */
export class PortaqorError extends Error {
  /** Why the call failed. A newer server may send a code that is not in the list. */
  readonly code: ErrorCode | (string & {});
  /** HTTP status, or 0 when there was no answer. */
  readonly status: number;
  /** Reference that staff can search for, when the server gave one. */
  readonly reference: string | undefined;
  /** Input fields that were refused, each with its messages. Empty for every code but `invalid`. */
  readonly fields: Readonly<Record<string, string[]>>;
  /** Seconds to wait before the next attempt, when the server gave a time. */
  readonly retryAfter: number | undefined;
  /** Reason that your backend chose, such as `lines_closed`. */
  readonly reason: string | undefined;
  /** Data that your backend added to the reason. Missing above 4 KB. */
  readonly details: unknown;

  /** Creates an error. Pages only read errors; tests of a page may create them. */
  constructor(code: ErrorCode | (string & {}), message: string = code, details: ErrorDetails = {}) {
    super(message);
    this.name = 'PortaqorError';
    this.code = code;
    this.status = details.status ?? 0;
    this.reference = details.reference;
    this.fields = details.fields ?? {};
    this.retryAfter = details.retryAfter;
    this.reason = details.reason;
    this.details = details.details;
  }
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
  let problem: Record<string, unknown> = {};
  if (isJson(response)) {
    const text = await response.text();
    try {
      problem = asRecord(JSON.parse(text));
    } catch {
      // A broken body says no more than the status does.
    }
  } else {
    await response.body?.cancel();
  }
  return problemError(problem, response);
}

export function problemError(problem: Record<string, unknown>, response: Response): PortaqorError {
  const { code, title, reference, errors, reason, details } = problem;
  return new PortaqorError(
    typeof code === 'string' ? code : (codeOfStatus[response.status] ?? 'failed'),
    typeof title === 'string' ? title : undefined,
    {
      status: response.status,
      reference: typeof reference === 'string' ? reference : undefined,
      fields: readFields(errors),
      retryAfter: retryAfter(response),
      reason: typeof reason === 'string' ? reason : undefined,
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
