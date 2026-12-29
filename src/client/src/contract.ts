import type { Job } from './job.ts';
import type { CallOptions, Conversation, ConversationOptions, JobOptions, JobStateName, Message, QueueOptions, ResumeOptions, Scope, WorkOptions } from './types.ts';

// Types only. A page gives the contract file of its host to `createClient<Contract>()`. A name or a property that the host does not have then
// fails the type check of the page. Without a contract every type below is the loose one.

/** What the contract file of a host can name. A section that is missing stays unchecked. */
export interface ContractShape {
  /** `input` and `result` of each operation. */
  operations?: object;
  /** `input` and `result` of each job type, its `progress` data, and the `inputs` that it can wait for. */
  jobs?: object;
  /** Names of the scopes. */
  scopes?: string;
  /** What pages send and receive in conversations on each opted-in scope. */
  conversations?: object;
  /** Data of each message type. */
  messages?: object;
  /** Announced state names. Generated entries have type `never` unless the host publishes a value type. */
  states?: object;
}

/**
 * Data of `job.ended`, the default message to the starter with `NotifyStarter`. The host can choose outcomes,
 * omit the record, code or reason individually, or choose another registered direct message named in the contract.
 * No input or job result is included.
 */
export interface JobEnded {
  jobId: string;
  /** Registered name of the job type. */
  type: string;
  /** The final state. */
  state: Exclude<JobStateName, 'queued' | 'running' | 'waiting'>;
  /** Why the job did not succeed. */
  code: string | null;
  /** Reason that your backend chose. */
  reason: string | null;
  /** The record of the job. */
  record: { table: string; id: string } | null;
}

type Names<T> = keyof T & string;
type Member<T, K extends string> = T extends { [P in K]: infer V } ? V : unknown;
/** An input that may be empty can be left out, like without a contract. */
type Arguments<TInput, TOptions> = {} extends TInput ? [input?: TInput, options?: TOptions] : [input: TInput, options?: TOptions];
/** Operations whose result is a file, or not known. */
type FileNames<T> = { [K in Names<T>]: File extends Member<T[K], 'result'> ? K : never }[Names<T>];

/** A job with the types of its registration. */
export type JobOf<T> = Job<Member<T, 'result'>, T extends { inputs: infer I } ? I : Record<string, unknown>, Member<T, 'progress'>>;

/** Names of the scopes. */
export type ScopeName<TContract> = TContract extends { scopes: infer S } ? S & string : string;

type Open<T> = (audience: 'all' | readonly string[], onChange?: (chat: T) => void, options?: ConversationOptions) => T;

/** A single mounted scope determines the conversation. Older contracts let callers name the type themselves. */
export type OpenConversation<TContract, TScopes> = TContract extends { conversations: infer C }
  ? [TScopes] extends [readonly [Scope<infer S>]]
    ? [S] extends [Names<C>] ? Open<Conversation<Member<C[S], 'data'>, Member<C[S], 'input'>>> : never
    : never
  : <T = unknown>(audience: 'all' | readonly string[], onChange?: (chat: Conversation<T>) => void, options?: ConversationOptions) => Conversation<T>;

/** Names of the job types. */
export type JobName<TContract> = TContract extends { jobs: infer J } ? Names<J> : string;

/** Names of the shared states. */
export type StateName<TContract> = TContract extends { states: infer S } ? Names<S> : string;

/** Data of each message type. Every host can send `job.ended`. */
type Messages<M> = M & ('job.ended' extends keyof M ? unknown : { 'job.ended': JobEnded });

/** Names of the message types. */
export type MessageName<TContract> = TContract extends { messages: infer M } ? Names<Messages<M>> : string;

/** Every message that the contract names. Its `type` tells which data it has. */
export type MessageOf<TContract> = TContract extends { messages: infer M }
  ? { [K in Names<Messages<M>>]: Message<Messages<M>[K], K> }[Names<Messages<M>>] : Message;

/** Type of {@link Client.run}. */
export type Run<TContract> = TContract extends { operations: infer O }
  ? <TName extends Names<O>>(name: TName, ...work: Arguments<Member<O[TName], 'input'>, WorkOptions>) => Promise<Member<O[TName], 'result'> | undefined>
  : <TResult = unknown>(name: string, input?: unknown, options?: WorkOptions) => Promise<TResult | undefined>;

/** Type of {@link Client.queue}. */
export type QueueWrite<TContract> = TContract extends { operations: infer O }
  ? <TName extends Names<O>>(name: TName, ...work: Arguments<Member<O[TName], 'input'>, QueueOptions>) => Promise<void>
  : (name: string, input?: unknown, options?: QueueOptions) => Promise<void>;

/** Type of {@link Client.download}. */
export type Download<TContract> = TContract extends { operations: infer O }
  ? <TName extends FileNames<O>>(name: TName, ...work: Arguments<Member<O[TName], 'input'>, CallOptions>) => Promise<File>
  : (name: string, input?: unknown, options?: CallOptions) => Promise<File>;

/** Type of {@link Client.startJob}. */
export type StartJob<TContract, TOptions = JobOptions> = TContract extends { jobs: infer J }
  ? <TName extends Names<J>>(type: TName, ...work: Arguments<Member<J[TName], 'input'>, TOptions>) => Promise<JobOf<J[TName]>>
  : <TResult = unknown>(type: string, input?: unknown, options?: TOptions) => Promise<Job<TResult>>;

/** Type of {@link Client.resumeJob}. The name of a saved job says nothing about its type, so name the type: `resumeJob<'order.copy'>('copy')`. */
export type ResumeJob<TContract> = TContract extends { jobs: infer J }
  ? <TName extends Names<J>>(name: string, options?: ResumeOptions | (() => void)) => Promise<JobOf<J[TName]> | undefined>
  : <TResult = unknown>(name: string, options?: ResumeOptions | (() => void)) => Promise<Job<TResult> | undefined>;

/** Type of {@link Client.job}. Name the type here too: `job<'order.copy'>(id)`. */
export type OpenJob<TContract> = TContract extends { jobs: infer J }
  ? <TName extends Names<J>>(id: string, key?: string) => JobOf<J[TName]>
  : <TResult = unknown>(id: string, key?: string) => Job<TResult>;
