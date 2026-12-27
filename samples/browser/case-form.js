// Plain Power Pages script. Load once after the classic Portaqor web file.
(() => {
  const panel = document.getElementById('case-editor');
  const { api, caseId } = panel.dataset;
  const client = Portaqor.createClient({ url: api, site: 'customers', clientId: 'portaqor' });
  const form = panel.querySelector('form');
  const fields = form.querySelector('fieldset');
  const reload = form.querySelector('[data-reload]');
  const retry = form.querySelector('[data-retry]');
  const status = form.querySelector('[role=status]');
  const viewers = panel.querySelector('[data-viewers]');
  const edited = panel.querySelector('[data-edited]');
  let current;

  function clear(message) {
    fields.disabled = true;
    retry.hidden = true;
    form.reset();
    viewers.textContent = edited.textContent = '';
    status.textContent = message;
  }

  function open() {
    let version, dirty = false, saving = false;
    clear('Loading…');
    reload.disabled = false;
    const view = client.mount({ scopes: [{ name: 'case', key: caseId }, { name: 'case-form', key: caseId }] }, {
      read: signal => Promise.all([
        client.run('case.read', { id: caseId }, { signal }),
        client.run('case.viewers', { caseId }, { signal }),
      ]),
      onData([row, presence]) {
        if (saving) return;
        if (!retry.hidden) status.textContent = '';
        retry.hidden = true;
        viewers.textContent = 'Viewing now: ' + presence.count;
        if (dirty) {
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
        if (type === 'case.edited') edited.textContent = 'Case edited with ' + data.count + ' viewing.';
      },
      onError(error) {
        if (view.signal.aborted) return;
        if (['denied', 'sign_in', 'other_user'].includes(error?.code)) {
          view.close();
          return;
        }
        if (saving) return;
        if (dirty) {
          viewers.textContent = '';
          status.textContent = 'Could not refresh. Your draft is still here.';
          retry.hidden = false;
          return;
        }
        clear('Case unavailable. Reload to try again.');
      },
    });

    const { signal } = view;
    signal.addEventListener('abort', () => {
      clear(panel.open ? 'Session or access ended. Reload the page.' : '');
      reload.disabled = true;
    }, { once: true });
    form.addEventListener('input', () => { dirty = true; }, { signal });
    retry.addEventListener('click', view.refresh, { signal });
    reload.addEventListener('click', () => {
      dirty = false;
      clear('Loading…');
      view.refresh();
    }, { signal });
    form.addEventListener('submit', event => {
      event.preventDefault();
      if (fields.disabled) return;
      const title = form.elements.title.value;
      const description = form.elements.description.value;
      view.once('save', async signal => {
        saving = fields.disabled = reload.disabled = true;
        retry.hidden = true;
        status.textContent = 'Saving…';
        await client.run('case.form.save', { caseId, title, description, version }, { signal });
        if (signal.aborted) return;
        dirty = false;
        status.textContent = 'Saved.';
        saving = reload.disabled = false;
        view.refresh();
      }).catch(error => {
        if (signal.aborted) return;
        saving = reload.disabled = false;
        if (error.code === 'denied') return view.close();
        fields.disabled = false;
        status.textContent = error.code === 'conflict'
          ? 'Case changed. Copy your draft before reloading.'
          : 'Save unconfirmed. Check the case before trying again.';
      });
    }, { signal });
    return view;
  }

  panel.addEventListener('toggle', () => {
    if (panel.open) current ??= open();
    else {
      current?.close();
      current = undefined;
    }
  });
  window.addEventListener('pagehide', event => { if (!event.persisted) client.close(); });
})();
