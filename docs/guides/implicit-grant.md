# Power Pages implicit grant flow

Call any HTTP service from Microsoft Power Pages through your own .NET backend. For example, a customer can
[check their open orders](#call-an-external-service) without seeing the ERP API key or choosing whose orders to read.

Power Pages uses the [OAuth 2.0 implicit grant flow](https://learn.microsoft.com/en-us/power-pages/security/oauth-implicit-grant-flow)
to issue a signed **ID token** for the current session. Your backend verifies the caller, checks access and runs
your business logic. The service address and credentials stay on the server.

## What happens on a call

1. **The page requests a token.** The [browser client](../../src/client/README.md) posts `client_id`,
   `response_type=token`, `state` and `nonce` to `/_services/auth/token` on the page's own origin.
   It checks the response against the request and keeps the ID token in memory.
2. **The page calls your API.** For `me.get`, the client posts to `/v1/customers/operations/me.get` with the
   ID token in the `Authorization` header as a bearer token.
3. **The backend verifies the contact.** Portaqor checks the RS256 signature against the public keys pinned for
   `customers`. It checks issuer, lifetime, audience (`aud`), application ID (`appid`) and contact ID (`sub`).
   A registered operation checks that the contact is active and applies its [access rule](permissions.md).

The backend uses a separate [Dataverse application identity](installation.md#4-dataverse) for contact and
permission checks. Your operation can get the business data from an ERP, a shipping API or another service.
It doesn't need a Dataverse business table.

## Match the site, page and API

Start with a development site. If you need to create the backend too, follow the
[installation guide](installation.md) through the first `me.get` call.

1. [Upload a signing certificate](installation.md#1-the-signing-certificate-of-the-portal) for this site.
   Set `CustomCertificates/ImplicitGrantflow` to its thumbprint. Keep the private key off the backend.
2. [Register the client](installation.md#2-the-portal) in `ImplicitGrantFlow/RegisteredClientId`. Use the same value
   in all three places below. Choose this name independently of any Entra app registration.
3. In [the backend settings](installation.md#7-settings), set `Origin` to the page origin, including `https://`, and
   `Issuer` to the issuing host name. Point `PublicKeys` at your public certificate. Compare its key with
   `/_services/auth/publickey` on the site. Portaqor never trusts a replacement key automatically.

| Where | Setting | Example |
| --- | --- | --- |
| Power Pages site | `ImplicitGrantFlow/RegisteredClientId` | `portaqor` |
| Portal page | `createClient` option `clientId` | `portaqor` |
| Backend | `Portaqor:Site:ClientId` | `portaqor` |

With [the client installed](installation.md#10-the-client-and-a-page-on-the-portal) and `createClient` imported,
call the example operation from your page.

```js
const api = createClient({
  url: 'https://api.example.com',
  site: 'customers',
  clientId: 'portaqor'
});
const me = await api.run('me.get', {});
```

[Sign in and check the result](installation.md#11-the-first-signed-in-call). The contact ID should match the
signed-in contact. For `configuration`, check the site settings. For `sign_in`, check the session and
[the reason in the server log](troubleshooting.md#a-page-gets-sign_in).

## Call an external service

This example adds `orders.summary` to your own backend. It assumes your ERP accepts
`GET orders/{contactId}/summary` and returns `{"openOrders":3}`. For the Docker sample,
[look up an order price](integrations.md#read-an-order-price) instead.

**Assign the web role.** On the `customers` site, create **Order Desk** or use an existing web role
and put its name in `Rule.Roles` below. [Assign the role to one test contact](permissions.md#the-permission-model).
Leave a second active contact without the role to test a denial.

**Register the operation.** In [`FirstModule.cs`](installation.md#6-your-host), change `Register` to a method
with a `{ ... }` body. Keep the `me.get` registration inside it and add the following service and operation.
Put the `OrderSummary` record outside the class. Import `System.Net.Http.Json` if needed.

```csharp
p.Service("erp", ServiceSignIn.ApiKey("x-api-key"));

p.Operation<None, OrderSummary>("orders.summary")
    .WithoutRecord("The caller's ERP order count.")
    .OnSites("customers")
    .Allow(Rule.Roles("Order Desk"))
    .ReadOnly()
    .Handle(async (context, _, cancel) =>
    {
        var id = context.Originator.ContactId!.Value;
        var summary = await context.Service("erp")
            .GetFromJsonAsync<OrderSummary>($"orders/{id:D}/summary", cancel);
        return summary ?? throw new InvalidOperationException("Missing order summary.");
    });

public sealed record OrderSummary(int OpenOrders);
```

**Configure [the service](../contracts.md#services) on the backend.** Set `Portaqor:Services:erp:Url` to your base
address, for example `https://erp.example.com/api/`. Supply `Portaqor__Services__erp__Key` through your secret store.
For private destinations, allow only the required networks in `AllowedNetworks`. Redeploy the backend.

**Call the operation from the page.** Use the `api` client above. The page sends no contact ID, URL or ERP key.

```js
const { openOrders } = await api.run('orders.summary', {});
```

Sign in with the role and check that `openOrders` matches that contact's ERP count. A signed-in contact without the
role should get `denied` before the ERP receives a request.

Adapt the mapping and response fields in the handler. If your ERP uses a different customer number, resolve it on
the server from the verified contact. Use [a custom rule](permissions.md#when-your-application-decides) for your own
policy, or [table permissions](permissions.md#table-permission-rights) when access depends on a Dataverse row.
See [outgoing calls](../contracts.md#outgoing-calls) for other credentials and retry behavior.

## If you already have an ASP.NET Core endpoint

Inject [`IPortalIdentityVerifier`](../contracts.md#verify-a-portal-identity) and select the expected site in server code.
Your route must handle [authorization, CORS and request limits](security.md#your-own-endpoints). The verifier alone
doesn't check whether a contact is active or has permission to read a row.

A copied bearer token can be replayed. Keep the default 15-minute lifetime, use HTTPS and keep tokens out of logs
and URLs. See the [security checklist](security.md#before-you-go-live).

The [local tutorial](tutorial.md) demonstrates the portal sign-in and a case list without a Microsoft account.
The [sample ERP integration](../../samples/Sample.Host/Integration/Erp.cs) checks a Dataverse order before requesting a price.
