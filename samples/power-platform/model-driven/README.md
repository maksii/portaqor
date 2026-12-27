# Request an order review from a model-driven app

The command calls the unbound Dataverse action `smp_SubmitReview` with two required GUIDs,
`OrderId` and `RequestId`. [Xrm.WebApi.online.execute](https://learn.microsoft.com/power-apps/developer/model-driven-apps/clientapi/reference/xrm-webapi/online/execute)
uses the app's signed-in session. The [Dataverse plug-in](../../DataversePlugin/README.md)
checks the user's access to the order and submits the request to Portaqor. Keep the
Portaqor address and credentials on the server.

1. Configure the plug-in, action and Portaqor caller as described in the plug-in guide.
2. Add [portaqor.js](portaqor.js) to the solution as a JavaScript web resource and publish it.
   The file runs on its own in an online app over HTTPS.
3. Add a **Request review** command to the `smp_order` main form. Choose
   [Run JavaScript](https://learn.microsoft.com/power-apps/maker/model-driven-apps/use-command-designer#use-javascript-for-actions),
   select the web resource, set the function to `PortaqorModelDriven.requestReview` and pass
   [PrimaryControl](https://learn.microsoft.com/power-apps/developer/model-driven-apps/pass-data-page-parameter-ribbon-actions#form-and-grid-context-in-ribbon-actions)
   as the only parameter. Save and publish the app.
4. Open an order, save any changes and select **Request review**. The returned `Reference`
   string confirms that Portaqor accepted the request. Staff can
   [follow the job](../../../docs/guides/operations.md#follow-a-job) to check its outcome.

Repeated clicks share one submission per order until the dialog closes. If confirmation
fails, retry manually in the same tab. The command keeps the request ID in memory and,
when available, in `sessionStorage` under a key containing the organization, user and order
IDs. This lets a retry after a reload reuse the ID. The command clears it after you dismiss
the success dialog. If you close the tab or storage is disabled and the page reloads, check
the previous request before starting another one.

## Show the notice in Power Pages

The [sample job](../../Sample.Host/Integration/OrderReview.cs) checks the workforce user's
eligibility, then sends `order.review.requested` to **Order Desk** contacts following that
order with read access. To try it, open the portal order as an eligible contact before the
employee submits the review.

On the portal, load [portal.js](portal.js) as a classic script alongside the
[Portaqor browser client](../../../docs/guides/browser-integration.md#get-the-matching-client).
On each order page, add a dedicated status element and call the helper with your existing
signed-in `client` and the displayed record's `orderId`.

```html
<p id="review-notice" role="status"></p>
```

```js
const notice = document.getElementById('review-notice');
notice.dataset.orderId = orderId;
const stop = PortaqorOrderReview.mount(client, notice);
```

Call `stop()` when removing the widget, or pass an `AbortSignal` as the third argument.
Mount each widget on its own element. Mounting again on the same element replaces its
view. The helper accepts dashed GUIDs with or without braces and follows the lowercase
`order` key. A missing or invalid ID opens no subscription.

The notice is a live hint. It has no history or user details. A reset, interrupted stream,
access refusal or session end clears the text. Each widget shares the client's connection
and leaves other views running when it closes.

## Call a different action

Declare your action in application code. Match the names and required parameter types of
your [Dataverse custom API](https://learn.microsoft.com/power-apps/developer/data-platform/custom-api).
For example, the [asynchronous webhook sample](../../../docs/guides/integrations.md#native-webhook)
uses a separate action. Use one delivery method per request.

```js
const request = PortaqorModelDriven.defineAction('smp_RequestReview', {
  OrderId: 'Guid', RequestId: 'Guid',
});

async function submit(orderId, requestId) {
  await request({ OrderId: orderId, RequestId: requestId });
}
```

`defineAction` supports required `Guid`, `String`, `Boolean` and `Int32` inputs. Each call
returns a promise for the JSON result or `undefined` for HTTP 204. A 204 from the webhook
sample confirms only the Dataverse action. The caller handles errors, duplicate clicks and
request IDs for its own actions. Errors can include a numeric `errorCode` or HTTP `status`.

Run `node --test "samples/power-platform/model-driven/*.test.mjs"` from the repository root
with Node.js 24 or later. The tests simulate Xrm responses and exercise the browser client
against a local test server.
