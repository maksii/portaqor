import type { Client, Message, MessageOf, MountOptions, Subscription, Topics } from './index.ts';
export { signalR, type SignalRClient } from './signalr.ts';
export { installNotificationClicks } from './clicks.ts';

export interface BrowserCapabilities {
  /** Current permission. Reading it never asks the user. */
  notifications: NotificationPermission | 'unsupported';
  /** Can look up an existing worker. It may have no active registration for this page. */
  serviceWorker: boolean;
  /** Both setting and clearing an app badge are available. The OS may still decline. */
  badge: boolean;
}

function workers(): ServiceWorkerContainer | undefined {
  try {
    if (globalThis.isSecureContext && typeof navigator.serviceWorker?.getRegistration === 'function') {
      return navigator.serviceWorker;
    }
  } catch {
    // Embedded pages and privacy settings may prevent even reading this property.
  }
  return undefined;
}

/** A fresh snapshot, including changes made in the browser's site settings. */
export function browserCapabilities(): BrowserCapabilities {
  let notifications: BrowserCapabilities['notifications'] = 'unsupported';
  let badge = false;
  if (globalThis.isSecureContext) {
    try {
      if (typeof Notification !== 'undefined') notifications = Notification.permission ?? 'unsupported';
    } catch { /* Blocked by the host. */ }
    try {
      badge = typeof navigator.setAppBadge === 'function' && typeof navigator.clearAppBadge === 'function';
    } catch { /* Check each capability independently. */ }
  }
  return { notifications, serviceWorker: !!workers(), badge };
}

/** Call directly from the user's Enable button. Following messages never calls this function. */
export async function requestNotificationPermission(): Promise<BrowserCapabilities['notifications']> {
  const { notifications } = browserCapabilities();
  if (notifications !== 'default') return notifications;
  try {
    if (navigator.userActivation?.isActive === false) return notifications;
    return await Notification.requestPermission();
  } catch {
    return browserCapabilities().notifications;
  }
}

/** Only these display fields go to the OS. Choose wording suitable for a lock screen. */
export interface BrowserNotice {
  title: string;
  body?: string;
  silent?: boolean;
  lang?: string;
  dir?: NotificationDirection;
}

export interface BrowserNotificationOptions<TContract = unknown> extends Pick<MountOptions<unknown>, 'signal' | 'onEnd' | 'onError' | 'onRefused'> {
  describe(message: MessageOf<TContract>): BrowserNotice;
  /** Try an app-specific API first. Return true when handled, false to continue, or reject to fail the delivery. */
  present?(message: MessageOf<TContract>, notice: BrowserNotice, signal: AbortSignal): boolean | Promise<boolean>;
  /** Present in the page when native display is disabled, unavailable or fails. Return any asynchronous work. */
  fallback(message: MessageOf<TContract>, notice: BrowserNotice): void;
  /** Use existing permission by default. Supply a function to check an app preference on every message. */
  native?: boolean | (() => boolean);
  /** Only while this view is open. For worker notifications installNotificationClicks must run in that worker. */
  onClick?: (message: MessageOf<TContract>) => void;
  /** Opt in one owner per app. Show a dot after presentation and clear on click or close. */
  badge?: boolean;
  /** Stable, non-sensitive event ID for ordinary messages. Also used in the OS notification tag. */
  messageKey?: (message: MessageOf<TContract>) => string | undefined;
}

export interface BrowserNotifications extends Subscription {
  readonly signal: AbortSignal;
  clearBadge(): Promise<void>;
}

type Active = { message: Message; registration?: ServiceWorkerRegistration; desktop?: Notification; clicked?: boolean };

// Finish a previous view's badge cleanup before its replacement sets a new dot.
let updating = Promise.resolve();
// A failed clear can be retried only until another view sets the badge.
let badgeOwner: symbol | undefined;

// A tag may already belong to a newer attempt in another tab. Close only our own instances.
async function dismiss(registration: ServiceWorkerRegistration, ids: Set<string>): Promise<void> {
  try {
    for (const notice of await registration.getNotifications()) {
      if (ids.has(notice.data?.portaqorClick)) notice.close();
    }
  } catch { /* The registration may already be gone. */ }
}

