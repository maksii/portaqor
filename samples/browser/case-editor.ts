import { PortaqorError, type Client, type Message } from '@portaqor/client';

type CaseRow = { smp_title?: string; smp_description?: string; '@version': string };
type Draft = { title: string; description: string };
export type Snapshot = Draft & { version: string; viewers: number };

interface Editor {
  render(data: Snapshot): void;
  edited(viewers: number): void;
  refreshFailed(error: unknown): void;
  unavailable(): void;
}

function edit(message: Message) {
  if (message.type !== 'case.edited' || !message.data || typeof message.data !== 'object') return;
  const { eventId, count } = message.data as { eventId?: unknown; count?: unknown };
  if (typeof eventId === 'string' && typeof count === 'number') return { eventId, count };
}

/** Mount once per component and case. The parent owns the client and the unsaved draft. */
export function mountCase(client: Client, caseId: string, editor: Editor) {
  const view = client.mount({ scopes: [{ name: 'case', key: caseId }, { name: 'case-form', key: caseId }] }, {
    async read(signal): Promise<Snapshot> {
      const [row, presence] = await Promise.all([
        client.run<CaseRow>('case.read', { id: caseId }, { signal }),
        client.run<{ count: number }>('case.viewers', { caseId }, { signal }),
      ]);
      if (!row || !presence) throw new Error('Case unavailable.');
      return {
        title: row.smp_title ?? '', description: row.smp_description ?? '',
        version: row['@version'], viewers: presence.count,
      };
    },
    onData: data => editor.render(data),
    onError(error) {
      if (view.signal.aborted) return;
      if (error instanceof PortaqorError && ['denied', 'sign_in', 'other_user'].includes(error.code)) {
        view.close();
        editor.unavailable();
      } else editor.refreshFailed(error);
    },
    onRefused: () => editor.unavailable(),
    onEnd: () => editor.unavailable(),
    messageKey: message => edit(message)?.eventId,
    onMessage(message) {
      const notice = edit(message);
      if (notice) editor.edited(notice.count);
    },
  });
  return {
    signal: view.signal,
    close: view.close,
    refresh: view.refresh,
    // Use the version the person edited, even if a newer snapshot has since arrived.
    save({ title, description }: Draft, version: string) {
      return view.once('save', async signal => {
        await client.run('case.form.save', { caseId, title, description, version }, { signal });
        view.refresh();
      });
    },
  };
}
