import { checkAbort } from './time.ts';
import type { PortaqorClient } from './client.ts';
import { asRecord, codeOf, invalid, PortaqorError } from './errors.ts';
import type { CallLimits, Read, Request } from './transport.ts';
import { encodeInput, isJobKey, readRecord } from './transport.ts';
import type { CallOptions, FollowHandlers, JobState, JobStateName, WorkOptions } from './types.ts';

type Owner = Pick<PortaqorClient, 'follow'> & Partial<Pick<PortaqorClient, 'forgetJob'>>;

/** How a job sends its calls. */
export type JobCall = <T>(request: Request, limits: CallLimits, read: Read<T>) => Promise<T>;

const finalStates = new Set<string>(['succeeded', 'partly_succeeded', 'failed', 'cancelled', 'denied'] satisfies JobStateName[]);
export const jobId = /^[\da-f]{8}(-[\da-f]{4}){3}-[\da-f]{12}$/i;

/** Validate the fields that identify a job and order its updates before trusting a read or a live event. */
export function isJobState(value: unknown): value is JobState {
  const { id, version, state } = asRecord(value);
  return typeof id === 'string' && jobId.test(id)
    && typeof version === 'number' && Number.isSafeInteger(version) && version >= 0
    && typeof state === 'string' && (state === 'queued' || state === 'running' || state === 'waiting' || finalStates.has(state));
}

/** True when a job in this state never changes again by itself. */
export function isFinal(state: JobStateName): boolean {
  return finalStates.has(state);
}

/** One job. Creating it sends nothing. */
export class Job<TResult = unknown, TInputs = Record<string, unknown>, TData = unknown> {
  /** ID of the job. */
  readonly id: string;
  /**
   * Key of a visitor's job, otherwise undefined. Whoever has it can read, answer and cancel the job, so keep it as
   * carefully as the result.
   */
  readonly key: string | undefined;
  /** True when `startJob` started nothing, because this job was running already. */
  readonly existing: boolean;
  readonly #client: Owner;
  readonly #call: JobCall;
  #slot: string | undefined;

  /** @internal */
  constructor(client: Owner, call: JobCall, id: string, key: string | undefined, existing = false) {
    if (typeof id !== 'string' || !jobId.test(id)) {
      throw invalid('Invalid job ID.');
    }
    if (key !== undefined && !isJobKey(key)) {
      throw invalid('Invalid job key.');
    }
    this.#client = client;
    this.#call = call;
    this.id = id.toLowerCase();
    this.key = key;
    this.existing = existing;
  }

  /** @internal A visitor's key must never be forwarded to another client's backend. */
  belongsTo(client: Owner): boolean {
    return this.#client === client;
  }

  /** @internal A refused job may have expired while the page was away. */
  rememberedAs(name: string): this {
    this.#slot = name;
    return this;
  }

  #refused(): void {
    if (this.#slot !== undefined) this.#client.forgetJob?.(this.#slot, this);
  }

  /** Reads the current state. */
  async state(options: CallOptions = {}): Promise<JobState<TResult, TData>> {
    let state: unknown;
    try {
      state = await this.#call({ path: `/jobs/${this.id}`, jobKey: this.key }, options, readRecord);
    } catch (error) {
      if (!options.signal?.aborted && codeOf(error) === 'denied') this.#refused();
      throw error;
    }
    if (!isJobState(state) || state.id !== this.id) {
      throw new PortaqorError('failed', 'Unexpected job.');
    }
    return state as JobState<TResult, TData>;
  }

  /** Answers a job that waits for this input. An answer that comes early is kept. */
  async sendInput<TName extends keyof TInputs & string>(name: TName, value: TInputs[TName], options: Omit<WorkOptions, 'file'> = {}): Promise<void> {
    await this.#send('input', { name, value }, options);
  }

  /** Asks the job to stop. Its state shows when it has. */
  async cancel(options: CallOptions = {}): Promise<void> {
    await this.#send('cancel', {}, options);
  }

  /**
   * Follows the job until it ends and returns its final state, also when the job failed or was cancelled.
   * Use onMessage for site broadcasts and contact messages while the job is followed, and onMode to show an outage.
   * Rejects only when the page cannot follow the job any longer.
   */
  finished(
    onState?: (state: JobState<TResult, TData>) => void,
    options: { signal?: AbortSignal | undefined; onMessage?: FollowHandlers['onMessage']; onMode?: FollowHandlers['onMode'] } = {},
  ): Promise<JobState<TResult, TData>> {
    const { signal, onMessage, onMode } = options;
    return new Promise<JobState<TResult, TData>>((resolve, reject) => {
      checkAbort(signal);
      const subscription = this.#client.follow(
        { jobs: [this] },
        {
          ...(onMessage && { onMessage }),
          ...(onMode && { onMode }),
          onJob: state => {
            const current = state as JobState<TResult, TData>;
            if (isFinal(current.state)) {
              end();
              resolve(current);
            }
            return onState?.(current);
          },
          onRefused: () => {
            end();
            this.#refused();
            reject(new PortaqorError('denied', 'Job refused.', { status: 403 }));
          },
          onEnd: error => {
            end();
            reject(error);
          },
        },
      );
      const abort = () => {
        end();
        reject(signal?.reason);
      };
      const end = () => {
        subscription.close();
        signal?.removeEventListener('abort', abort);
      };
      signal?.addEventListener('abort', abort);
    });
  }

  async #send(action: string, input: unknown, options: Omit<WorkOptions, 'file'>): Promise<void> {
    const { key, ...limits } = options;
    const path = `/jobs/${this.id}/${action}`;
    await this.#call({ path, json: encodeInput(input), jobKey: this.key, key }, limits, async response => {
      await response.body?.cancel();
    });
  }
}
