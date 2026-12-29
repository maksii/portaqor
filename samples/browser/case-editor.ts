import { PortaqorError, type Client, type Message } from 'portaqor';

type CaseRow = { smp_title?: string; smp_description?: string; '@version': string };
type Draft = { title: string; description: string };
export type Snapshot = Draft & { version: string; viewers: number };

interface Editor {
  render(data: Snapshot): void;
  edited(viewers: number): void;
  /** Hide private data until the next render. Keep any draft only in component memory. */
  paused?(): void;
  /** Updates are interrupted, or work again. */
  interrupted?(isInterrupted: boolean): void;
  refreshFailed(error: unknown): void;
  /** A refusal or session end must also discard any hidden draft. */
  unavailable(): void;
}

function edit(message: Message) {
  if (message.type !== 'case.edited' || !message.data || typeof message.data !== 'object') return;
  const { eventId, count } = message.data as { eventId?: unknown; count?: unknown };
  if (typeof eventId === 'string' && typeof count === 'number') return { eventId, count };
}

/** Mount once per component and case. The parent owns the client and the unsaved draft. */
export function mountCase(client: Client, recordId: string, editor: Editor) {
  const caseId = recordId.toLowerCase();
  let ready = false;
  function endIfDenied(error: unknown) {
    if (view.signal.aborted) return true;
    if (!(error instanceof PortaqorError && ['denied', 'sign_in', 'other_user'].includes(error.code))) return false;
    view.close();
    editor.unavailable();
    return true;
  }
  const view = client.mount({ scopes: [{ name: 'case', key: caseId }, { name: 'case-form', key: caseId }] }, {
    async read(signal): Promise<Snapshot> {
      const [row, presence] = await Promise.all([
        client.run<CaseRow>('case.read', { id: caseId }, { signal }),
        client.run<{ count: number }>('case.viewers', { caseId }, { signal }),
      ]);
      if (!row?.['@version'] || typeof presence?.count !== 'number') throw new Error('Case unavailable.');
      return {
        title: row.smp_title ?? '', description: row.smp_description ?? '',
        version: row['@version'], viewers: presence.count,
      };
    },
    onMode(mode) {
      if (mode !== 'paused') return editor.interrupted?.(mode === 'connecting');
      ready = false;
      if (editor.paused) editor.paused();
      else editor.unavailable();
    },
    onData(data) {
      ready = true;
      editor.render(data);
    },
    onError(error) {
      if (!endIfDenied(error)) editor.refreshFailed(error);
    },
    onRefused: () => editor.unavailable(),
    onEnd: () => editor.unavailable(),
    messageKey: message => edit(message)?.eventId,
    onMessage(message) {
      const notice = edit(message);
      if (ready && notice) editor.edited(notice.count);
    },
  });
  return {
    signal: view.signal,
    close: view.close,
    refresh: view.refresh,
    // Use the version the person edited, even if a newer snapshot has since arrived.
    save({ title, description }: Draft, version: string) {
      const saving = view.once('save', async signal => {
        if (!ready) throw new Error('Wait for a fresh case before saving.');
        await client.run('case.form.save', { caseId, title, description, version }, { signal });
        view.refresh();
      });
      // Close after settlement so callers still receive the original refusal and share one promise.
      void saving.catch(endIfDenied).catch(reportError);
      return saving;
    },
  };
}
