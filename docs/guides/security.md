# Security

A [Power Pages ID token](implicit-grant.md) identifies a contact. Each operation needs a rule that decides what
that contact can do. Review the [deployment checklist](#before-you-go-live) before accepting real traffic.

## What is checked on each call

For a signed-in page calling a registered operation, Portaqor checks the following before returning data.

- The request comes with the expected origin and a supported client version.
- The ID token has a valid signature under a pinned public key, the expected issuer and client ID, a contact ID
  and a valid lifetime.
- The contact is active. The [operation's rule](permissions.md) allows the requested action on the relevant rows.
- The handler uses only declared columns. Input validation and size, rate and time limits apply.

Jobs, live subscriptions and files have separate rules. For anonymous visitors, [public operations](permissions.md#public-operations)
require explicit registration and limits.

For [SignalR](signalr.md), allow only the configured portal origins at the WebSocket endpoint.
The first subscription carries the portal credential in its message. Keep WebSocket payloads out of
logs and traces, including in the proxy. The host checks the subscription and rechecks access while
the connection stays open.

## Your own endpoints

For an existing ASP.NET Core route, select the site in server code and use
[`IPortalIdentityVerifier`](../contracts.md#verify-a-portal-identity). It checks the request headers, origin and token.
A disabled contact can still have a valid token.

Reject requests that fail verification. Then check the contact's status where required and authorize the action
on the specific data. Your route also needs CORS and preflight handling for the portal origin, request limits,
validation and audit. Keep bearer tokens out of URLs and logs. Registered operations still enforce their own rules.

## Before you go live

### Portal

1. Keep the default 15-minute token lifetime. A copied bearer token can be replayed. Portaqor allows 60 seconds of clock skew.
2. Use a separate RSA certificate for each portal and guard its private key. Its holder can create a token for any contact.
   Portaqor takes only the public key.
3. Set a [content security policy](https://learn.microsoft.com/power-pages/security/manage-content-security-policy) with your
   backend in `connect-src` and no script sources you do not need.
4. Render untrusted text with `textContent`. Never insert it as HTML.
5. If you allow `.js` attachments to upload the browser client, block them again if nothing else needs them.
6. Limit who may edit note subjects. The subject records who uploaded a file.

### Backend

1. Give the pages and jobs application users `Portaqor Service` and only the privileges they need on your tables.
   Never assign System Administrator.
2. Grant `Portaqor Act For Contacts` to both users only for [`"ActAs": "PortalUser"`](permissions.md#the-permission-model).
3. Run `check` and read the open and public registrations it lists.
4. Make an operation public only if you must, with tight limits and a bot check.
5. Keep secrets in a vault or protected environment variables. For [external calls](implicit-grant.md#call-an-external-service),
   configure the destination on the server. Derive the contact ID from the verified identity. Never forward the
   portal token to the external service or accept an outbound URL from the browser.
6. Trust only your own proxy in [`Portaqor:Proxy`](../contracts.md#proxy). A wrong value lets callers fake their address.
7. Let the proxy limit open connections for each address.
8. Register Dataverse webhooks as asynchronous, with a key in a header.
9. Register an `IFileScanner` if uploads must be scanned.

### Database

1. Require encrypted connections and allow no public access.
2. Set `log_parameter_max_length = 0` and `log_parameter_max_length_on_error = 0`, so that values stay out of the server log.
3. Dump with `--no-unlogged-table-data`. Disk snapshots can still hold temporary files.
4. Set `idle_in_transaction_session_timeout`. An open writing transaction on the server delays events.
5. [Encrypt the Data Protection keys](#data-protection-keys) if readers of the database or its backups must not use them.

### Staff

1. Reserve `Portaqor Admin` for staff who can cancel, retry or resubmit work. Give read-only staff `Portaqor Viewer`.
2. After each start, review the warnings under **Overview** on the [staff page](operations.md#the-staff-page).

## Data Protection keys

Portaqor stores the ASP.NET Core Data Protection keys in PostgreSQL. They are unencrypted unless your host encrypts them
[with a key outside the database](https://learn.microsoft.com/aspnet/core/security/data-protection/implementation/key-encryption-at-rest).
The sample does it with a certificate in [`KeyProtection.cs`](../../samples/Sample.Host/Hosting/KeyProtection.cs). Call it
before `AddPortaqor`.

## What Portaqor cannot protect you from

- A script injected into a portal page can request tokens and act as the user.
- A copied token or webhook key works for whoever has it.
- A grant or a linked row can change between the permission check and the write.
- Your own code with `AsApplication` has all rights of the application user.
- An attacker can spread guesses across many addresses to evade per-address limits.
- Portaqor does not unpack uploaded files. Set size limits in code that does.

Report a vulnerability as described in [SECURITY.md](../../SECURITY.md).
