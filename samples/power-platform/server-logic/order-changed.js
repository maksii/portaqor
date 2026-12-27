// Power Pages Server Logic. Assign this record only to the Order Desk web role.
async function post() {
  const refused = JSON.stringify({ accepted: false });
  try {
    if (!Server.User || Server.Context.HttpMethod !== 'POST') return refused;
    const input = JSON.parse(Server.Context.Body);
    if (!input || Object.keys(input).length !== 1 || typeof input.orderId !== 'string' ||
        !/^[a-f\d]{8}-(?:[a-f\d]{4}-){3}[a-f\d]{12}$/i.test(input.orderId) ||
        input.orderId === '00000000-0000-0000-0000-000000000000') return refused;

    // Retrieve under the session's table permissions. Skip the record cache on every request.
    const id = input.orderId.toLowerCase();
    const read = JSON.parse(Server.Connector.Dataverse.RetrieveRecord(
      'smp_orders', id, '$select=smp_orderid,smp_number', true));
    if (read.StatusCode !== 200 || read.IsSuccessStatusCode !== true || read.ServerError !== false) return refused;

    const order = JSON.parse(read.Body);
    const number = order.smp_number;
    const version = order['@odata.etag'];
    if (order.smp_orderid?.toLowerCase() !== id ||
        typeof number !== 'string' || !/^[A-Za-z0-9_-]{1,20}$/.test(number) ||
        typeof version !== 'string' || !/^[!-~]{1,150}$/.test(version)) return refused;

    const key = Server.SiteSetting.Get('Portaqor/OrderAlertKey');
    if (typeof key !== 'string' || !/^[a-f\d]{64}$/i.test(key)) return refused;

    // One event per saved order version, even if a different contact repeats the request.
    const receipt = JSON.parse(await Server.Connector.HttpClient.PostAsync(
      'https://portaqor.contoso.example/v1/hooks/orderflow/order.changed',
      JSON.stringify({ number, eventId: 'pages/' + id + '/' + version }),
      { 'x-api-key': key }, 'application/json'));
    if (receipt.StatusCode !== 202 || receipt.IsSuccessStatusCode !== true || receipt.ServerError !== false) return refused;
    const reference = JSON.parse(receipt.Body).reference;
    if (typeof reference !== 'string' || !/^[0-9A-HJKMNP-TV-Z]{4}-[0-9A-HJKMNP-TV-Z]{4}$/.test(reference)) return refused;
    return JSON.stringify({ accepted: true, reference });
  } catch {
    // Connector errors may contain private data. A lost response can still mean acceptance.
    return refused;
  }
}
