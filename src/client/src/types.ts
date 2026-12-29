import type { JobName, MessageName, MessageOf, OpenConversation, ScopeName, StateName } from './contract.ts';
import type { PortaqorError } from './errors.ts';
import type { Job } from './job.ts';

// Workers that import the notification helper have no DOM Storage declaration.
export interface TabStorage {
  getItem(key: string): string | null;
  setItem(key: string, value: string): void;
  removeItem(key: string): void;
}

interface CallTiming {
  /** Total seconds for all attempts, including sign-in and retry delays. Defaults to 60 except for uploads and download bodies. */
  timeout?: number | undefined;
  /** Optional seconds per attempt within the total deadline. A lost attempt may be retried. */
  attemptTimeout?: number | undefined;
  /** Seconds before onSlow runs. Defaults to 5. */
  slowAfter?: number | undefined;
  /** Called once if still waiting. False disables a client-wide callback on this call. */
  onSlow?: false | (() => void) | undefined;
}

/** Trusted live transport. Receives the same credentials as a stream request. Use signalR from portaqor/browser. */
export type StreamTransport = (base: string, headers: Headers, body: string, signal: AbortSignal) => Promise<Response>;

/** Settings of {@link createClient}. */
export interface ClientOptions extends CallTiming {
  /** Address of Portaqor, for example `https://api.example.com`. */
  url: string;
  /** Name of this portal in Portaqor's configuration. */
  site: string;
  /**
   * Client ID that the portal has registered for Portaqor, in the same letter case as in Portaqor's configuration.
   * Leave it out on a page for visitors who are not signed in: the client then never asks for a token.
   */
  clientId?: string | undefined;
  /** Supply a Power Pages token from a trusted host instead of the local portal endpoint. Requires clientId. */
  tokenProvider?: ((request: TokenRequest) => Promise<string | null>) | undefined;
  /** Isolate sign-in checks and saved jobs for apps sharing one API, site and client ID. Use a stable, non-secret app name. */
  sessionScope?: string | undefined;
  /** False sends anonymous session-change hints. Defaults to true. Other tabs still recheck with their own provider. */
  tabSyncUserId?: boolean;
  /** True allows listing previous job names before sign-in. Defaults to false. */
  revealJobNamesBeforeSignIn?: boolean;
  /** False ignores input in same-origin frames when determining activity. */
  frameInput?: boolean;
  /** Seconds of inactivity before stopping token renewal. Defaults to 1800. */
  idleAfter?: number;
  /** False lets an idle page pause even while it follows a running job. */
  jobKeepsActive?: boolean;
  /** Seconds hidden before pausing live updates. Defaults to 30. Zero pauses immediately. */
  hiddenAfter?: number;
  /** False suppresses setPresence for all views. Following a counted scope can still announce membership. */
  presenceDetails?: boolean;
  /** Keep counted visits open when hidden. Defaults to true unless hiddenAfter is zero. */
  keepPresenceWhenHidden?: boolean;
  /** Use only streams, only polls, SignalR, or switch between streams and polls automatically (default). */
  liveTransport?: 'auto' | 'stream' | 'poll' | StreamTransport;
  /** Seconds between foreground live polls, 3 to 10. Defaults to 5. */
  pollInterval?: number;
  /** Seconds between hidden live polls, from pollInterval to 60. Defaults to 30. Short leases cap this at 15. */
  hiddenPollInterval?: number;
  /** False disables automatic transient retries of calls. An individual call can override this. */
  retry?: boolean;
  /** Additional information that the server has declared, such as page or language. At most 2 KB. */
  information?: Readonly<Record<string, string>> | undefined;
  /** Opt in to resuming named jobs in this tab after reload. By default handles stay in memory. */
  jobStorage?: (() => TabStorage) | undefined;
  /** Defaults to jobStorage. Supply a separate tab store or false to disable queued writes and their replay. */
  queueStorage?: false | (() => TabStorage);
  /** A write of {@link Client.queue} has ended, on this page or for an earlier one. Without an error it was done. */
  onQueueResult?: (write: QueuedWrite, error?: PortaqorError) => void;
  /** The tab could not store jobs, or saved data was corrupt. The job still runs. */
  onStorageError?: (error: PortaqorError) => void;
}

