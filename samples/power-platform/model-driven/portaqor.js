// Classic JavaScript web resource for online model-driven apps.
(() => {
  'use strict';
  if (globalThis.PortaqorModelDriven) return;

  function guid(value) {
    if (typeof value !== 'string') return;
    const id = value.startsWith('{') && value.endsWith('}') ? value.slice(1, -1) : value;
    if (/^[\da-f]{8}-(?:[\da-f]{4}-){3}[\da-f]{12}$/i.test(id) &&
        id !== '00000000-0000-0000-0000-000000000000') return id.toLowerCase();
  }

  const types = {
    Guid: guid,
    String: value => typeof value === 'string' ? value : undefined,
    Boolean: value => typeof value === 'boolean' ? value : undefined,
    Int32: value => Number.isInteger(value) && value >= -2147483648 && value <= 2147483647 ? value : undefined,
  };

  // Declare an action once, then give each concurrent call its own request.
  function defineAction(operationName, parameters = {}) {
    if (typeof operationName !== 'string' || !/^[a-z][a-z\d]*_[a-z][a-z\d_]*$/i.test(operationName))
      throw new TypeError('Expected a publisher-prefixed Dataverse action name.');
    if (!parameters || typeof parameters !== 'object' || Array.isArray(parameters))
      throw new TypeError('Expected parameter names and types.');
    const parameterTypes = {};
    const metadata = { operationName, operationType: 0, boundParameter: null, parameterTypes };
    class Request {
      getMetadata() { return metadata; }
    }

    const fields = Object.entries(parameters);
    for (const [name, type] of fields) {
      if (!/^[a-z][a-z\d_]*$/i.test(name) || name in Request.prototype ||
          typeof type !== 'string' || !Object.hasOwn(types, type)) throw new TypeError('Invalid action parameter.');
      parameterTypes[name] = { typeName: 'Edm.' + type, structuralProperty: 1 };
    }
    return async (input = {}) => {
      if (!input || typeof input !== 'object' || Array.isArray(input) || Object.keys(input).length !== fields.length)
        throw new TypeError('Expected the declared action parameters.');
      const request = new Request();
      for (const [name, type] of fields) {
        const value = Object.hasOwn(input, name) ? types[type](input[name]) : undefined;
        if (value === undefined) throw new TypeError('Invalid action parameter ' + name + '.');
        // Xrm reads the guid member for Edm.Guid. Passing the string directly sends "undefined".
        request[name] = type === 'Guid' ? { guid: value } : value;
      }

      const xrm = globalThis.Xrm;
      const online = xrm?.WebApi?.online;
      if (typeof online?.execute !== 'function' || xrm.Utility?.getGlobalContext?.()?.client?.isOffline?.())
        throw new Error('Open the model-driven app online to run this action.');
      let response;
      try {
        response = await online.execute(request);
      } catch (fault) {
        // Server diagnostics can include private details. Keep only the numeric Dataverse code.
        const error = new Error('Dataverse did not confirm the action.');
        if (Number.isInteger(fault?.errorCode)) error.errorCode = fault.errorCode;
        throw error;
      }
      if (!response?.ok) {
        const error = new Error('Dataverse did not confirm the action.');
        if (Number.isInteger(response?.status)) error.status = response.status;
        throw error;
      }
      if (response.status === 204) return;
      try {
        return await response.json();
      } catch {
        throw new Error('Dataverse returned an unreadable action result.');
      }
    };
  }

  const submit = defineAction('smp_SubmitReview', { OrderId: 'Guid', RequestId: 'Guid' });
  const reviews = new Map();

  function reviewFor(orderId) {
    // Partition tab-local retries only. Dataverse authenticates the user independently.
    const context = globalThis.Xrm.Utility?.getGlobalContext?.();
    const org = guid(context?.organizationSettings?.organizationId);
    const user = guid(context?.userSettings?.userId);
    const key = org && user ? 'portaqor:smp_SubmitReview:' + org + ':' + user + ':' + orderId : orderId;
    if (reviews.has(key)) return reviews.get(key);
    let requestId;
    try {
      if (org && user) {
        requestId = guid(sessionStorage.getItem(key)) ?? crypto.randomUUID();
        sessionStorage.setItem(key, requestId);
      }
    } catch { /* Storage may be disabled. Keep the ID in memory. */ }
    const review = {
      requestId: requestId ?? crypto.randomUUID(),
      complete() {
        reviews.delete(key);
        try {
          if (org && user && sessionStorage.getItem(key) === review.requestId) sessionStorage.removeItem(key);
        } catch { /* Storage may be disabled. */ }
      },
    };
    reviews.set(key, review);
    return review;
  }

  // Command bar handler. Read the form only while the command's context is valid.
  async function requestReview(primaryControl) {
    const navigation = globalThis.Xrm?.Navigation;
    if (typeof navigation?.openAlertDialog !== 'function') throw new Error('Open the order in a model-driven app.');
    const notify = text => navigation.openAlertDialog({ title: 'Order review', text });
    const entity = primaryControl?.data?.entity;
    const orderId = guid(entity?.getId?.());
    if (entity?.getEntityName?.() !== 'smp_order' || !orderId || entity.getIsDirty?.() !== false)
      return notify('Open a saved order and save any changes before requesting a review.');
    if (typeof globalThis.crypto?.randomUUID !== 'function')
      return notify('Open the app in a browser that can generate a request ID over HTTPS.');

    const review = reviewFor(orderId);
    if (review.pending) return review.pending;
    review.pending = send().finally(() => { review.pending = undefined; });
    return review.pending;

    async function send() {
      let reference;
      try {
        const result = await submit({ OrderId: orderId, RequestId: review.requestId });
        reference = result?.Reference;
      } catch {
        // Even a lost response can mean the request was accepted. Retain the ID for a manual retry.
      }
      if (typeof reference !== 'string' || !/^[0-9A-HJKMNP-TV-Z]{4}-[0-9A-HJKMNP-TV-Z]{4}$/.test(reference)) {
        await notify('Review unconfirmed. Check your connection and permissions. Retry here to reuse request ' + review.requestId + '.');
        return;
      }
      await notify('Review request accepted. Reference ' + reference + '.');
      review.complete();
      return reference;
    }
  }

  globalThis.PortaqorModelDriven = Object.freeze({ defineAction, requestReview });
})();
