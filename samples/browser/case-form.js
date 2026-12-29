// Plain Power Pages script. Load once after the classic Portaqor web file.
(() => {
  const panel = document.getElementById('case-editor');
  // Shared layouts can include the web file on other pages, or twice on this one.
  if (!panel || panel.hasAttribute('data-portaqor-mounted')) return;
  const { api } = panel.dataset;
  const caseId = panel.dataset.caseId.toLowerCase();
  const client = Portaqor.createClient({ url: api, site: 'customers', clientId: 'portaqor' });
  panel.setAttribute('data-portaqor-mounted', '');
  const form = panel.querySelector('form');
  const fields = form.querySelector('fieldset');
  const reload = form.querySelector('[data-reload]');
  const retry = form.querySelector('[data-retry]');
  const status = form.querySelector('[role=status]');
  const viewers = panel.querySelector('[data-viewers]');
  const edited = panel.querySelector('[data-edited]');
  const interrupted = 'No connection. Trying again…';
  let current, ended = false;

  function clear(message) {
    fields.disabled = true;
    retry.hidden = true;
    form.reset();
    viewers.textContent = edited.textContent = '';
    status.textContent = message;
  }

  function open() {
    let version, draft, paused = false, saving = false;
    clear('Loading…');
    reload.disabled = false;
    const view = client.mount({ scopes: [{ name: 'case', key: caseId }, { name: 'case-form', key: caseId }] }, {
      async read(signal) {
        const [row, presence] = await Promise.all([
          client.run('case.read', { id: caseId }, { signal }),
          client.run('case.viewers', { caseId }, { signal }),
        ]);
        if (!row?.['@version'] || typeof presence?.count !== 'number') throw new Error('Case unavailable.');
        return [row, presence];
      },
      onMode(mode) {
        if (mode !== 'paused') {
          if (paused || saving) return;
          if (mode === 'connecting') status.textContent = interrupted;
          else if (status.textContent === interrupted) status.textContent = '';
          return;
        }
        paused = true;
        reload.disabled = true;
        clear('Checking session…');
      },
      onData([row, presence]) {
        if (saving) return;
        if (paused || !retry.hidden) status.textContent = '';
        if (paused && draft) {
          form.elements.title.value = draft.title;
          form.elements.description.value = draft.description;
          fields.disabled = false;
        }
        paused = reload.disabled = false;
        retry.hidden = true;
        viewers.textContent = 'Viewing now: ' + presence.count;
        if (draft) {
          if (version !== row['@version']) status.textContent = 'Case changed. Copy your draft before reloading.';
          return;
        }
        version = row['@version'];
        form.elements.title.value = row.smp_title ?? '';
        form.elements.description.value = row.smp_description ?? '';
        fields.disabled = false;
        if (status.textContent === 'Loading…') status.textContent = '';
      },
      messageKey: message => message.type === 'case.edited' ? message.data.eventId : undefined,
      onMessage({ type, data }) {
        if (!paused && type === 'case.edited') edited.textContent = 'Case edited with ' + data.count + ' viewing.';
      },
      onError(error) {
        if (view.signal.aborted) return;
        if (['denied', 'sign_in', 'other_user'].includes(error?.code)) {
          view.close();
          return;
        }
        if (saving) return;
        if (draft || paused) {
          viewers.textContent = '';
          status.textContent = paused ? 'Could not refresh. Retry to check access.' : 'Could not refresh. Your draft is still here.';
          retry.hidden = false;
          return;
        }
        clear('Case unavailable. Reload to try again.');
      },
    });

    const { signal } = view;
    signal.addEventListener('abort', () => {
      draft = undefined;
      clear(panel.open ? 'Session or access ended. Reload the page.' : '');
      reload.disabled = true;
    }, { once: true });
    form.addEventListener('input', () => {
      draft = { title: form.elements.title.value, description: form.elements.description.value };
    }, { signal });
    retry.addEventListener('click', view.refresh, { signal });
    reload.addEventListener('click', () => {
      draft = undefined;
      clear('Loading…');
      view.refresh();
    }, { signal });
    form.addEventListener('submit', event => {
      event.preventDefault();
      if (fields.disabled) return;
      const title = form.elements.title.value;
      const description = form.elements.description.value;
      view.once('save', async signal => {
        if (paused) return;
        saving = fields.disabled = reload.disabled = true;
        retry.hidden = true;
        status.textContent = 'Saving…';
        await client.run('case.form.save', { caseId, title, description, version }, { signal });
        if (signal.aborted) return;
        draft = undefined;
        saving = false;
        if (!paused) {
          status.textContent = 'Saved.';
          reload.disabled = false;
        }
        view.refresh();
      }).catch(error => {
        if (signal.aborted) return;
        saving = false;
        if (error.code === 'denied') return view.close();
        if (paused) return view.refresh();
        reload.disabled = fields.disabled = false;
        status.textContent = error.code === 'conflict'
          ? 'Case changed. Copy your draft before reloading.'
          : 'Save unconfirmed. Check the case before trying again.';
      });
    }, { signal });
    return view;
  }

  panel.addEventListener('toggle', () => {
    if (ended) return;
    if (panel.open) current ??= open();
    else {
      current?.close();
      current = undefined;
    }
  });
  function end() {
    ended = true;
    clear('Session or access ended. Reload the page.');
    reload.disabled = true;
    client.close();
  }
  client.addEventListener('signedout', end);
  client.addEventListener('otheruser', end);
  window.addEventListener('pagehide', event => { if (!event.persisted) client.close(); });
})();
