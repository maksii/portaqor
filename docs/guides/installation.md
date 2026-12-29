# Connect Power Pages to your .NET backend

<a id="set-it-up-from-zero"></a>

Call `me.get` from a development site to display the signed-in contact's ID and the site name.
This first operation needs no business table.

Power Pages signs an ID token for the page using the [OAuth 2.0 implicit grant flow](implicit-grant.md).
Your backend verifies the token and checks access. It uses separate Microsoft Entra identities to call Dataverse.

If you don't have a site, create a [trial](https://learn.microsoft.com/power-pages/getting-started/trial-signup)
or a [developer site](https://learn.microsoft.com/power-pages/getting-started/developer-sites).
To stay local, use the [simulator tutorial](tutorial.md).

Replace the examples below with your values.

| Placeholder | Meaning | Example |
| --- | --- | --- |
| Portal address | Your Power Pages site | `portal.example.com` |
| Backend address | Where your backend answers | `api.example.com` |
| Site name | The site name in the API path and client settings | `customers` |
| Client ID of the portal | A name you register in Power Pages for this API | `portaqor` |

## What you need

| Part | Requirement |
| --- | --- |
| Portal | A Power Pages site, and the right to change its site settings, web files, pages and custom certificates |
| Dataverse | The environment of the portal, and its System Administrator role |
| Microsoft Entra ID | The right to register applications |
| PostgreSQL | Version 16 or later, and a user who can make roles and databases |
| Hosting | A .NET 11 host with an HTTPS address accessible to your users |
| Tools | [.NET 11 SDK](https://dotnet.microsoft.com/download), Bash, OpenSSL, curl and tar. Use [cosign](https://docs.sigstore.dev/cosign/system_config/installation/) to verify release downloads |
| Dataverse solution and source builds | A [Portaqor checkout](https://github.com/maksii/portaqor), Git and [Node.js](https://nodejs.org) 24 or later |

For Azure Container Apps or a single Docker host, [check which steps to replace](#variants) before you start.
Use a private folder outside the repository for certificates. The OpenSSL commands write unencrypted private keys.
In Git Bash on Windows, run `export MSYS_NO_PATHCONV=1` before using `-subj`.

## 1. The signing certificate of the portal

Use a separate RSA certificate of at least 2048 bits for each portal. Microsoft's [certificate requirements](https://learn.microsoft.com/en-us/power-pages/admin/manage-custom-certificates#add-new-certificate)
include a trusted certificate authority, all intermediates, SHA-2 and the *server authentication* extended key usage.
Keep the custom domain's TLS certificate separate.

**Request a certificate.** Generate a key and a signing request. Send only `portal.csr` to your certificate authority.

```bash
openssl req -new -newkey rsa:2048 -nodes -keyout portal.key -out portal.csr \
  -subj "/CN=portal.example.com" -addext "extendedKeyUsage=serverAuth"
```

Save the issued certificate as `portal.crt` and the intermediates as `chain.pem`.

**Local test only.** To try the export steps with a self-signed certificate, use this command instead.
Power Pages may reject it. Use a trusted certificate for the site.

```bash
openssl req -x509 -newkey rsa:2048 -sha256 -days 365 -nodes -keyout portal.key -out portal.crt \
  -subj "/CN=portal.example.com" -addext "extendedKeyUsage=serverAuth"
```

**Export the PFX.** Choose a long password. Power Pages requires TripleDES encryption for this file.
For the self-signed test, omit `-certfile chain.pem`.

```bash
openssl pkcs12 -export -inkey portal.key -in portal.crt -certfile chain.pem -out portal.pfx \
  -keypbe PBE-SHA1-3DES -certpbe PBE-SHA1-3DES -macalg sha1
```

**Export the public certificate for your backend.**

```bash
openssl x509 -in portal.crt -out customers.pem
```

> [!WARNING]
> Anyone with the signing key can impersonate any contact. Protect `portal.pfx` and `portal.key` and delete unneeded
> copies. Give Portaqor only `customers.pem`.

Record the expiry date with `openssl x509 -in portal.crt -noout -enddate` and plan the [replacement](certificate-replacement.md).

**Upload the PFX.** In the [Power Platform admin center](https://admin.powerplatform.microsoft.com), go to **Manage** >
**Power Pages** > **Your sites** and choose your site. Under **Security** > **Custom Certificates**, choose
**New**, select `portal.pfx` under **File**, enter the password and select **OK**.

Alternatively, use the [Power Platform CLI preview](https://learn.microsoft.com/en-us/power-platform/developer/cli/reference/power-pages#pac-power-pages-upload-certificate)
with your **Site ID**. The password passes through a process argument, so prefer the admin center on shared machines.

```bash
read -r -p 'Site ID: ' SITE_ID
read -r -s -p 'PFX password: ' PFX_PASSWORD
pac power-pages upload-certificate --id "$SITE_ID" --cert-type MANAGED --file portal.pfx --password "$PFX_PASSWORD"
unset PFX_PASSWORD
pac power-pages get-certificates-by-portal --id "$SITE_ID" --cert-type MANAGED
```

Copy the uploaded certificate's **thumbprint** for step 2. A site accepts two certificates. Uploading a third
can return `HTTP 400`. A removed certificate may be refused later. OpenSSL 3 defaults to AES-256, which Power Pages
rejects for PFX uploads.

## 2. The portal

Open **Portal Management** (**Power Pages Management** for the enhanced data model). Go to **Website** >
**Site Settings** and select your website on each record. Create or edit the first two
[OAuth 2.0 implicit grant settings](https://learn.microsoft.com/en-us/power-pages/security/oauth-implicit-grant-flow)
and save. Leave the last two settings at their defaults.

| Name | Value |
| --- | --- |
| `CustomCertificates/ImplicitGrantflow` | Paste the thumbprint from step 1 to select the signing certificate |
| `ImplicitGrantFlow/RegisteredClientId` | Add `portaqor`. Preserve existing IDs, separated by `;`. Each ID allows up to 36 letters, digits and hyphens |
| `ImplicitGrantFlow/TokenExpirationTime` | Leave unset for 15 minutes |
| `Connector/ImplicitGrantFlowEnabled` | Enabled by default. If set to `False`, enable it for this flow |

A copied token can be reused during its lifetime. Keep the default expiry.

**Check the published key.** Compare the portal's public key with the one you exported.

```bash
curl -s https://portal.example.com/_services/auth/publickey
openssl x509 -in customers.pem -pubkey -noout
```

For a private site, open the public key URL in a signed-in browser. The portal redirects unauthenticated requests to
sign-in. Allow a few minutes for changes to take effect. If the keys differ, check the thumbprint before proceeding.

Record these values for [step 7](#7-settings).

| Setting of Portaqor | Where it comes from |
| --- | --- |
| `WebsiteId` | Open the website under **Websites** and copy the `id=` value, also shown as **Website Record** in the admin center. Use this value even if the Site ID used for upload differs |
| `Issuer` | The address of the site without `https://`. With a custom domain, give both host names as a list |
| `Origin` | The address of the pages, such as `https://portal.example.com`, without a slash at the end |
| `ClientId` | `portaqor` |
| `PermissionModel` | `Standard`, or `Enhanced` when the site uses [enhanced authorization](permissions.md#the-permission-model) |

## 3. Microsoft Entra

Use separate application identities for page requests and jobs so they have independent per-user request limits.
[Azure Container Apps](#variants) can use managed identities. For certificate sign-in, stay in your private certificate folder.

**Generate certificates.** Omit `admin` if you plan to skip the staff page.

```bash
for name in pages jobs admin; do
  openssl req -x509 -newkey rsa:2048 -sha256 -days 365 -nodes -keyout $name.key -out $name.crt -subj "/CN=portaqor-$name"
  cat $name.crt $name.key > $name.pem
done
```

**Register each app.** In the [Microsoft Entra admin center](https://entra.microsoft.com), open **Entra ID** >
**App registrations** > [**New registration**](https://learn.microsoft.com/entra/identity-platform/quickstart-register-app).

| Registration | Supported account types | Redirect URI | Certificate |
| --- | --- | --- | --- |
| Portaqor pages | Single tenant | None | `pages.crt` |
| Portaqor jobs | Single tenant | None | `jobs.crt` |
| Portaqor staff (for [step 12](#12-the-staff-page)) | Single tenant | Platform **Web**: `https://api.example.com/admin/signin-oidc` | `admin.crt` |

Upload only the `.crt` files under **Certificates & secrets** > **Certificates**. Add no API permissions. Record each
**Application (client) ID** and the **Directory (tenant) ID**.

## 4. Dataverse

1. **Pack the security roles.** From the root of a Portaqor checkout matching your release, run the following command.

   ```bash
   (cd deploy/dataverse-solution && node pack.mjs out/Portaqor.zip)
   ```

2. **Import the ZIP.** In [Power Apps](https://make.powerapps.com), choose the portal's environment, then
   **Solutions** > **Import solution** > **Browse**. Select `deploy/dataverse-solution/out/Portaqor.zip`, then
   **Next** > **Import**. Check for `Portaqor Service`, `Portaqor Act For Contacts`, `Portaqor Admin` and `Portaqor Viewer`.
   If a privilege is missing, [repack for your data model](../../deploy/dataverse-solution/README.md#pack-and-import).
3. **Create two [application users](https://learn.microsoft.com/en-us/power-platform/admin/manage-application-users#create-an-application-user).**
   In the Power Platform admin center, open **Manage** > **Environments**, choose the environment, then open
   **Settings** > **Users + permissions** > **Application users**. Select **New app user** > **Add an app**.
   Choose `Portaqor pages`, set the business unit and assign **Portaqor Service** under **Security roles**.
   Save and create the user. Repeat for `Portaqor jobs`.
4. **Grant access to business tables when you add operations.** Give the application users a role with only the
   Read, Create, Write, Delete, Append and Append To privileges they need. Portaqor refuses System Administrators
   outside `Development`. Grant `Portaqor Act For Contacts` only for `"ActAs": "PortalUser"`.
   Its holder can act as any contact.

Record the **Environment URL** (`https://example.crm.dynamics.com`). For [files](files.md), enable notes on the table.
[Catch-up](integrations.md#catch-up) needs change tracking. Once enabled, it can't be turned off.

## 5. PostgreSQL

1. **Create two login roles and the database.** Run these commands in `psql`. The schema owner runs `upgrade`.
   The service connects as `portaqor_service` and owns nothing.

   ```sql
   CREATE ROLE portaqor_owner LOGIN;
   CREATE ROLE portaqor_service LOGIN;
   CREATE DATABASE portaqor OWNER portaqor_owner;
   ```

   Run [`\password portaqor_owner` and `\password portaqor_service`](https://www.postgresql.org/docs/current/app-psql.html)
   separately in `psql`. Choose distinct random passwords. If another role owns the database, run
   `GRANT CREATE ON DATABASE portaqor TO portaqor_owner;`.
2. **Keep values out of the server log.** Set `log_parameter_max_length = 0` and `log_parameter_max_length_on_error = 0`, also
   for `auto_explain` and `pgaudit`. On your own server, as a superuser:

   ```sql
   ALTER SYSTEM SET log_parameter_max_length = 0;
   ALTER SYSTEM SET log_parameter_max_length_on_error = 0;
   SELECT pg_reload_conf();
   ```

3. **Set `idle_in_transaction_session_timeout`** for other users of the server, whose open writes delay live updates.

Behind a transaction pooler, set `Portaqor:Database:DirectConnectionString` to a direct connection.

## 6. Your host

Start in an empty service folder outside the checkout. Choose one of the next three options.
Keep the same terminal open so `version` stays set. The [staff page](#12-the-staff-page) requires
the same exact version of `Portaqor.Admin` and `Portaqor`.

### Install from NuGet.org and npm

Use the default NuGet.org source for [Portaqor](https://www.nuget.org/packages/Portaqor)
and [Portaqor.Admin](https://www.nuget.org/packages/Portaqor.Admin). For your tests there is
[Portaqor.Testing](testing.md), and for a local start
[Portaqor.Tool](paqvilo.md#start-everything-with-one-command), in the same version. With Node.js 24 or later,
download the matching [npm client](https://www.npmjs.com/package/portaqor) for the web file in step 10.
The last command gives it the same filename as the GitHub download.

```bash
version=1.1.2
mkdir -p release &&
npm pack "portaqor@$version" --ignore-scripts --pack-destination release &&
mv "release/portaqor-$version.tgz" "release/portaqor-client-$version.tgz"
```

Continue with [creating the project](#create-the-aspnet-core-project). Skip the local `nuget.config`.
In a bundled app, [install the npm client directly](browser-integration.md#get-the-matching-client).

### Download a release

Use the GitHub CLI or download every [release file](https://github.com/maksii/portaqor/releases) into `release`
and skip the `gh` command. Verify the signature and checksums before using the files.

```bash
version=1.1.2
gh release download v$version --repo maksii/portaqor --dir release    # or download every file of the release in a browser
cd release
cosign verify-blob SHA256SUMS --bundle SHA256SUMS.sigstore.json \
  --certificate-identity https://github.com/maksii/portaqor/.github/workflows/release.yml@refs/tags/v$version \
  --certificate-oidc-issuer https://token.actions.githubusercontent.com
sha256sum -c SHA256SUMS          # on macOS: shasum -a 256 -c SHA256SUMS
cd ..
```

Continue only if cosign reports `Verified OK` and every checksum reports `OK`.
See [other verification methods](../../eng/README.md#verify-what-you-download).

### Build from source

This builds the same tag as the download above. The NuGet package versions include the Git commit.
If you're modifying the source, commit your changes before packing so NuGet picks up the new version.
For a different tag, follow the installation guide in that checkout so the browser filenames also match.

```bash
cd -P . &&
git clone https://github.com/maksii/portaqor &&
git -C portaqor checkout v1.1.2 &&      # the release that you build
version=1.1.2-dev.g$(git -C portaqor rev-parse --short HEAD) &&
dotnet pack portaqor/src/Portaqor/Portaqor.csproj -c Release -o release -p:Version=$version &&
dotnet pack portaqor/src/Portaqor.Admin/Portaqor.Admin.csproj -c Release -o release -p:Version=$version &&
(cd portaqor/src/client && npm ci && npm run build &&
  archive=$(npm pack --silent) &&
  mv "$archive" "../../../release/portaqor-client-1.1.2.tgz")
```

### Create the ASP.NET Core project

**GitHub downloads and source builds only.** Save this as `nuget.config` alongside `release`.
It directs requests for Portaqor packages to your local files.

<!-- example: none -->
```xml
<configuration>
  <packageSources>
    <clear />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
    <add key="portaqor" value="release" />
  </packageSources>
  <packageSourceMapping>
    <packageSource key="nuget.org"><package pattern="*" /></packageSource>
    <packageSource key="portaqor"><package pattern="Portaqor" /><package pattern="Portaqor.*" /></packageSource>
  </packageSourceMapping>
</configuration>
```

**All three options.** Run these commands from the service folder. Omit the Admin command if you skip the staff page.

```bash
dotnet new web -o ServiceDesk
cd ServiceDesk
dotnet add package Portaqor --version $version
dotnet add package Portaqor.Admin --version $version
dotnet add package Azure.Identity
```

In `ServiceDesk.csproj`, add `<PortaqorAzureCredentials>true</PortaqorAzureCredentials>` inside
`PropertyGroup`. This compiles the optional adapter for Azure credentials into the host.

Replace `ServiceDesk/Program.cs`. The token provider chooses the Entra credential for page requests or jobs.

<!-- example: file Program.cs -->
```csharp
using System.Collections.Concurrent;
using System.Security.Cryptography.X509Certificates;
using Azure.Core;
using Azure.Identity;
using Portaqor;
using Portaqor.Admin;

var builder = WebApplication.CreateBuilder(args);
var signIn = builder.Configuration.GetSection("SignIn");
var credentials = new ConcurrentDictionary<DataversePurpose, TokenCredential>();
TokenCredential Credential(DataversePurpose purpose) => credentials.GetOrAdd(purpose, key => new ClientCertificateCredential(
    signIn["TenantId"], signIn[$"{key}:ClientId"], X509Certificate2.CreateFromPemFile(signIn[$"{key}:CertificateFile"]!)));

builder.AddPortaqor(p =>
{
    p.DataverseToken(Credential);
    p.Add<FirstModule>();
    p.AddAdmin();
});

var app = builder.Build();
app.MapPortaqor();
return await app.RunPortaqorAsync(args);
```

Add `FirstModule.cs` alongside `Program.cs`. The `me.get` operation returns only the caller's contact ID and site.

<!-- example: file FirstModule.cs -->
```csharp
using Portaqor;

public sealed class FirstModule : IPortaqorModule
{
    public void Register(PortaqorBuilder p) => p.Operation<None, Me>("me.get")
        .WithoutRecord("A contact learns only their own ID")
        .Allow(Rule.SignedIn())
        .ReadOnly()
        .Handle((context, _, _) => Task.FromResult(new Me(context.Originator.ContactId!.Value, context.Site.Name)));
}

public sealed record Me(Guid ContactId, string Site);
```

Run `dotnet build` in `ServiceDesk` and fix any errors before continuing.

## 7. Settings

Replace `ServiceDesk/appsettings.json`. Use the [portal settings](#2-the-portal) under `Site`, the Entra application
IDs under `SignIn` and `Admin`, and the environment URL under `Dataverse`. Set the proxy address in step 8.
Startup reports invalid [settings](../contracts.md#configuration).

<!-- example: settings appsettings -->
```json
{
  "Logging": { "LogLevel": { "Default": "Information", "Microsoft.AspNetCore": "Warning" } },
  "SignIn": {
    "TenantId": "11111111-1111-1111-1111-111111111111",
    "Pages": { "ClientId": "22222222-2222-2222-2222-222222222222", "CertificateFile": "certificates/pages.pem" },
    "Jobs": { "ClientId": "33333333-3333-3333-3333-333333333333", "CertificateFile": "certificates/jobs.pem" }
  },
  "Portaqor": {
    "Dataverse": { "Url": "https://example.crm.dynamics.com" },
    "Site": {
      "Name": "customers",
      "WebsiteId": "3f0c6a52-8d1b-4f7e-9a34-5b2d7c1e6f80",
      "PermissionModel": "Standard",
      "Issuer": "portal.example.com",
      "Origin": "https://portal.example.com",
      "ClientId": "portaqor",
      "PublicKeys": [ "certificates/customers.pem" ]
    },
    "Proxy": { "KnownProxies": [ "10.0.0.5" ] },
    "Admin": {
      "PublicUrl": "https://api.example.com",
      "TenantId": "11111111-1111-1111-1111-111111111111",
      "ClientId": "44444444-4444-4444-4444-444444444444",
      "Certificate": { "File": "certificates/admin.crt", "KeyFile": "certificates/admin.key" }
    }
  }
}
```

On the server, set the protected environment variable `ConnectionStrings__Portaqor` to the service role's connection
string. For example, use `Host=localhost;Database=portaqor;Username=portaqor_service;Password=...` with the actual
password from your secret store. Keep the owner connection string separate for [step 9](#9-upgrade-check-and-start).

Create `ServiceDesk/certificates` and restrict access to the deployment and service accounts. Keep it out of Git.
Copy only `customers.pem` from step 1 and `pages.pem`, `jobs.pem`, `admin.crt` and `admin.key` from step 3.
If you're skipping the staff page, omit the admin files, `p.AddAdmin()` and the `Admin` section.
Review [Data Protection key storage](security.md#data-protection-keys).

## 8. Proxy and TLS

Use the [nginx configuration](../../deploy/proxy) as a starting point.

1. Serve HTTPS with HTTP/2.
2. Disable stream buffering. Allow long-lived connections and uploads.
3. Do not let the proxy hold [large answers](../contracts.md#large-answers) (`proxy_max_temp_file_size 0;`).
4. Give each instance 1 GiB of memory or more.
5. Exclude query strings from logs. Staff sign-in returns an authorization code there.
6. Set [`Portaqor:Proxy`](../contracts.md#proxy) to trust only your `KnownProxies` or `KnownNetworks`. Use `"None": true` only without a proxy.
7. Serve IPv6 only if the proxy sees client addresses, as in [the single host](../../deploy/README.md).

## 9. Upgrade, check and start

Use the published application with ASP.NET Core Runtime 11. Leave `ASPNETCORE_ENVIRONMENT` and `DOTNET_ENVIRONMENT`
unset on the server. Avoid `dotnet run` there because the development launch profile can enable `Development`.

1. Publish from `ServiceDesk`, then securely copy the resulting `app` folder to the server.

   ```bash
   dotnet publish -c Release -o ../app
   cp -r certificates ../app/
   ```

2. In `app` on the server, run the migration as the schema owner. Supply the full owner connection string from
   your secret store for this command only. If `upgrade` prints SQL statements, run them as a superuser in `portaqor`.

   ```bash
   read -r -s -p 'Owner connection string: ' OWNER_CONNECTION
   ConnectionStrings__Portaqor="$OWNER_CONNECTION" dotnet ServiceDesk.dll upgrade --service-role portaqor_service
   unset OWNER_CONNECTION
   ```

3. With the service connection from step 7, run `dotnet ServiceDesk.dll check`. Look for `Everything is in order.`,
   review [child permission warnings](permissions.md#web-roles-on-child-permissions) and the listed open and
   public registrations, and address any other warnings before starting the server.

4. Start the service. This example assumes the proxy runs on the same machine and `KnownProxies` contains
   `127.0.0.1` or `::1`. For a remote proxy, bind to an address only the proxy can reach.

   ```bash
   ASPNETCORE_URLS=http://localhost:8080 dotnet ServiceDesk.dll
   ```

From another terminal, check that the public readiness endpoint returns HTTP 200.

```bash
curl -i https://api.example.com/health/ready
```

If the check fails, see [startup troubleshooting](troubleshooting.md#the-service-does-not-start).

## 10. The client and a page on the portal

1. **Extract the browser client.** In the service folder containing `release`, run this command.

   ```bash
   tar -xzf release/portaqor-client-1.1.2.tgz package/dist/web
   ```

   The files in `package/dist/web` are made for a portal: upload them unchanged. `integrity.json` beside them has the hash of each one.

2. **Upload the [web file](https://learn.microsoft.com/en-us/power-pages/configure/web-files).** In the management app,
   open **Content** > **Web Files** > **New**. Set **Name** and **Partial URL** to `portaqor-client-1.1.2.js`.
   Choose the website, its home page as **Parent Page** and *Published* as **Publishing State**. Save, then
   select `package/dist/web/portaqor-client-1.1.2.js` under **File Content** > **Choose File**. For the standard data model, attach it to a note
   on the web file record.

   Dataverse blocks `.js` attachments by default. If necessary, [temporarily allow JavaScript uploads](https://learn.microsoft.com/power-pages/configure/create-code-sites#allow-javascript-file-uploads)
   in **Settings** > **Product** > **Privacy + Security** > **Blocked Attachments**. Restore the block after uploading.
   Check that `https://portal.example.com/portaqor-client-1.1.2.js` serves the script. If necessary, restart the site.

   If you keep the site [in source control](https://learn.microsoft.com/power-platform/alm/power-pages/source-control-developer-tools), the package can
   [write the web file there](../../src/client/README.md#keep-the-web-file-in-source-control) instead.
3. **Check the [content security policy](https://learn.microsoft.com/en-us/power-pages/security/manage-content-security-policy).**
   Allow your API in `connect-src`, preserving other required sources. For example, `connect-src 'self' https://api.example.com;`.
   Then run [`check --public-url https://api.example.com`](troubleshooting.md#check-the-settings-of-the-portal). It compares
   the policy, the grant and the client ID with your settings.
4. **Create a page.** In design studio, select **Pages** > **+ Page** > **Other ways to add a page**.
   Enter a name, select **Start from blank**, then **Add**.
5. **Add the code.** In the management app, open **Content** > **Web Pages**. Choose the **Content Page** record.
   Dismiss the Visual Studio Code prompt, paste this into **Copy (HTML)** and save. Use your backend URL, site name
   and the client ID from step 2.

```html
<p id="out" role="status">Asking…</p>
<script type="module">
  import { createClient } from '/portaqor-client-1.1.2.js';

  const portaqor = createClient({ url: 'https://api.example.com', site: 'customers', clientId: 'portaqor' });
  const out = document.getElementById('out');
  try {
    const me = await portaqor.run('me.get', {});
    out.textContent = `Signed in to "${me.site}" as contact ${me.contactId}.`;
  } catch (error) {
    out.textContent = `Failed: ${error.code} ${error.reference ?? ''}`;
  }
</script>
```

Allow a few minutes for the site's page cache to refresh.

## 11. The first signed-in call

Sign in to Power Pages as a contact and open the new page. Check that `Signed in to "customers" as contact …`
shows the correct contact ID.

| If you see | Cause and remedy |
| --- | --- |
| `sign_in` | Confirm the session, then look for `A call was refused before sign-in: Token <why>` in the server log. Check [issuer and signing key](troubleshooting.md#a-page-gets-sign_in) |
| `configuration` | Power Pages refused the token request. For `PortalSTS0001` check [client ID registration](#2-the-portal) |
| `network` | Check [the backend URL, content security policy and origin](troubleshooting.md#a-page-gets-network) |
| `denied` | Check whether the contact is active |
| `unavailable` | Check PostgreSQL and Dataverse at `/health/dependencies` |

Choose where to get your business data.

- **An external API.** [Call an ERP from the backend](implicit-grant.md#call-an-external-service) with the verified
  contact ID and a server-side API key.
- **Dataverse.** Add a table permission for a web role in **Security** in design studio. Grant the
  [application users](#4-dataverse) access to the table and register a [list operation](tutorial.md#3-an-operation)
  with [`Rule.Baseline()`](permissions.md).

## 12. The staff page

The [staff page](operations.md#the-staff-page) is at `https://api.example.com/admin`.

1. Give staff or a team **Portaqor Admin** or **Portaqor Viewer** in the primary environment (**Users**, the person's menu,
   **Manage security roles**).
2. Sign in and **Accept** the requested permissions.

Check the portal's health on the Overview page.

## 13. Before you go live

- [ ] Each portal has its own CA-issued signing certificate and a renewal reminder.
- [ ] Only the public part of the portal certificate is on the backend.
- [ ] At least two instances are running with [health probes](operations.md#health) and alerts.
- [ ] You've [restored a PostgreSQL backup](backup-and-restore.md) in a test environment.
- [ ] You've reviewed [security](security.md) and [personal data](personal-data.md) and [measured load](../performance.md).

## Variants

**Azure Container Apps.** The [Bicep deployment guide](../../deploy/azure/README.md) uses `Sample.Host` by default.
For this walkthrough, deploy `ServiceDesk` from [step 6](#6-your-host). It registers `me.get` and needs none of
the sample's business tables.

1. Complete steps 1 and 2. Follow the Bicep guide to create the infrastructure. Use the managed identities
   `pages` and `jobs` for the application users in step 4. Only the staff app needs registration in step 3.
2. Complete step 6 and copy [DataverseSignIn.cs](../../samples/Sample.Host/Hosting/DataverseSignIn.cs) and
   [KeyProtection.cs](../../samples/Sample.Host/Hosting/KeyProtection.cs) into `ServiceDesk`. Add `using Sample.Hosting;`
   to `Program.cs`. Replace the code between `WebApplication.CreateBuilder(args);` and `builder.AddPortaqor` with
   `var signIn = new DataverseSignIn(builder.Configuration.GetSection("Sample:SignIn"));` and
   `builder.Services.ProtectKeys(builder.Configuration.GetSection("Sample:DataProtection"));`.
   Replace the entire `p.DataverseToken(...);` call with `p.DataverseToken(signIn.TokenAsync);`.
   Keep `p.Add<FirstModule>();` and `p.AddAdmin();`.
3. Build the image using the `Dockerfile`, `.dockerignore` and build commands under **One host outside Azure** below.
   Push that image and use it in the Bicep guide. In `app.local.bicepparam`, fill in your portal and staff settings,
   keep the [Data Protection certificate](security.md#data-protection-keys) and omit the sample caller's
   `settingsFromVault` block. The template supplies the managed identity settings.
4. Finish the Bicep deployment, including the upgrade job. Continue with steps 10 and 11 using the deployed URL
   and your configured site name.

**One host outside Azure.** The [Compose file](../../deploy/README.md#one-host-outside-azure) replaces steps 5, 7, 8 and 9. Add
this `Dockerfile` to your service folder:

```dockerfile
# Image of the published ServiceDesk. It has no setting, certificate or key of its own.
FROM mcr.microsoft.com/dotnet/aspnet:11.0
WORKDIR /app
COPY --chmod=0755 app .
# The runtime writes its diagnostics pipes to /tmp, which a read-only file system does not have.
ENV DOTNET_EnableDiagnostics=0
# The user "app" of the .NET images, by number, so that orchestrators can see that it is not root.
USER 1654
EXPOSE 8080
HEALTHCHECK --interval=10s --timeout=10s --retries=6 --start-period=90s --start-interval=1s \
  CMD ["bash", "-c", "port=${HEALTH_PORT:-${ASPNETCORE_HTTP_PORTS%%;*}}; exec 3<>/dev/tcp/127.0.0.1/${port:-8080} && printf 'GET /health/started HTTP/1.0\\r\\nHost: localhost\\r\\n\\r\\n' >&3 && read -r _ status _ <&3 && [ \"$status\" = 200 ]"]
ENTRYPOINT ["dotnet", "ServiceDesk.dll"]
```

`.dockerignore` keeps settings files and keys out of the image:

```text
*
!app
app/appsettings*.json
app/certificates
**/*.pem
**/*.crt
**/*.key
**/*.pfx
**/*.p12
```

Build it in the folder of your service:

```bash
dotnet publish ServiceDesk -c Release -o app
docker build -t portaqor-host .
```

In `deploy/single-host/settings.env`, replace the sample's `Sample__SignIn__` prefix with `SignIn__` and drop
`Method`. Replace the example IDs and URL below with your values from step 7.

```dotenv
SignIn__TenantId=11111111-1111-1111-1111-111111111111
SignIn__Pages__ClientId=22222222-2222-2222-2222-222222222222
SignIn__Pages__CertificateFile=/certificates/pages.pem
SignIn__Jobs__ClientId=33333333-3333-3333-3333-333333333333
SignIn__Jobs__CertificateFile=/certificates/jobs.pem
Portaqor__Admin__PublicUrl=https://api.example.com
Portaqor__Admin__TenantId=11111111-1111-1111-1111-111111111111
Portaqor__Admin__ClientId=44444444-4444-4444-4444-444444444444
Portaqor__Admin__Certificate__File=/certificates/admin.crt
Portaqor__Admin__Certificate__KeyFile=/certificates/admin.key
# As in appsettings.json of step 7.
Logging__LogLevel__Microsoft.AspNetCore=Warning
```

Then follow [the steps of the Compose file](../../deploy/README.md#one-host-outside-azure) with
`PORTAQOR_IMAGE=portaqor-host`.

**Enhanced authorization.** If your site already uses Microsoft's preview, review [the permission model](permissions.md#the-permission-model)
and set `"PermissionModel": "Enhanced"` in Portaqor.
`"ActAs": "PortalUser"` needs `Portaqor Act For Contacts` on both application users.

**Two portals.** Replace `Site` with [`Portaqor:Sites`](../contracts.md#environments-and-sites). Give each portal
its own certificate, client ID, origin and issuer. A second Dataverse environment also needs `Environments`.
