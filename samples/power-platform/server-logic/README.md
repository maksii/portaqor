# Notify the Order Desk from Power Pages Server Logic

After saving an order, a signed-in Order Desk member can ask connected colleagues to refresh their
lists. The page sends only the order ID to its own site. [Server Logic](order-changed.js) reads that
order under the contact's table permissions, then calls the [order alert hook](../../Sample.Host/Integration/OrderAlerts.cs).
The `orders.notify` job sends an empty `orders.changed` message to the Order Desk role.
Each reader loads the list with their own permissions.

Power Pages authorizes the contact. Portaqor authorizes and records the **system caller** `orderflow`.
The site never forwards a contact identity, session cookie, CSRF token or portal token to Portaqor.
[Server.User](https://learn.microsoft.com/power-pages/configure/server-objects#user) identifies an anonymous
session by returning null. The sample relies on the site's role assignment and uses no undocumented
contact or role fields. For a job that must run as the contact and recheck their permissions, use the
[portal client](../../../docs/guides/browser-integration.md) instead.

## Prepare the service

1. Use a test site with Server Logic enabled and the enhanced data model for
   [Key Vault-backed site settings](https://learn.microsoft.com/power-pages/configure/environment-variables-for-site-settings).
   The local simulator does not run Microsoft's Server Logic runtime.
2. Reserve the sample host's `orderflow` registration for this site. It applies to the primary
   environment's configured sites. If Power Automate already uses it, register a separate caller
   with its own key, limit `OnSites` to the intended site, add that caller to the job's `Rule.Callers`
   and update the fixed hook path in the script. See [order changes](../../../docs/guides/integrations.md#order-changes).
3. Generate 32 random bytes as 64 hex characters. Put that string in Azure Key Vault. Configure
   `Portaqor__Callers__orderflow__KeyHashes__0` on each host with `sha256:` followed by the
   [hex SHA-256 of the string](../../../docs/contracts.md#callers) without a trailing newline.
   Restart the hosts. Protect the header from logging at every proxy.
4. Provide a direct, reachable HTTPS endpoint with **TLS 1.3** and no redirects. Replace
   `portaqor.contoso.example` in [order-changed.js](order-changed.js) with its trusted host name.
   Check the tenant permits outbound calls. Restrict [Server Logic networking](https://learn.microsoft.com/power-pages/configure/server-logic-overview)
   with `ServerLogic/AllowNetworkingToAllDomains` set to false and `ServerLogic/AllowedDomains`
   set to the permitted host. Review other scripts on the site before changing these site-wide settings.

## Configure Power Pages

1. In Power Pages Management, create the site setting `Portaqor/OrderAlertKey`. Select **Environment
   Variable** as the source, choose a **Secret** variable referencing the Key Vault secret and
   [grant the site app read access](https://learn.microsoft.com/power-pages/configure/environment-variables-for-site-settings#configure-environment-variables-as-secrets).
   Sync the site after changes. Keep this value out of page templates and client scripts.
2. In design studio, [create Server Logic](https://learn.microsoft.com/power-pages/configure/author-server-logic)
   named `order-changed` in **Set up**. Under **Add roles**, assign only **Order Desk**.
   Replace the generated methods with [order-changed.js](order-changed.js). Keep it server-side.
3. Give this role scoped **Read** permission on the sample `smp_order` table, for example through
   the order's account relationship. Check the member's other roles for broader permissions.
   [RetrieveRecord](https://learn.microsoft.com/power-pages/configure/server-objects#dataverse) uses the
   entity set `smp_orders` and selects `smp_orderid` and `smp_number`. This example accepts order
   numbers of 1–20 ASCII letters, digits, underscores or hyphens. Use non-sensitive numbers.
4. Add [page.js](page.js) to the page's JavaScript. In an async save handler, after the save succeeds,
   pass the saved order's GUID without braces. Here `status` is a page element for the confirmation.

   ```js
   try {
     const reference = await notifyOrderDesk(orderId);
     status.textContent = 'Notice accepted. Reference ' + reference + '.';
   } catch (error) {
     status.textContent = error.message;
   }
   ```

The page obtains a [CSRF token](https://learn.microsoft.com/power-pages/configure/server-logic-operations)
from the Power Pages shell for `POST /_api/serverlogics/order-changed`. The server script uses
[HttpClient.PostAsync](https://learn.microsoft.com/power-pages/configure/server-objects#httpclient) with
the key in `x-api-key`. The stored event contains the order number and an event ID built from the
order GUID and opaque [Dataverse ETag](https://learn.microsoft.com/power-apps/developer/data-platform/webapi/perform-conditional-operations-using-web-api#etags-and-resource-versioning).
If the connector omits the ETag, the script stops before calling Portaqor.

## Check the result

Run `node --test samples/power-platform/server-logic/order-changed.test.mjs` from the repository root.
The tests mock the page, both connectors and the site setting. Verify the following on a test site.

- A signed-out visitor, a contact without the role, a request without CSRF and a member asking about
  another account's inaccessible order should all produce no incoming event.
- A member with read access gets a reference after HTTP 202. Find it in
  [Incoming events](../../../docs/guides/operations.md#the-staff-page) and check both the event job
  and `orders.notify`. Confirm that an authorized connected reader sees the refresh hint.
- Repeat on the same saved version. Expect the original reference and a higher duplicate count during
  [event retention](../../../docs/contracts.md#incoming-calls). A newer version creates a new event.

A lost response can mean the service already accepted the event. Check before retrying. The order save
and this notification are separate requests. This manual refresh cannot prove a change occurred,
guarantee delivery to offline readers or recover every edit. For automatic change detection, use a
[Dataverse webhook](../../../docs/guides/integrations.md) or [catch-up](../../../docs/guides/integrations.md#catch-up).
