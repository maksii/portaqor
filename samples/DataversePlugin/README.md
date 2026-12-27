# Submit an order review from Dataverse

An employee calls the global action `smp_SubmitReview` with an order ID and a request ID. Dataverse
checks the execute privilege. [OrderReview.cs](OrderReview.cs) reads the order as the initiating user,
sends the request and returns a Portaqor `Reference`. Alternatively, register the same plug-in after
order creation to submit automatically.

The [sample host](../Sample.Host/Integration/OrderReview.cs) accepts the request from the
`workforce` system caller. It checks the organization and authorizes the named job against the
current user and order. The user must be an enabled, read-write Entra user who owns the active,
open order. The job alerts authorized **Order Desk** subscribers following that order.
A reference confirms receipt. Check the job for the outcome.

## Build and test

Use the repository's [.NET SDK](../../global.json). The plug-in targets
[.NET Framework 4.6.2](https://learn.microsoft.com/power-apps/developer/data-platform/supported-customizations#support-for-net-framework-versions)
and references the [Dataverse SDK](https://www.nuget.org/packages/Microsoft.CrmSdk.CoreAssemblies/9.0.2.60).
Run from this directory. The offline checks exercise the SDK execution context, row authorization,
the exact HTTP request, both credential types, failures and retries with simulated services.

```sh
dotnet build -c Release -p:PluginTests=true
mono bin/Release/tests/net462/DataversePlugin.Tests.exe
```

On Windows run the EXE directly. For deployment, use your own strong-name key outside the checkout.
If needed, create one once with the [Strong Name tool](https://learn.microsoft.com/dotnet/framework/tools/sn-exe-strong-name-tool).
Keep it private and reuse it for assembly updates.

```sh
dotnet build -c Release -p:PluginKeyFile=/absolute/path/to/plugin.snk
sn -vf bin/Release/signed/net462/Sample.DataversePlugin.dll
```

The regular solution build is unsigned. Register only the signed `Sample.DataversePlugin.dll`.
Dataverse supplies the SDK assemblies. Managed identity also requires certificate signing before
registration.

## Prepare the host

Use a test environment and a backend reachable from the
[Dataverse sandbox](https://learn.microsoft.com/power-apps/developer/data-platform/access-web-services)
over HTTPS on port 443. Set up the sample's `smp_order` table with user ownership and
[`smp_status` choices](../Sample.Host/Orders/CloseOrders.cs), or adapt both ends to your own schema.
Give the jobs application user read access to the order and user fields checked by
[`OpenOrderOwner`](../Sample.Host/Integration/OrderReview.cs).

Choose one credential per environment. Configure every host that accepts or processes the event.
Restrict who can change the registered assembly and step settings. Anyone with the caller credential
can assert a Dataverse user. The plug-in takes the organization and user IDs exclusively from
the execution context. An app using a shared service account will submit as that account.

### Power Platform managed identity

1. Register the backend API in Entra with the application ID URI `api://<api-app-id>`. Use a separate
   app registration or user-assigned managed identity for the plug-in.
2. Follow [Microsoft's managed identity setup](https://learn.microsoft.com/power-platform/admin/set-up-managed-identity).
   Certificate-sign the strong-named DLL, register it, configure the federated credential for the
   environment and certificate, and bind the Dataverse managed identity record to the assembly.
   Grant the plug-in identity application access to the backend API.
3. For version 2 access tokens, set these host variables with GUIDs for the tenant, API and caller.

   ```text
   Portaqor__Callers__workforce__Issuer=https://login.microsoftonline.com/<tenant-id>/v2.0
   Portaqor__Callers__workforce__Audience=<api-app-id>
   Portaqor__Callers__workforce__ClientIds__0=<plug-in-identity-client-id>
   ```

   For version 1 tokens use `https://sts.windows.net/<tenant-id>/` and match the
   [audience](https://learn.microsoft.com/entra/identity-platform/claims-validation#validate-the-audience)
   exactly, often `api://<api-app-id>`.
4. Put `backend.example.com managed <api-app-id>` in **Secure Configuration**. Replace the host
   and GUID. The step requests an application token for `api://<api-app-id>/.default`.
   A failed token request stops the step.

### Dedicated API key

Generate a random key of at least 32 characters, for example 32 random bytes encoded as hex.
Store `sha256:<hex digest>` of the exact key text in
`Portaqor__Callers__workforce__KeyHashes__0`. Leave `Issuer` unset.
Put `backend.example.com <key>` in **Secure Configuration**, replacing the DNS name and key.
Use one space between them. The plug-in sends the key in `x-api-key`. Keep it out of app formulas,
URLs, unsecure configuration and solution source.

## Register a step

Use the [Plug-in Registration Tool](https://learn.microsoft.com/power-apps/developer/data-platform/register-plug-in).
Select **Sandbox**, **Database** and `Sample.DataversePlugin.OrderReview`. Use **Calling User**
and **PostOperation**. Set **Unsecure Configuration** to the Dataverse organization GUID from
`WhoAmI`. Enter the secure setting above separately in each target environment.
Add the assembly and the step to your solution.

| Trigger | Message | Primary entity | Mode | Request ID |
| --- | --- | --- | --- | --- |
| Employee submits an order | `smp_SubmitReview` | Leave blank | Synchronous | Required `RequestId` input |
| Every new order | `Create` | `smp_order` | Asynchronous | Dataverse `OperationId` |

For the first option, [create the global action](setup/README.md) before registering the step.
Use required Guid inputs `OrderId` and `RequestId`, String output `Reference` and a restricted
**Execute Privilege Name**. Set **Allowed Custom Processing Step Type** to **Sync and Async**,
leave **Plugin Type** unset and keep the API public to Dataverse clients.
[Microsoft documents this separate step](https://learn.microsoft.com/power-apps/developer/data-platform/custom-api#known-issues-with-custom-apis)
for secure configuration. A missing or disabled step can leave the action without a reference.

Call the action on its own for an already committed order. A synchronous PostOperation step can hold
a Dataverse transaction open during token acquisition and delivery. The HTTP timeout is ten seconds.
A later rollback cannot undo delivery. Use the asynchronous Create option for work that depends
on a committed row. Enabling both triggers can produce two distinct requests for the same order.

## Check delivery and retry

On a test order you own, submit once with a fresh request GUID. Search for the reference on the
[staff page](../../docs/guides/operations.md#follow-a-job). Check both `hook:workforce:order.review`
and `workforce.review`. Repeat the same request as the same user and verify that the reference
stays the same. Portaqor deduplicates by organization, initiating user and request ID within the
caller's retention window. Use a fresh ID for every new request, including a different order.

After an uncertain synchronous response, retry with the **same** order and request IDs.
The asynchronous step asks [Dataverse to retry](https://learn.microsoft.com/power-apps/developer/data-platform/handle-exceptions)
on HTTP 408, 429, server errors, network failures or an unreadable receipt. Check failed
**System Jobs** for delivery issues. The step never follows redirects or logs response bodies.

## Reuse the sender

[PortaqorEvent.cs](PortaqorEvent.cs) handles the secure settings, authentication and receipt.
For another registered hook, instantiate `PortaqorEvent<YourPayload>` with the caller and event names
fixed in code. Send only fields from a validated request and a trusted execution context.
Match the host's JSON property names and register the operation-specific authorization rule there.
The sender posts to `/v1/hooks/{caller}/{event}` and expects HTTP 202 with a reference.
Business results arrive through the worker's chosen delivery channel.