/**
 * One value of the page in this tab, such as an unsent form and its `key`. It belongs to the signed-in user: after a
 * reload the same user gets it back, and for anybody else it is gone. Each method first confirms who is signed in, so
 * it rejects like a call when nobody is, and with `unavailable` when the browser blocks the storage or it is full.
 */
export interface TabStore<T = unknown> {
  /** The stored value, or undefined. */
  get(): Promise<T | undefined>;
  /** Stores a value that JSON can hold. */
  set(value: T): Promise<void>;
  remove(): Promise<void>;
  /**
   * Reads, changes and stores the value at once, for example in `pagehide`. Return undefined to remove it. Does nothing and
   * returns false unless an earlier call has confirmed who is signed in.
   */
  update(change: (value: T | undefined) => T | undefined): boolean;
}

/** A write that {@link Client.queue} has kept. */
export interface QueuedWrite {
  /** Registered name of the operation. */
  name: string;
  input: unknown;
}

/** Options of {@link Client.queue}. */
export interface QueueOptions {
  /** Seconds after which the write is dropped when it could not be delivered. 600 by default, at most 86400. */
  expiresIn?: number | undefined;
}

/** Request to the host's token provider. Return null if signed out and throw on a temporary failure. */
export interface TokenRequest {
  /** The audience configured for this Power Pages site. */
  clientId: string;
  /** Stop when the client ends or the token request expires. */
  signal: AbortSignal;
  /** Recheck the session and obtain a fresh token, including after a server refusal. */
  forceRefresh: boolean;
}

/** Options of every call. */
export interface CallOptions extends CallTiming {
  /** Overrides the client's automatic retries for transient errors and in-progress requests. */
  retry?: boolean;
  /** Stops waiting for the call. Work that has reached the server may still be done. */
  signal?: AbortSignal | undefined;
}

/** Row of a table in Dataverse. */
export interface RecordReference {
  /** Logical name of the table. */
  table: string;
  /** ID of the row. */
  id: string;
}

/** Options of {@link Client.jobs}. Without a filter the list has all jobs that it can have. */
export interface JobsOptions<TContract = unknown> extends CallOptions {
  /** Only jobs of this registered type. */
  type?: JobName<TContract> | undefined;
  /** Only jobs about this row. */
  record?: RecordReference | undefined;
  /** Only jobs that have not ended. */
  unfinished?: boolean | undefined;
}

/** Options of a call that can change something. */
export interface WorkOptions extends CallOptions {
  /** One file to send with the input. */
  file?: Blob | undefined;
  /**
   * Idempotency key of this piece of work, from {@link newKey}. Only needed to repeat a call after the page was loaded
   * again; otherwise the client makes and keeps the key.
   */
  key?: string | undefined;
  /**
   * Called while the file is sent, with the bytes of the file that have left and its size. After a lost connection the file is sent again
   * and the values start again.
   */
  onUploadProgress?: ((sent: number, total: number) => void) | undefined;
}

/** State of a job. The last five are final. */
export type JobStateName =
  | 'queued'
  | 'running'
  | 'waiting'
  | 'succeeded'
  | 'partly_succeeded'
  | 'failed'
  | 'cancelled'
  | 'denied';

/** What a page may know about a job. Members without a value are missing. */
export interface JobState<TResult = unknown, TData = unknown> {
  /** ID of the job. */
  id: string;
  /** Registered name of the job type. */
  type?: string;
  /** The row that the job is about. Missing in a live update, and for a job that is about none. */
  record?: RecordReference;
  /** Current state. */
  state: JobStateName;
  /** Rises with every change. */
  version: number;
  /** Progress from 0 to 100. */
  percent?: number;
  /** Name of the current step, as text for the user. */
  step?: string;
  /** Progress data of the job. Missing when the job has reported none, and in a live update with `dataOmitted`. */
  data?: TData;
  /** The progress data exceeds the host's live limit (1 KB by default). `job.state()` reads it. */
  dataOmitted?: true;
  /** Result of a finished job. */
  result?: TResult;
  /** Items that failed in a job that partly succeeded. */
  failures?: { index: number; reason: string; key?: string }[];
  /** Name of the input that the job waits for. */
  waitingFor?: string;
  /** When waiting ends, as an ISO 8601 time. */
  deadline?: string;
  /** Why the job failed. */
  code?: string;
  /** What the job says about its failure, as text for the user. */
  message?: string;
  /** Input fields that the job refused, each with its messages. Only with the code `invalid`. */
  fields?: Record<string, string[]>;
  /** Reason that your backend chose for the failure, such as `lines_closed`. Decide by it, never by `message`. */
  reason?: string;
  /** Data that your backend added to the reason. */
  details?: unknown;
  /** The backend gave more than the 4 KB of details that are kept. */
  detailsOmitted?: true;
  /** The backend has removed the result, progress data and messages of this ended job. Read the record instead. */
  discarded?: true;
  /**
   * What this user may do with the job now. `cancel` is false without the right, after a cancellation, when it is too late and when the
   * job has ended. Missing when nobody knows, for example during an outage.
   */
  can?: { cancel: boolean };
  /** Reference that staff can search for. */
  reference?: string;
}

