// Power Pages only. Each status element owns one view on the page's signed-in client.
(() => {
  'use strict';
  if (globalThis.PortaqorOrderReview) return;
  const views = new WeakMap();

  function orderKey(element) {
    const raw = element.dataset?.orderId;
    if (typeof raw !== 'string') return;
    const id = raw.startsWith('{') && raw.endsWith('}') ? raw.slice(1, -1) : raw;
    if (/^[\da-f]{8}-(?:[\da-f]{4}-){3}[\da-f]{12}$/i.test(id) &&
        id !== '00000000-0000-0000-0000-000000000000') return id.toLowerCase();
  }

  function mount(client, element, signal) {
    if (!element) return () => {};
    views.get(element)?.close();
    const clear = () => { element.textContent = ''; };
    clear();
    const key = orderKey(element);
    if (!key || signal?.aborted) return () => {};

    let active = false, replay = false;
    function show() {
      if (!active || view.signal.aborted) return;
      if (orderKey(element) !== key) return view.close();
      const text = 'A review was requested for this order.';
      if (element.textContent !== text) element.textContent = text;
    }

    // An ordinary scoped message needs no OneActiveTab claim or separate connection.
    const view = client.mount({ scopes: [{ name: 'order', key }] }, {
      signal,
      onMessage(message) {
        if (message.type !== 'order.review.requested' || message.scope !== 'order' || message.key !== key) return;
        if (active) show();
        else replay = true;
      },
      onMode(mode) {
        active = mode === 'live' || mode === 'polling';
        // A replay can precede the new ready event. Wait for refusal and reset processing.
        if (!active) clear();
        else if (replay) queueMicrotask(show);
        replay = false;
      },
      onReset: clear,
      onError: clear,
    });
    views.set(element, view);
    // mount also aborts on refusal, session loss and page disposal.
    view.signal.addEventListener('abort', () => {
      views.delete(element);
      clear();
    }, { once: true });
    return view.close;
  }

  globalThis.PortaqorOrderReview = Object.freeze({ mount });
})();
