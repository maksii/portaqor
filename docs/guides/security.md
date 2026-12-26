# Security

What Portaqor checks, what you do before you go live, and what it cannot protect you from.

## What is checked on each call

- The portal token: signature with your pinned public key, issuer, client ID and expiry.
- The origin of the page.
- The contact is active.
- The [rule](permissions.md) of the operation, for the rows the call reads or changes.
- Only declared columns are read or written.
- Input validation and limits on size, rate and time.

Jobs, live updates and files have rules of their own.

## Your own endpoints

[Verifying a portal identity](../contracts.md#verify-a-portal-identity) tells you who holds a signed token for the site
you chose. A disabled contact can still have a valid token. The verifier never checks contact status, roles or permissions.

On your own route, deny access unless your policy allows the action and the specific data. Check contact status when
required. Set up CORS and preflight for the portal origin, request limits, validation and audit on that route. Keep the
token out of URLs and logs. Registered Portaqor operations still run their own checks.

## Before you go live

### Portal

1. Keep the token lifetime at its default, 15 minutes. A copied token works until it expires.
2. Use a separate RSA certificate for each portal and guard its private key. Its holder can create a token for any contact.
   Portaqor takes only the public key.
3. Set a [content security policy](https://learn.microsoft.com/power-pages/security/manage-content-security-policy) with your
   backend in `connect-src` and no script sources you do not need.
4. Do not write data into a page as HTML.
5. If you allow `.js` attachments to upload the browser client, block them again if nothing else needs them.
6. Limit who may edit note subjects. The subject records who uploaded a file.

### Backend

1. Use two application users with the role `Portaqor Service` and a role for your tables with only the rights you need. Never
   System Administrator.
2. Give `Portaqor Act For Contacts` to the two application users only where a site uses `"ActAs": "PortalUser"`.
3. Run `check` and read the open and public registrations it lists.
4. Make an operation public only if you must, with tight limits and a bot check.
5. Keep secrets in a vault or in protected environment variables.
6. Set `Portaqor:Proxy` to your own proxy only. A wrong value lets callers fake their address.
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

1. Give `Portaqor Admin` only to people who may cancel, retry and send again. Give others `Portaqor Viewer`.
2. Read the warnings on the Overview page of the [staff page](operations.md#the-staff-page) after each start.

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
- Guessing from many addresses is slowed, not stopped.
- Portaqor does not unpack uploaded files. Set size limits in code that does.

Report a vulnerability as described in [SECURITY.md](../../SECURITY.md).