/** Something to follow besides jobs, such as one record. The server decides what a scope means and who may follow it. */
export interface Scope<TName extends string = string> {
  /** Registered name of the scope. */
  name: TName;
  /** Record ID or another key. */
  key: string;
}

/** What a page wants to follow. */
export interface Topics<TContract = unknown> {
  /** False suppresses setPresence for this subscription. A client-wide false always takes precedence. */
  presenceDetails?: boolean;
  /** Keep receiving contact messages and site broadcasts even without jobs or scopes. Signed-in pages only. */
  messages?: boolean | undefined;
  /**
   * A nonempty list filters all messages by type and claims matching OneActiveTab notifications
   * while visible and focused. Requires a signed-in client and an onMessage handler.
   */
  notifications?: readonly MessageName<TContract>[] | undefined;
  /** Jobs, as IDs or as {@link Job}. A visitor's job must be a {@link Job} with its key, and followed alone. */
  jobs?: readonly (string | Job<any, any, any>)[] | undefined;
  /** Scopes, at most 50 topics for a whole page together with the jobs, unless the server is set otherwise. */
  scopes?: readonly Scope<ScopeName<TContract>>[] | undefined;
}

/** A change of a followed scope. It never holds the new data: read them with an operation. */
export interface Change<TScope extends string = string> {
  /** Name of the scope. */
  scope: TScope;
  /** Key of the scope. */
  key: string;
}

/** What the followers of a scope see of a job, whoever started it. */
export interface ShownJob<TType extends string = string> {
  /** ID of the job. Only who may watch the job can use it. */
  id: string;
  /** Registered name of the job type. */
  type: TType;
  /** A job that has ended is not in the list any more. */
  state: 'queued' | 'running' | 'waiting';
  /** Progress from 0 to 100, when the job has reported one. */
  percent?: number;
  /** ID of the contact who started it. Missing for system jobs or when the host withholds this identity. */
  startedBy?: string;
}

/** The unfinished jobs that a scope shows at the moment. */
export interface ShownJobs<TScope extends string = string, TType extends string = string> extends Change<TScope> {
  /** Oldest first. Empty when the last one has ended. */
  jobs: ShownJob<TType>[];
}

/** A change of temporary shared state, for example who is typing. Read the state with an operation. */
export interface StateChange<TScope extends string = string, TName extends string = string> extends Change<TScope> {
  /** Registered name of the state. */
  name: TName;
}

/** A message that the consumer's server code has sent. It can arrive twice. */
export interface Message<TData = unknown, TType extends string = string> {
  /** Stable across delivery attempts of a OneActiveTab notification. Absent for ordinary messages. */
  deliveryId?: string;
  /** Registered name of the message type. */
  type: TType;
  /** Name of the scope, absent for contact messages and site broadcasts. */
  scope?: string;
  /** Key of the scope. */
  key?: string;
  /** Declared fields of the message. */
  data: TData;
}

/** A topic that the server refused. Missing and forbidden look the same. */
export type RefusedTopic = { job: string } | Scope;

/**
 * How updates arrive: `live` within a second, `polling` every 5 seconds by default, `connecting` not at the moment, and `paused`
 * while the tab is hidden or nobody uses it.
 */
export type LiveMode = 'connecting' | 'live' | 'polling' | 'paused';

