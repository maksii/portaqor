import type { Client } from './client.ts';
import { PortaqorError } from './errors.ts';
import type { CallLimits, Read, Request } from './transport.ts';
import { readRecord } from './transport.ts';
import type { CallOptions, FollowHandlers, JobState, JobStateName, WorkOptions } from './types.ts';

/** How a job sends its calls. */
export type JobCall = <T>(request: Request, limits: CallLimits, read: Read<T>) => Promise<T>;

const finalStates = new Set<JobStateName>(['succeeded', 'partly_succeeded', 'failed', 'cancelled', 'denied']);

/** True when a job in this state never changes again by itself. */
export function isFinal(state: JobStateName): boolean {
  return finalStates.has(state);
}

/** One job. Creating it sends nothing. */
export class Job<TResult = unknown> {
  /** ID of the job. */
  readonly id: string;
  /**
   * Key of a visitor's job, otherwise undefined. Whoever has it can read, answer and cancel the job, so keep it as
   * carefully as the result.
   */
  readonly key: string | undefined;
  readonly #client: Client;
  readonly #call: JobCall;

  /** @internal */
  constructor(client: Client, call: JobCall, id: string, key: string | undefined) {
    if (!/^[\da-f]{8}(-[\da-f]{4}){3}-[\da-f]{12}$/i.test(id)) {
      throw new PortaqorError('invalid', 'This is not a job ID.');
    }
    this.#client = client;
    this.#call = call;
    this.id = id.toLowerCase();
    this.key = key;
  }

  /** Reads the current state. */
  async state(options: CallOptions = {}): Promise<JobState<TResult>> {
    const state = await this.#call({ path: `/jobs/${this.id}`, jobKey: this.key }, options, readRecord);
    return state as unknown as JobState<TResult>;
  }

  /** Answers a job that waits for this input. An answer that comes early is kept. */
  async sendInput(name: string, value: unknown, options: Omit<WorkOptions, 'file'> = {}): Promise<void> {
    await this.#send('input', { name, value }, options);
  }

  /** Asks the job to stop. Its state shows when it has. */
  async cancel(options: CallOptions = {}): Promise<void> {
    await this.#send('cancel', {}, options);
  }

  /**
   * Follows the job until it ends and returns its final state, also when the job failed or was cancelled.
   * Use onMessage for site broadcasts and contact messages while the job is followed.
   * Rejects only when the page cannot follow the job any longer.
   */
  finished(
    onState?: (state: JobState<TResult>) => void,
    options: { signal?: AbortSignal | undefined; onMessage?: FollowHandlers['onMessage'] } = {},
  ): Promise<JobState<TResult>> {
    const { signal } = options;
    return new Promise<JobState<TResult>>((resolve, reject) => {
      signal?.throwIfAborted();
      const subscription = this.#client.follow(
        { jobs: [this] },
        {
          ...(options.onMessage && { onMessage: options.onMessage }),
          onJob: state => {
            const current = state as JobState<TResult>;
            if (isFinal(current.state)) {
              end();
              resolve(current);
            }
            onState?.(current);
          },
          onRefused: () => {
            end();
            reject(new PortaqorError('denied', 'This job cannot be followed.', { status: 403 }));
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
    await this.#call({ path, json: JSON.stringify(input), jobKey: this.key, key }, limits, async response => {
      await response.body?.cancel();
    });
  }
}
