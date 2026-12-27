# Azure reference deployment

Deploy a host to Azure Container Apps with Azure Database for PostgreSQL, Key Vault, managed identities and Application
Insights. The templates default to [Sample.Host](../../samples/Sample.Host/Program.cs).

## Choose the host

- **Sample.Host** needs a test environment with the `smp_*` tables, columns, relationships, portal permissions
  and data shown in the [simulated environment](../../samples/environment/mirage/model.mjs). Enable change
  tracking on `smp_order` for the order catch-up. The [Dataverse solution](../dataverse-solution/README.md)
  supplies security roles only. Give both application users a separate role for the sample tables.
- **Your own host** needs its own image and settings. The Azure variant in the
  [installation guide](../../docs/guides/installation.md) adapts ServiceDesk to use the `Sample__SignIn__*`
  managed identity settings that `app.bicep` supplies. Omit callers your host does not register.

If you keep ServiceDesk's original certificate-based sign-in, use its two application users in place of step 2.
In `settings`, set `SignIn__TenantId`, `SignIn__Pages__ClientId`, `SignIn__Jobs__ClientId`,
`SignIn__Pages__CertificateFile` and `SignIn__Jobs__CertificateFile`. Point the files at the corresponding
PEMs under `/keys` and map them to vault secrets in `keyFiles`.

## Resources

| Part | Template |
| --- | --- |
| Virtual network; PostgreSQL 18 with private access only | `infrastructure.bicep` |
| Key Vault; identities `pages`, `jobs` (the two application users) and `host` | `infrastructure.bicep` |
| Container Apps environment, Log Analytics, Application Insights | `infrastructure.bicep` |
| Container app with HTTPS, and a job that upgrades the database | `app.bicep` |
| Alerts to an e-mail address | `alerts.bicep` |

## Deploy

You need the Azure CLI. The steps change your subscription and your Dataverse.

1. Write `infrastructure.local.bicepparam` in this folder. Git ignores it. Use passwords of letters and digits, at least
   16 characters.

   ```bicep
   using 'infrastructure.bicep'
   param name = 'portaqor'
   param databaseAdminPassword = readEnvironmentVariable('DATABASE_ADMIN_PASSWORD')
   param databaseServicePassword = readEnvironmentVariable('DATABASE_SERVICE_PASSWORD')
   ```

   ```sh
   az deployment group create --resource-group <group> --parameters infrastructure.local.bicepparam
   ```

2. Import [the solution](../dataverse-solution/README.md) into Dataverse, and create an
   [application user](https://learn.microsoft.com/power-platform/admin/manage-application-users#create-an-application-user)
   for each of the outputs `pagesClientId` and `jobsClientId`, with the role `Portaqor Service`.
3. Register an app in Entra ID for staff, with the redirect address `<url>/admin/signin-oidc`, and give staff their
   `Portaqor Admin` or `Portaqor Viewer` role in Dataverse.
4. Put every secret that your settings name into the vault (output `vaultName`), including portal public keys,
   staff certificate, caller key hashes and the sample's data protection certificate. You need the role "Key Vault Secrets Officer".
5. Build your host image (use [deploy/Dockerfile](../Dockerfile) for Sample.Host), push it to your registry and
   give the identity `host` (output `hostPrincipalId`) the role `AcrPull`.
6. Copy [example.bicepparam](example.bicepparam) to `app.local.bicepparam`, fill it in and deploy:

   ```sh
   az deployment group create --resource-group <group> --parameters app.local.bicepparam
   ```

7. Create the database tables, and read the job's log:

   ```sh
   az containerapp job start --resource-group <group> --name portaqor-upgrade
   ```

8. Open `<url>/health/ready`, `<url>/health/dependencies` and `<url>/admin`.
9. Add the backend's address to the portals, and each portal's origin to the settings.

## A new version

Read [Upgrade](../../docs/guides/upgrade.md) first.

1. Note the time, the point to [restore to](../../docs/guides/upgrade.md#going-back).
2. Build and push the image under a new tag.
3. If `infrastructure.bicep` changed, deploy it with the same passwords.
4. In `app.local.bicepparam`, set `upgradeImage` to the new image, leave `image`, and deploy.
5. Start the job (step 7) and wait until it has succeeded.
6. Set `image` to the new image and deploy. Done when the only revision is the new one and it is healthy:

   ```sh
   az containerapp revision list --resource-group <group> --name portaqor-host
   ```

A new secret value reaches the app within 30 minutes, or at once with `az containerapp revision restart`.

## Check a sample deployment

Run this from the repository root with an existing test case. The optional flow check writes a comment and needs
`Portaqor__Callers__flow__KeyHashes__0` in `settingsFromVault` to enable the sample's flow caller.

```bash
node deploy/azure/smoke.mjs url=https://<service> origin=https://<portal> site=<site> case-number=<number> postcode=<postcode>
```

The head of `smoke.mjs` says what it needs.

## Estimate the cost

Enter these into the [Azure pricing calculator](https://azure.microsoft.com/pricing/calculator/):

| Resource | Quantity |
| --- | --- |
| Container Apps | Instances, `cpu`, `memory`, all hours of the month, requests |
| PostgreSQL | Compute hours (twice with `highAvailability`), storage, extra backup storage |
| Log Analytics and Application Insights | Gigabytes per month, extra days of retention |
| Key Vault | Secret reads |
| Alerts, registry, private DNS zone, outbound data | One rule or item each; data sent |

Measure requests and log volume for a week.

## Choices to revisit

- The defaults, `Standard_B2s` and 0.5 vCPU with 1 GiB, are for a start. Budget 71 connections per replica with
  these settings, including 50 in the main pool, 20 in the file pool and one listener. Allow for overlapping
  revisions and maintenance when checking the [user connection limit](https://learn.microsoft.com/azure/postgresql/configure-maintain/concepts-limits#maximum-connections).
- For availability, set `minReplicas = 2` and `highAvailability = true` (not on Burstable).
- Container Apps ends a request after [240 seconds](https://learn.microsoft.com/azure/container-apps/ingress-overview).
  Keep `Portaqor:Live:StreamDuration` (200 seconds) below it.
- Key Vault has a public address, protected by Entra ID.
- Temporary files can stay in database backups for `backupRetentionDays`.
- Product metrics are not sent to Application Insights. Add an exporter in your host if you need them.
