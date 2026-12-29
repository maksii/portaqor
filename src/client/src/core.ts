import type { Client as FullClient } from './client.ts';
import { BaseClient } from './connection.ts';
import type { ContractShape, StartJob } from './contract.ts';
import { invalid } from './errors.ts';
import type { ClientOptions as Options, FollowHandlers, Following, Topics as AllTopics, WorkOptions } from './types.ts';

export type { ClientEvents } from './client.ts';
export type { ContractShape, JobEnded, JobName, JobOf, MessageName, MessageOf, ScopeName, StateName } from './contract.ts';
export { PortaqorError } from './errors.ts';
export type { ErrorAction, ErrorCode, ErrorDetails, ErrorOutcome } from './errors.ts';
export { saveFile } from './files.ts';
export { isFinal } from './job.ts';
export type { Job } from './job.ts';
export { newKey } from './transport.ts';
export type {
  CallOptions, Change, FollowHandlers, Following, JobsOptions, JobState, JobStateName, LiveMode, Message,
  RecordReference, RefusedTopic, Scope, ShownJob, ShownJobs, StreamTransport, TokenRequest, WorkOptions,
} from './types.ts';
export { version } from './version.ts';

/** The core keeps no tab data and does not claim active-tab notifications. */
export type ClientOptions = Omit<Options, 'jobStorage' | 'queueStorage' | 'onQueueResult' | 'onStorageError' | 'revealJobNamesBeforeSignIn'>;
export type Topics<TContract = unknown> = Omit<AllTopics<TContract>, 'notifications'>;

export interface Client<TContract = {}> extends Pick<FullClient<TContract>,
  'contract' | 'run' | 'download' | 'uploading' | 'job' | 'jobs' | 'close' | 'endSession' | keyof EventTarget> {
  readonly startJob: StartJob<TContract, WorkOptions>;
  follow(topics: Topics<TContract>, handlers: FollowHandlers<TContract>): Following;
}

/** Operations, files, jobs, presence and live events without mounted views or persistent storage. */
export function createClient<TContract extends ContractShape = {}>(options: ClientOptions): Client<TContract> {
  const full: Options = options;
  if (full.jobStorage || full.queueStorage || full.onQueueResult || full.onStorageError || full.revealJobNamesBeforeSignIn) {
    throw invalid('Tab storage requires the full client.');
  }
  const client: Client = new BaseClient(options);
  return client as unknown as Client<TContract>;
}
