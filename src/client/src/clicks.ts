// Structural types keep the page's declarations independent of the WebWorker TypeScript library.
interface WindowClient {
  postMessage(data: unknown, transfer: Transferable[]): void;
  focus(): Promise<unknown>;
}

interface Click extends Event {
  notification: Notification;
  waitUntil(work: Promise<unknown>): void;
}

let installed = false;

/** Call once in the app's existing service worker. Never opens a URL or takes control of a page. */
export function installNotificationClicks(): void {
  if (installed) return;
  const { clients } = globalThis as unknown as {
    clients: { matchAll(filter: { type: 'window'; includeUncontrolled: true }): Promise<WindowClient[]> };
  };
  if (!clients) throw new TypeError('Install notification clicks in a service worker.');
  addEventListener('notificationclick', event => {
    const { notification } = event as Click;
    const id = notification.data?.portaqorClick;
    if (!notification.tag.startsWith('portaqor:') || typeof id !== 'string') return;
    notification.close();
    (event as Click).waitUntil(clients.matchAll({ type: 'window', includeUncontrolled: true }).then(windows =>
      Promise.all(windows.map(client => contact(client, id)))));
  });
  installed = true;
}

// Ask with only an opaque click ID. A closed or replaced page cannot claim the click.
async function contact(client: WindowClient, id: string): Promise<void> {
  const { port1, port2 } = new MessageChannel();
  try {
    const accepted = await new Promise<boolean>(resolve => {
      const timer = setTimeout(() => resolve(false), 1000);
      port1.onmessage = event => {
        clearTimeout(timer);
        resolve(event.data === true);
      };
      client.postMessage({ portaqorClick: id }, [port2]);
    });
    if (accepted) await client.focus();
  } catch { /* The window may have disappeared or focus may be blocked. */ }
  finally { port1.close(); }
}