/** Functions of the page that {@link Client.follow} calls. Only notification subscriptions require onMessage. */
export interface FollowHandlers<TContract = unknown> {
  /** Every later change will arrive. Read the current state of the scopes now. */
  onReady?: () => void;
  /** Changes may have been missed. Read the current state again. Repeats while the server is behind. */
  onReset?: () => void;
  /** State of a followed job: once at the start, then after every change, never an older one. */
  onJob?: (job: JobState) => void;
  /** Something in a scope has changed. */
  onChanged?: (change: Change<ScopeName<TContract>>) => void;
  /** Temporary shared state has changed. */
  onState?: (change: StateChange<ScopeName<TContract>, StateName<TContract>>) => void;
  /**
   * Somebody has joined or left a scope that announces presence, or shows other details. Read who is there with an
   * operation. Several changes within about a second can arrive as one.
   */
  onPresence?: (change: Change<ScopeName<TContract>>) => void;
  /**
   * The unfinished jobs that a scope shows have changed: one was started, has gone on or has ended. Also called soon after the start when there are
   * any already. Only for job types that the server registers with `ShownOn` for this scope. Each call replaces the previous list.
   * Each server snapshot includes up to 50 unfinished jobs per type and scope key.
   */
  onShownJobs?: (shown: ShownJobs<ScopeName<TContract>, JobName<TContract>>) => void;
  /** Return a promise for asynchronous handling. Only successful OneActiveTab deliveries are acknowledged. */
  onMessage?: (message: MessageOf<TContract>) => void;
  /**
   * The way in which updates arrive has changed. `connecting` is told once per outage, also when the first attempt
   * fails, with the error when a request failed. The client keeps trying. The recovery is told with `live` or `polling`,
   * and with `onReady` or `onReset` unless only the connection was lost and the next one brings everything missed.
   */
  onMode?: (mode: LiveMode, error?: PortaqorError) => void;
  /** These topics are not or no longer allowed. The others are still followed. */
  onRefused?: (topics: RefusedTopic[]) => void;
  /** Following has ended for good, for example because the user has signed out. Not called after `close`. */
  onEnd?: (error: PortaqorError) => void;
}

/** Something that runs until it is closed. */
export interface Subscription {
  /** Stops it. No handler is called afterwards. */
  close(): void;
}

/** A running {@link Client.follow}. */
export interface Following extends Subscription {
  /**
   * Tells the others in the followed scopes more about the signed-in user, such as the part of the form or that
   * somebody is typing. Only scopes that the server registers with `Details` take it, and the server checks the value
   * like an input; a refused one is reported in the console. Call it when the value changes and not again and again: it
   * lasts until the page closes or the next call. `null` takes it back.
   */
  setPresence(value: unknown): void;
}

/** How this page refreshes one conversation. The host chooses what this page may receive. */
export interface ConversationOptions {
  /** Seconds between automatic reads with a callback. Defaults to 5. Use 0 for manual reads or 1 to 3600. */
  pollInterval?: number;
}

/** Unread counts on one followed key. A summary never joins a conversation or marks a message. */
export interface ConversationUnread extends Subscription {
  /** Messages for everybody. */
  readonly all: number;
  /** Up to 100 groups. Pass viewers to view.conversation to open one. */
  readonly private: readonly { readonly viewers: readonly string[]; readonly unread: number }[];
  /** Refresh all counts in one request. */
  read(): Promise<void>;
}

/** A message in an open conversation. */
export interface ConversationEntry<T> {
  /** Increasing for this visit. A host that hides earlier history starts this visit at 1. */
  readonly sequence: number;
  /** Server time as an ISO 8601 string. Absent on older hosts or when the host hides entry times. */
  readonly at?: string;
  /** Opaque viewer reference for this key and visit. */
  readonly from: string;
  readonly data: T;
}

/** One site's temporary conversation on a followed key. Nothing is saved in browser storage. */
export interface Conversation<T = unknown, TInput = T> extends Subscription {
  /** Your reference after the first read. */
  readonly me: string | undefined;
  /** Current viewers, including you. */
  readonly viewers: readonly string[];
  /** Active private conversations that include you. Each list can be passed back to view.conversation. */
  readonly private: readonly (readonly string[])[];
  /** Oldest first. */
  readonly entries: readonly ConversationEntry<T>[];
  /** Retained messages from others since your last mark on any tab. */
  readonly unread: number;
  /** Join this conversation, starting it if absent, so you can receive the first entry. */
  join(): Promise<void>;
  /** Refresh without marking anything read. Joins an existing conversation. */
  read(): Promise<void>;
  /** Start if needed. Pass the same UUID to retry a send in the same conversation. */
  send(data: TInput, request?: string): Promise<void>;
  /** Mark through the last entry you have seen. The host may disable marks. */
  markRead(): Promise<void>;
  /** Delete the current conversation for everybody in it if the host allows you to. */
  end(): Promise<void>;
}