/** Bind signed-in notifications to the page's shared stream. No worker registration, push or permission prompt. */
export function followNotifications<TContract = unknown>(
  client: Client<TContract>,
  topics: Pick<Topics<TContract>, 'notifications' | 'scopes'>,
  options: BrowserNotificationOptions<TContract>,
): BrowserNotifications;
export function followNotifications(
  client: Client, topics: Pick<Topics, 'notifications' | 'scopes'>, options: BrowserNotificationOptions,
): BrowserNotifications {
  if (!topics.notifications?.length || typeof options.describe !== 'function' || typeof options.fallback !== 'function') {
    throw new TypeError('Supply notification types, describe and fallback.');
  }
  const { signal: parent, onEnd, onError, onRefused, native = true } = options;
  const active = new Map<string, Active>();
  const seen = new Set<string>();
  let worker = native === false ? undefined : workers();
  const { signal, close } = client.mount(topics, {
    signal: parent, onMessage: present,
    ...(onEnd && { onEnd }), ...(onError && { onError }), ...(onRefused && { onRefused }),
  });

  // App badges are shared. Do not clear one we never set, even if the page closes during setAppBadge.
  const owner = Symbol();
  function mark(show: boolean): Promise<void> {
    if (options.badge && browserCapabilities().badge) {
      updating = updating.then(async () => {
        if (show && !signal.aborted) {
          await navigator.setAppBadge();
          badgeOwner = owner;
        } else if (badgeOwner === owner) {
          await navigator.clearAppBadge();
          badgeOwner = undefined;
        }
      }).catch(() => { /* An optional badge never affects acknowledgement. */ });
      return updating;
    }
    return Promise.resolve();
  }

  function clicked(id: string): void {
    const item = active.get(id);
    if (!item || signal.aborted) return;
    active.delete(id);
    item.clicked = true;
    void mark(false);
    if (item.desktop) {
      item.desktop.close();
      try { window.focus(); } catch { /* Focus is best effort. */ }
      if (signal.aborted) return; // A focus listener may have closed this view.
    }
    void (async () => options.onClick?.(item.message))().catch(error => {
      if (!signal.aborted) return (onError ?? reportError)(error);
    }).catch(reportError);
  }

  try {
    worker?.addEventListener('message', event => {
      const id = event.data?.portaqorClick;
      if (!active.get(id)?.registration) return;
      event.ports[0]?.postMessage(true);
      clicked(id);
    }, { signal });
  } catch {
    worker = undefined;
  }

  signal.addEventListener('abort', () => {
    const registrations = new Set<ServiceWorkerRegistration>();
    const ids = new Set(active.keys());
    for (const item of active.values()) {
      if (item.registration) registrations.add(item.registration);
      item.desktop?.close();
    }
    for (const registration of registrations) void dismiss(registration, ids);
    active.clear();
    seen.clear();
    void mark(false);
  }, { once: true });

  async function present(message: Message): Promise<void> {
    const key = message.deliveryId ? undefined : options.messageKey?.(message);
    if (signal.aborted || (key !== undefined && seen.has(key))) return;
    if (key !== undefined) {
      if (seen.size >= 256) seen.delete(seen.values().next().value!);
      seen.add(key);
    }
    try {
      const notice = options.describe(message);
      if (signal.aborted) return;
      const handled = options.present && await options.present(message, notice, signal);
      if (!handled && !signal.aborted) {
        const item: Active = { message };
        const shown = allowed() && await show(item, notice, key);
        if (item.clicked) return;
        if (!shown && !signal.aborted) await options.fallback(message, notice);
      }
      if (!signal.aborted) void mark(true);
    } catch (error) {
      if (key !== undefined) seen.delete(key);
      throw error; // The core releases a OneActiveTab lease when presentation fails.
    }
  }

  // A stalled browser API must not hold an inbox lease indefinitely.
  function bounded<T>(task: Promise<T>): Promise<T> {
    const limit = AbortSignal.any([signal, AbortSignal.timeout(5000)]);
    return new Promise<T>((resolve, reject) => {
      const stop = () => reject(limit.reason);
      if (limit.aborted) stop();
      else limit.addEventListener('abort', stop, { once: true });
      task.then(resolve, reject).finally(() => limit.removeEventListener('abort', stop));
    });
  }

  function allowed(): boolean {
    if (signal.aborted) return false;
    const enabled = typeof native === 'function' ? native() : native;
    return enabled && !signal.aborted && browserCapabilities().notifications === 'granted';
  }

  async function show(item: Active, notice: BrowserNotice, key?: string): Promise<boolean> {
    let registration: ServiceWorkerRegistration | undefined;
    try {
      if (worker) registration = await bounded(worker.getRegistration());
    } catch { /* Try a window notification instead. */ }
    if (worker && !allowed()) return false;
    const id = crypto.randomUUID();
    const tag = 'portaqor:' + (item.message.deliveryId ?? (key === undefined ? id : 'event:' + key));
    const { title, body, lang, dir, silent } = notice;
    const fields: NotificationOptions = { tag };
    if (body !== undefined) fields.body = body;
    if (lang !== undefined) fields.lang = lang;
    if (dir !== undefined) fields.dir = dir;
    if (silent !== undefined) fields.silent = silent;
    if (active.size >= 256) {
      const first = active.keys().next().value!;
      const oldest = active.get(first)!;
      active.delete(first);
      oldest.desktop?.close();
      if (oldest.registration) void dismiss(oldest.registration, new Set([first]));
    }
    try {
      if (registration?.active && registration.showNotification) {
        item.registration = registration;
        active.set(id, item);
        const shown = registration.showNotification(title, { ...fields, data: { portaqorClick: id } });
        await bounded(shown.then(() => {
          // The worker can finish after timeout, sign-out or a newer delivery.
          if (!active.get(id)?.registration) void dismiss(registration!, new Set([id]));
        }));
        return true;
      }
    } catch {
      // The worker may already be displaying the notice when its promise times out.
      if (active.delete(id) && item.registration) void dismiss(item.registration, new Set([id]));
      delete item.registration;
      // The worker may have delivered the click before the display promise settled.
      if (item.clicked || !allowed()) return false;
    }

    // Construction alone doesn't mean the OS accepted the notification.
    const pending = new AbortController();
    try {
      const desktop = new Notification(title, fields);
      item.desktop = desktop;
      active.set(id, item);
      desktop.addEventListener('close', () => active.delete(id), { once: true });
      desktop.addEventListener('click', () => clicked(id), { once: true });
      await bounded(new Promise<void>((resolve, reject) => {
        desktop.addEventListener('show', () => resolve(), { signal: pending.signal });
        desktop.addEventListener('error', reject, { signal: pending.signal });
      }));
      return true;
    } catch {
      active.get(id)?.desktop?.close();
      active.delete(id);
      return false;
    } finally {
      pending.abort();
    }
  }

  return { signal, close, clearBadge: () => mark(false) };
}
