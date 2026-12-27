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
  // One deadline for the whole click, including browser calls before and after the reply.
  async function route(id: string): Promise<void> {
    let timer: ReturnType<typeof setTimeout> | undefined;
    const deadline = new Promise<void>(resolve => { timer = setTimeout(resolve, 1000); });
    try {
      const windows = await Promise.race([clients.matchAll({ type: 'window', includeUncontrolled: true }), deadline]);
      if (windows) await Promise.all(windows.map(client => contact(client, id, deadline)));
    } catch { /* Window lookup may no longer be available. */ }
    finally { clearTimeout(timer); }
  }

  addEventListener('notificationclick', event => {
    const { notification } = event as Click;
    const id = notification.data?.portaqorClick;
    if (!notification.tag.startsWith('portaqor:') || typeof id !== 'string') return;
    notification.close();
    (event as Click).waitUntil(route(id));
  });
  installed = true;
}

// Ask with only an opaque click ID. A closed or replaced page cannot claim the click.
async function contact(client: WindowClient, id: string, deadline: Promise<void>): Promise<void> {
  const { port1, port2 } = new MessageChannel();
  try {
    const reply = new Promise<boolean>(resolve => {
      port1.onmessage = event => resolve(event.data === true);
      client.postMessage({ portaqorClick: id }, [port2]);
    });
    if (await Promise.race([reply, deadline])) await Promise.race([client.focus(), deadline]);
  } catch { /* The window may have disappeared or focus may be blocked. */ }
  finally { port1.close(); }
}
