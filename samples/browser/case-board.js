// One board for both the classic portal page and the typed app. Only the classic page owns its client.
(() => {
  if (typeof customElements === 'undefined' || customElements.get('portaqor-case-board')) return;

  function element(tag, text = '') {
    const node = document.createElement(tag);
    node.textContent = text;
    return node;
  }

  customElements.define('portaqor-case-board', class extends HTMLElement {
    #local;
    #view;

    connectedCallback() {
      const { api, site, clientId } = this.dataset;
      if (!api) return; // A typed app calls connect with its own client.
      this.#local = Portaqor.createClient({ url: api, site, clientId, jobStorage: () => sessionStorage });
      this.connect(this.#local, this.hasAttribute('data-browser-alerts') ? globalThis.PortaqorBrowser : undefined);
    }

    disconnectedCallback() {
      this.#view?.close();
      this.#local?.close();
    }

    connect(client, alerts) {
      this.#view?.close();
      const { orderId } = this.dataset;
      const caseId = this.dataset.caseId.toLowerCase();
      const slot = 'checklist-' + caseId;
      const title = element('h2'), viewers = element('p'), price = element('p');
      const loading = element('p', 'Loading…'), message = element('p'), progress = element('p');
      const siteNotice = element('p'), review = element('p');
      for (const node of [loading, message, progress, siteNotice]) node.role = 'status';
      review.role = 'alert';
      const comments = element('ol'), label = element('label', 'Comment'), input = element('textarea');
      comments.setAttribute('aria-label', 'Conversation');
      input.maxLength = 2000;
      input.autocomplete = 'off';
      label.append(input);
      const actions = element('fieldset');
      actions.disabled = true;
      let ready = false, draft = '', checks = '', requested = false, quote;
      let retry, deferred = 1000;

      // Start alongside the case but never make it wait for the ERP. Only refresh a quote on request or after a pause.
      const waiting = 'Loading ERP price…', interrupted = 'No connection. Trying again…';
      async function loadPrice(signal) {
        quote = waiting;
        if (ready) price.textContent = waiting;
        const result = await client.run('order.price', { orderId }, { signal }).catch(() => undefined);
        if (signal.aborted) return;
        quote = 'ERP price: ' + (result?.amount ?? 'unavailable');
        if (ready) price.textContent = quote;
      }

      const browserAlerts = typeof alerts?.followNotifications === 'function';
      function showReview() {
        requested = true;
        if (ready) review.textContent = 'Review requested.';
      }

      function hideCase() {
        if (ready) draft = input.value;
        ready = false;
        actions.disabled = true;
        input.value = '';
        comments.replaceChildren();
        for (const node of [title, viewers, price, message, progress, siteNotice, review]) node.textContent = '';
        loading.hidden = false;
      }

      let recheck = false;
      const view = this.#view = client.mount({
        scopes: [{ name: 'case', key: caseId }, { name: 'case-form', key: caseId }],
        notifications: browserAlerts ? ['comment', 'maintenance'] : ['comment', 'maintenance', 'board.review'],
      }, {
        async read(signal) {
          recheck = false;
          loading.hidden = false;
          if (!quote) void loadPrice(signal);
          const [row, presence, board] = await Promise.all([
            client.run('case.read', { id: caseId }, { signal }),
            client.run('case.viewers', { caseId }, { signal }),
            client.run('case.comments', { caseId }, { signal }),
          ]);
          if (!row || !presence || !board) throw new Error('Case unavailable.');
          return { row, presence, board };
        },
        onData({ row, presence, board }) {
          if (recheck) return; // A read already in flight when posting was refused.
          if (!ready) input.value = draft;
          ready = true;
          if (deferred) void resume(deferred);
          actions.disabled = false;
          loading.hidden = true;
          title.textContent = row.smp_title;
          viewers.textContent = 'Viewing now: ' + presence.count;
          price.textContent = quote;
          comments.replaceChildren(...board.items.map(item => element('li',
            (item.mine ? 'You' : item.author ?? 'Service desk') + ': ' + item.smp_text)));
          progress.textContent = checks;
          if (requested) review.textContent = 'Review requested.';
        },
        onMode(mode) {
          if (mode === 'connecting' && ready) message.textContent = interrupted;
          else if (message.textContent === interrupted) message.textContent = '';
          if (mode !== 'paused') return;
          quote = undefined;
          hideCase();
        },
        onMessage(notice) {
          // Comments are all-tab hints. Read the actual message list under this contact's permissions.
          if (notice.type === 'comment') view.refresh();
          if (notice.type === 'maintenance') siteNotice.textContent = 'Maintenance scheduled.';
          // Only the active-tab delivery has an ID. Setting a banner is safe on replay.
          if (notice.type === 'board.review' && notice.deliveryId) showReview();
        },
        onError(error) {
          if (view.signal.aborted) return;
          if (['denied', 'sign_in', 'other_user'].includes(error?.code)) return view.close();
          loading.hidden = true;
          message.textContent = 'Could not refresh. Try again.';
        },
      });
      const { signal } = view;
      signal.addEventListener('abort', () => {
        clearTimeout(retry);
        draft = checks = '';
        quote = undefined;
        this.#view = undefined;
        this.replaceChildren('Board closed.');
      }, { once: true });

      function button(name, work) {
        const control = element('button', name);
        control.type = 'button';
        control.addEventListener('click', () => {
          message.textContent = '';
          view.once(name, work).catch(() => {
            if (!signal.aborted && ready) message.textContent = 'Could not complete this action.';
          });
        }, { signal });
        return control;
      }

      const post = button('Post', async signal => {
        const text = input.value.trim();
        if (!text) return;
        try {
          await client.run('case.comment', { caseId, text }, { signal });
        } catch (error) {
          if (signal.aborted || error.code !== 'denied') throw error;
          // Losing permission to post doesn't always mean losing permission to read.
          recheck = true;
          hideCase();
          message.textContent = 'Posting is not allowed.';
          view.refresh();
          return;
        }
        if (signal.aborted) return;
        if (input.value.trim() === text) input.value = '';
        if (draft.trim() === text) draft = '';
        view.refresh();
      });
      const start = button('Run checks', async signal => {
        start.disabled = true;
        try {
          const job = await client.startJob('case.checklist', { caseId, checks: 6, seconds: 1 }, { signal, remember: slot });
          if (!signal.aborted) track(job);
        } catch (error) {
          if (!signal.aborted) void resume();
          throw error;
        }
      });
      const forget = button('Forget pending checks', async () => {
        clearTimeout(retry);
        client.forgetJob(slot);
        forget.hidden = true;
        start.disabled = false;
        show('Forgot the request. The checks may still run.');
      });
      forget.hidden = true;
      const reload = button('Refresh', async () => {
        if (quote !== waiting) quote = undefined;
        view.refresh();
      });
      // Only a Notice Publisher can use these two operations.
      const announce = button('Announce maintenance', signal => client.run('maintenance.announce', { minutes: 10 }, { signal }));
      const request = button('Request review', signal => client.run('case.request-review', { caseId }, { signal }));
      actions.append(element('legend', 'Case actions'), label, post, start, forget, announce, request);
      if (browserAlerts) {
        // Call directly from the click. No prompt on load and no case data on the lock screen.
        const enable = element('button', 'Enable browser alerts');
        enable.type = 'button';
        enable.hidden = alerts.browserCapabilities().notifications !== 'default';
        enable.addEventListener('click', async () => {
          const permission = await alerts.requestNotificationPermission();
          if (signal.aborted) return;
          enable.hidden = permission !== 'default';
          if (ready) message.textContent = permission === 'granted' ? 'Browser alerts enabled.' : 'Alerts stay on this page.';
        }, { signal });
        actions.append(enable);
        alerts.followNotifications(client, {
          scopes: [{ name: 'case-form', key: caseId }], notifications: ['board.review'],
        }, {
          signal,
          describe: () => ({ title: 'Review requested', body: 'Open the case board for details.' }),
          fallback: showReview,
          onClick: () => { showReview(); if (ready) input.focus(); },
        });
      }
      this.replaceChildren(title, loading, message, siteNotice, review, viewers, price, comments, actions, progress, reload);

      function show(text) {
        checks = text;
        if (ready) progress.textContent = text;
      }

      function track(job) {
        forget.hidden = true;
        job.finished(state => {
          show('Checks: ' + state.state + (state.step ? ' · ' + state.step : ''));
        }, { signal }).then(() => {
          if (!signal.aborted) start.disabled = false;
        }).catch(() => {
          if (!signal.aborted) show('Could not follow checks. Reload the page.');
        });
      }

      // The start can commit after the first lookup. Repeat only the lookup, never the start.
      async function resume(delay = 1000) {
        if (!ready) {
          deferred = delay;
          return;
        }
        deferred = 0;
        forget.disabled = true;
        let pending = false;
        try {
          const job = await client.resumeJob(slot, () => { pending = true; });
          if (signal.aborted) return;
          if (job) return track(job);
          if (!pending) {
            forget.hidden = true;
            start.disabled = false;
            return;
          }
          show('Waiting for checks to start. Forgetting the request will not cancel it.');
          forget.hidden = forget.disabled = false;
          retry = setTimeout(() => void resume(Math.min(delay * 2, 30_000)), delay);
        } catch {
          if (!signal.aborted) show('Could not resume checks. Reload the page.');
        }
      }
      start.disabled = true;
    }
  });
})();
