// Power Pages page script. Call after a successful save, with the order GUID.
async function notifyOrderDesk(orderId) {
  try {
    const token = await new Promise((resolve, reject) => {
      shell.getTokenDeferred().done(resolve).fail(reject);
    });
    if (typeof token !== 'string' || !token.trim()) throw new Error();
    const response = await fetch('/_api/serverlogics/order-changed', {
      method: 'POST',
      mode: 'same-origin',
      credentials: 'same-origin',
      redirect: 'error',
      headers: { 'Content-Type': 'application/json', __RequestVerificationToken: token },
      body: JSON.stringify({ orderId }),
    });
    if (response.ok) {
      const result = await response.json();
      const data = typeof result.data === 'string' ? JSON.parse(result.data) : result.data;
      if (result.success === true && data?.accepted === true && typeof data.reference === 'string' &&
          /^[0-9A-HJKMNP-TV-Z]{4}-[0-9A-HJKMNP-TV-Z]{4}$/.test(data.reference)) return data.reference;
    }
  } catch {
    // Do not display raw errors from the site.
  }
  throw new Error('Order notice unconfirmed. Check with the Order Desk before retrying.');
}