/** One screen's work. Each view shares the client but has its own lifecycle. */
export interface View<TContract = unknown, TScopes = unknown> extends Following {
  /**
   * On a view with one scope. Choose all viewers or give opaque references to the people to include.
   * With a callback the client reads on its own while the page is active and calls back on each change.
   */
  readonly conversation: OpenConversation<TContract, TScopes>;
  /** One summary for the conversations on this key. With a callback it refreshes while the page is active. */
  readonly unread: [OpenConversation<TContract, TScopes>] extends [never] ? never :
    (onChange?: (summary: ConversationUnread) => void, options?: ConversationOptions) => ConversationUnread;
  /** Aborted on close, refusal, session loss or cancellation by the parent. */
  readonly signal: AbortSignal;
  /** Request a fresh read, also before `minInterval` is over. Repeated requests during a read share a single follow-up read. */
  refresh(): void;
  /** Concurrent submits under one name share the first promise. Use one result type per name. */
  once<T>(name: string, work: (signal: AbortSignal) => Promise<T>): Promise<T>;
  /**
   * For drafts and other values that change faster than they can be sent. One call runs at a time under one name, and after it one with
   * the newest value. Values in between are left out, and their callers get the result of the call that has replaced them.
   */
  latest<V, T>(name: string, value: V, work: (value: V, signal: AbortSignal) => Promise<T>): Promise<T>;
}

/** A mounted view needs every requested topic. Any refusal ends the view. */
export interface MountOptions<T, TContract = unknown> extends FollowHandlers<TContract> {
  /** False closes the view on pagehide even when the browser keeps the page for back and forward navigation. */
  restore?: boolean;
  /** Unmount the view when this signal is aborted. */
  signal?: AbortSignal | undefined;
  /** Read application data on ready, change, reset and explicit refresh. Pass the signal to the call. */
  read?: (signal: AbortSignal) => Promise<T>;
  /**
   * By default every change, state and presence event starts a read. Return false for
   * the events of the page's own call only while it runs, and call `refresh()` after it: somebody else can change the record meanwhile.
   */
  shouldRead?: (
    change: Change<ScopeName<TContract>> | StateChange<ScopeName<TContract>, StateName<TContract>>,
    event: 'changed' | 'state' | 'presence',
  ) => boolean;
  /**
   * Read again after a failure that passes by itself, such as a lost connection or a busy server, with growing delays and without a
   * new event. `onError` still gets each failure. A refusal is never repeated.
   */
  retryRead?: boolean;
  /**
   * Seconds between read starts. For dynamic pacing a callback receives the number of matching events since the previous
   * read and returns seconds until the next one may start. The last event always leads to a read. `refresh()` does not wait.
   */
  minInterval?: number | ((changes: number) => number);
  /** Reads arrive in order, never after close. */
  onData?: (value: T) => void;
  /**
   * Deduplicate ordinary messages by the last distinct keys in this view (256 by default). Return undefined for unkeyed messages.
   * OneActiveTab notifications use deliveryId automatically after a successful callback.
   */
  messageKey?: (message: MessageOf<TContract>) => string | undefined;
  /** Maximum distinct ordinary message keys retained by this view. Positive integer, 256 by default. */
  messageKeyLimit?: number;
  /** Read failures and any refusals or terminal errors without their own handlers. */
  onError?: (error: unknown) => void;
}

/** Options of {@link Client.resumeJob}. */
export interface ResumeOptions {
  /** Ask again until the start is confirmed. Ends without a job when the name is forgotten, and with the signal's reason. */
  wait?: boolean | undefined;
  signal?: AbortSignal | undefined;
  /** The start is not confirmed yet. Called once. */
  onPending?: (() => void) | undefined;
}

/** Options of a new job. */
export interface JobOptions extends WorkOptions {
  /** Save the handle under this name for resumeJob. Nothing is saved by default. */
  remember?: string | undefined;
}
