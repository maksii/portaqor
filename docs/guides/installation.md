# Set it up from zero

From an empty tenant to your backend's first signed-in call. Use a development environment. No site yet? Start a
[trial](https://learn.microsoft.com/power-pages/getting-started/trial-signup) or a
[developer site](https://learn.microsoft.com/power-pages/getting-started/developer-sites).

Replace these invented names:

| Placeholder | Meaning | Example |
| --- | --- | --- |
| Portal address | Your Power Pages site | `portal.example.com` |
| Backend address | Where your backend answers | `api.example.com` |
| Site name | The name of the portal in Portaqor's settings and addresses | `customers` |
| Client ID of the portal | A name that you choose for your backend | `portaqor` |

## What you need

| Part | Requirement |
| --- | --- |
| Portal | A Power Pages site, and the right to change its site settings, web files, pages and custom certificates |
| Dataverse | The environment of the portal, and its System Administrator role |
| Microsoft Entra ID | The right to register applications |
| PostgreSQL | Version 16 or later, and a user who can make roles and databases |
| Hosting | Anything that runs a .NET 11 web application and that the browsers of your users reach with HTTPS |
| Tools | [.NET SDK 11](https://dotnet.microsoft.com/download) and OpenSSL. To verify a release: [cosign](https://docs.sigstore.dev/cosign/system_config/installation/). To build from source: Git and [Node.js](https://nodejs.org) 24 or later |

## 1. The signing certificate of the portal

Give each portal its own certificate. Microsoft
[asks for](https://learn.microsoft.com/power-pages/admin/manage-custom-certificates#add-new-certificate)
one of a certificate authority with all intermediates, 2048 bits or more, SHA-2, *server authentication* and a
TripleDES-encrypted PFX with a password. It cannot be that of a custom domain. A self-signed one is enough for a test.

**Make it.** For a certificate authority:

```bash
openssl req -new -newkey rsa:2048 -nodes -keyout portal.key -out portal.csr \
  -subj "/CN=portal.example.com" -addext "extendedKeyUsage=serverAuth"
```

Save the answer as `portal.crt` and the intermediates as `chain.pem`. Self-signed instead:

```bash
openssl req -x509 -newkey rsa:2048 -sha256 -days 365 -nodes -keyout portal.key -out portal.crt \
  -subj "/CN=portal.example.com" -addext "extendedKeyUsage=serverAuth"
```

On Windows Git Bash, run `export MSYS_NO_PATHCONV=1` first.

**Make the PFX** with a long password (no `-certfile` for self-signed):

```bash
openssl pkcs12 -export -inkey portal.key -in portal.crt -certfile chain.pem -out portal.pfx \
  -keypbe PBE-SHA1-3DES -certpbe PBE-SHA1-3DES -macalg sha1
```

**Take the public part:**

```bash
openssl x509 -in portal.crt -out customers.pem
```

> [!WARNING]
> Whoever has the private key can sign in as any contact. Never give it to Portaqor. Delete `portal.key` or store it safely.

Note the end date (`openssl x509 -in portal.crt -noout -enddate`) for the [replacement](certificate-replacement.md).

**Upload it.** In the [Power Platform admin center](https://admin.powerplatform.microsoft.com): **Manage**, **Power Pages**,
**Your sites**, your site, **Security**, **Custom Certificates**, **New**, **Upload a certificate**, `portal.pfx` under
**File**, its **Password**, **OK**.

Or with the [Power Platform CLI](https://learn.microsoft.com/power-platform/developer/cli/reference/power-pages) and the
**Site ID**:

```bash
pac power-pages upload-certificate --id <Site ID> --cert-type MANAGED --file portal.pfx --password <password>
pac power-pages get-certificates-by-portal --id <Site ID> --cert-type MANAGED
```

*You should see* its **thumbprint**. Copy it.

A site takes two certificates (a third gets `HTTP 400`) and no AES-256 PFX, the default of OpenSSL 3. A removed certificate
may be refused later.

## 2. The portal

In the **Portal Management** app (**Power Pages Management** for the enhanced data model), open **Website**, **Site
Settings**, and make these records with **New** and **Save**
([Microsoft](https://learn.microsoft.com/power-pages/security/oauth-implicit-grant-flow)):

| Name | Value |
| --- | --- |
| `CustomCertificates/ImplicitGrantflow` | The thumbprint of step 1. Uploading alone changes nothing |
| `ImplicitGrantFlow/RegisteredClientId` | `portaqor`. Up to 36 letters, digits and hyphens; several are separated with `;` |
| `ImplicitGrantFlow/TokenExpirationTime` | Leave it out |
| `Connector/ImplicitGrantFlowEnabled` | On by default. Leave it on |

Keep the token lifetime at its default, 15 minutes: a copied token works until it ends.

**Check the published key.** Compare the two keys:

```bash
curl -s https://portal.example.com/_services/auth/publickey
openssl x509 -in customers.pem -pubkey -noout
```

A **private** site redirects `curl` to the sign-in; use a signed-in browser. *You should see* the same key, after some
minutes at most; otherwise check the thumbprint.

**Note these values** for step 7:

| Setting of Portaqor | Where it comes from |
| --- | --- |
| `WebsiteId` | ID of the website record: open it under **Websites** and take `id=` from the address bar. The admin center shows it as **Website Record** |
| `Issuer` | The address of the site without `https://`. With a custom domain, give both host names as a list |
| `Origin` | The address of the pages, such as `https://portal.example.com`, without a slash at the end |
| `ClientId` | `portaqor` |
| `PermissionModel` | `Standard`, or `Enhanced` when the site uses [enhanced authorization](permissions.md#the-permission-model) |

## 3. Microsoft Entra

Pages and jobs sign in with separate identities, so jobs do not use up the limits of pages. Azure can use managed identities
([Variants](#variants)); elsewhere use certificates.

**Make the certificates:**

```bash
for name in pages jobs; do
  openssl req -x509 -newkey rsa:2048 -sha256 -days 365 -nodes -keyout $name.key -out $name.crt -subj "/CN=portaqor-$name"
  cat $name.crt $name.key > $name.pem
done
```

**Register.** In the [Microsoft Entra admin center](https://entra.microsoft.com), **Entra ID**, **App registrations**, **New
registration**, three times ([Microsoft's guide](https://learn.microsoft.com/entra/identity-platform/quickstart-register-app)):

| Registration | Supported account types | Redirect URI | Certificate |
| --- | --- | --- | --- |
| Portaqor pages | Single tenant | None | `pages.crt` |
| Portaqor jobs | Single tenant | None | `jobs.crt` |
| Portaqor staff (for [step 12](#12-the-staff-page)) | Single tenant | Platform **Web**: `https://api.example.com/admin/signin-oidc` | `admin.crt`, made as above |

Upload each `.crt` (never `.pem`) under **Certificates & secrets**, **Certificates**. Add no API permissions. Note each
**Application (client) ID** and the **Directory (tenant) ID**.

## 4. Dataverse

1. **Import Portaqor's solution**, which holds the roles. Pack it from a copy of the repository:

   ```bash
   cd deploy/dataverse-solution && node pack.mjs out/Portaqor.zip
   ```

   In [Power Apps](https://make.powerapps.com): **Solutions**, **Import solution**, **Browse**, **Next**, **Import**. *You
   should see* the roles `Portaqor Service`, `Portaqor Act For Contacts`, `Portaqor Admin` and `Portaqor Viewer`. If the import
   names a missing privilege, pack with an option of [the solution](../../deploy/dataverse-solution/README.md#pack-and-import).
2. **Add the application users.** In the admin center: **Manage**, **Environments**, your environment, **Settings**,
   **Users + permissions**, **Application users**, **New app user**. **Add an app** `Portaqor pages`, the **Business unit**,
   the pencil at **Security roles**, **Portaqor Service**, **Save**, confirm, **Create**. Repeat for `Portaqor jobs`
   ([Microsoft](https://learn.microsoft.com/power-platform/admin/manage-application-users#create-an-application-user)).
   Give nobody `Portaqor Act For Contacts` without `"ActAs": "PortalUser"`: its holder can act as any contact.
3. **Make a role for your tables** with the read, create, write, delete, append and append to rights that your operations and
   jobs use, and give it to both users. Do not use System Administrator: the service refuses it outside `Development`.
4. **Prepare tables.** [Catch-up](integrations.md#catch-up) needs change tracking, which cannot be switched off again.
   [Files](files.md) need notes enabled.

Note the **Environment URL** (`https://example.crm.dynamics.com`).

## 5. PostgreSQL

1. **Make two roles and the database.** `portaqor_owner` owns the schema `portaqor` and runs `upgrade`. The service signs in
   as `portaqor_service`, which owns nothing:

   ```sql
   CREATE ROLE portaqor_owner LOGIN PASSWORD 'a long random password';
   CREATE ROLE portaqor_service LOGIN PASSWORD 'another one';
   CREATE DATABASE portaqor OWNER portaqor_owner;
   ```

   If the role does not own the database, `GRANT CREATE ON DATABASE portaqor TO portaqor_owner;`.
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

Put the packages and browser client of a GitHub release into `release` in your service folder.

**The first way: download a release, and verify it.**

```bash
version=1.1.0-rc.2
gh release download v$version --repo maksii/portaqor --dir release    # or download every file of the release in a browser
cd release
cosign verify-blob SHA256SUMS --bundle SHA256SUMS.sigstore.json \
  --certificate-identity https://github.com/maksii/portaqor/.github/workflows/release.yml@refs/tags/v$version \
  --certificate-oidc-issuer https://token.actions.githubusercontent.com
sha256sum -c SHA256SUMS          # on macOS: shasum -a 256 -c SHA256SUMS
cd ..
```

*You should see* `Verified OK` and `OK` for each file, or do not use them
([other ways to verify](../../eng/README.md#verify-what-you-download)).

**The second way: build from source.** In the folder of your service:

```bash
git clone https://github.com/maksii/portaqor &&
git -C portaqor checkout v1.1.0-rc.2 &&      # the release that you build
version=1.1.0-rc.2-dev.g$(git -C portaqor rev-parse --short HEAD) &&
dotnet pack portaqor/src/Portaqor/Portaqor.csproj -c Release -o release -p:Version=$version &&
dotnet pack portaqor/src/Portaqor.Admin/Portaqor.Admin.csproj -c Release -o release -p:Version=$version &&
(cd portaqor/src/client && npm ci && npm run build && npm pack --pack-destination ../../../release)
```

Commit changes to `portaqor` before packing.

**Make the project**, with this `nuget.config` beside `release`:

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

```bash
dotnet new web -o ServiceDesk
cd ServiceDesk
dotnet add package Portaqor --version $version       # set by the way above; set it again in a new shell
dotnet add package Portaqor.Admin --version $version
dotnet add package Azure.Identity
```

Replace `Program.cs`:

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
    p.DataverseToken(async (request, cancel) =>
    {
        var scope = new Uri(request.Url, ".default").AbsoluteUri;
        var token = await Credential(request.Purpose).GetTokenAsync(new TokenRequestContext([scope]), cancel);
        return new DataverseToken(token.Token, token.ExpiresOn);
    });
    p.Add<FirstModule>();
    p.AddAdmin();
});

var app = builder.Build();
app.MapPortaqor();
return await app.RunPortaqorAsync(args);
```

Add `FirstModule.cs`, one operation that needs no table:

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

*You should see* `dotnet build` succeed.

## 7. Settings

The start lists every wrong setting ([reference](../contracts.md#configuration)).

`appsettings.json`:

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

The database connection, as an environment variable:

```bash
export ConnectionStrings__Portaqor="Host=localhost;Database=portaqor;Username=portaqor_service;Password=another one"
```

Put `customers.pem`, `pages.pem`, `jobs.pem`, `admin.crt` and `admin.key` into `certificates` in the project, readable only by
the running account, not in Git. Without a staff page, leave out `p.AddAdmin()` and `Admin`. See
[Security](security.md) for Data Protection keys.

## 8. Proxy and TLS

Example: [nginx](../../deploy/proxy).

1. Serve HTTPS with HTTP/2.
2. Do not buffer streams; allow long streams and uploads.
3. Do not let the proxy hold [large answers](../contracts.md#large-answers) (`proxy_max_temp_file_size 0;`).
4. Give each instance 1 GiB of memory or more.
5. Keep query strings out of the logs: the staff sign-in returns its code there.
6. Set [`Portaqor:Proxy`](../contracts.md#proxy): `KnownProxies`, `KnownNetworks` or `"None": true`.
7. Serve IPv6 only if the proxy sees client addresses, as in [the single host](../../deploy/README.md).

## 9. Upgrade, check and start

Run a server from the published application, not with `dotnet run`, which starts in `Development`. Set no
`ASPNETCORE_ENVIRONMENT` or `DOTNET_ENVIRONMENT`.

1. Publish in the project folder, add the certificates, and copy `app` to the server (ASP.NET Core Runtime 11):

   ```bash
   dotnet publish -c Release -o ../app
   cp -r certificates ../app/
   ```

2. In `app` on the server, run `upgrade` as the schema owner, then `check` and the service as the service role:

   ```bash
   cd ../app                                   # on the server: the folder that you copied
   ConnectionStrings__Portaqor="Host=localhost;Database=portaqor;Username=portaqor_owner;Password=a long random password" \
     dotnet ServiceDesk.dll upgrade --service-role portaqor_service
   dotnet ServiceDesk.dll check
   ASPNETCORE_URLS=http://localhost:8080 dotnet ServiceDesk.dll
   ```

With the proxy on the same machine, `KnownProxies` holds `127.0.0.1` or `::1`; otherwise listen on an address that only the
proxy reaches. Run any statements that `upgrade` prints as a superuser in `portaqor`.

*You should see* `Everything is in order.`; read the listed open and public registrations. The running service answers 200:

```bash
curl -i https://api.example.com/health/ready
```

*If not*, see [Troubleshooting](troubleshooting.md#the-service-does-not-start).

## 10. The client and a page on the portal

1. **Take the browser client** out of its package, in your service folder:

   ```bash
   tar -xzf release/portaqor-client-1.1.0-rc.2.tgz package/dist/portaqor-client-1.1.0-rc.2.js
   ```

2. **Upload it as a [web file](https://learn.microsoft.com/power-pages/configure/web-files):** **Content**, **Web Files**,
   **New**, with **Name** and **Partial Url** `portaqor-client-1.1.0-rc.2.js`, your **Website**, your home page as **Parent Page**
   and **Publishing State** *Published*. **Save**, then **File Content**, **Choose File**. (Standard data model: a note
   attachment of the record.) Dataverse blocks `.js` attachments by default; if `js` is in **Blocked Attachments**
   (**Settings**, **Product**, **Privacy + Security**), remove it for the upload
   ([Microsoft](https://learn.microsoft.com/power-pages/configure/create-code-sites#allow-javascript-file-uploads)).

   *You should see* the script at `https://portal.example.com/portaqor-client-1.1.0-rc.2.js`, else restart the site.
3. **Check the content security policy.** If yours has a
   [`connect-src`](https://learn.microsoft.com/power-pages/security/manage-content-security-policy), add your backend:
   `connect-src 'self' https://api.example.com;`
4. **Add a page.** Design studio, **Pages**, **+ Page**, **Other ways to add a page**, a name, **Start from blank**, **Add**.
5. **Add the code.** In the management app, **Content**, **Web Pages**, open the **content page** (the form says **Content
   Page**), close the Visual Studio Code offer, paste into **Copy (HTML)** and **Save**:

```html
<p id="out" role="status">Asking…</p>
<script type="module">
  import { createClient } from '/portaqor-client-1.1.0-rc.2.js';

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

*You should see* the new content after a few minutes: the site caches pages.

## 11. The first signed-in call

Sign in on the portal as a contact and open the page.

*You should see* `Signed in to "customers" as contact …`.

| If you see | Cause and remedy |
| --- | --- |
| `sign_in` | The token was not accepted, mostly because of a wrong `Issuer`. The log says `A call was refused before sign-in: Token <why>`; see [the reasons](troubleshooting.md#a-page-gets-sign_in) |
| `configuration` | The portal gave no token. The message has Microsoft's error ID, such as `PortalSTS0001` for a client ID that is not in `RegisteredClientId` |
| `network` | The browser cannot reach the backend or blocks the answer: check `url`, the content security policy and `Origin`, [more](troubleshooting.md#a-page-gets-network) |
| `denied` | The contact is inactive |
| `unavailable` | PostgreSQL or Dataverse does not answer: `/health/dependencies` |

**Then give it data:** add a **Table permission** (design studio, **Security**) with a **Web role**, register a list
operation with `Rule.Baseline()`, and give your [step 4](#4-dataverse) role rights on the table. See
[Permissions](permissions.md).

## 12. The staff page

The [staff page](operations.md#the-staff-page) is at `https://api.example.com/admin`.

1. Give staff or a team **Portaqor Admin** or **Portaqor Viewer** in the primary environment (**Users**, the person's menu,
   **Manage security roles**).
2. Sign in and **Accept** the requested permissions.

*You should see* the portal's health.

## 13. Before you go live

- [ ] A certificate of a certificate authority per portal, its end date in your calendar.
- [ ] No portal private key on the backend.
- [ ] Two or more instances, [health probes](operations.md#health) and alerts.
- [ ] Backups of PostgreSQL, and [a restore tried](backup-and-restore.md).
- [ ] [Security](security.md) and [personal data](personal-data.md) read, [load](../performance.md) measured.

## Variants

**Azure Container Apps.** Use the [Bicep templates](../../deploy/azure/README.md), and do steps 1, 2, 4, 10 and 11 here.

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
  CMD ["bash", "-c", "port=${HEALTH_PORT:-${ASPNETCORE_HTTP_PORTS%%;*}}; exec 3<>/dev/tcp/127.0.0.1/${port:-8080} && printf 'GET /health/ready HTTP/1.0\\r\\nHost: localhost\\r\\n\\r\\n' >&3 && read -r _ status _ <&3 && [ \"$status\" = 200 ]"]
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

Settings go into `deploy/single-host/settings.env`, with `SignIn__` for the sample's `Sample__SignIn__` and no `Method`:

```bash
SignIn__TenantId=<tenant id>
SignIn__Pages__ClientId=<client id of the application for pages>
SignIn__Pages__CertificateFile=/certificates/pages.pem
SignIn__Jobs__ClientId=<client id of the application for jobs>
SignIn__Jobs__CertificateFile=/certificates/jobs.pem
Portaqor__Admin__PublicUrl=https://api.example.com
Portaqor__Admin__TenantId=<tenant id>
Portaqor__Admin__ClientId=<client id of the staff registration>
Portaqor__Admin__Certificate__File=/certificates/admin.crt
Portaqor__Admin__Certificate__KeyFile=/certificates/admin.key
# As in appsettings.json of step 7.
Logging__LogLevel__Microsoft.AspNetCore=Warning
```

Then follow [the steps of the Compose file](../../deploy/README.md#one-host-outside-azure) with
`PORTAQOR_IMAGE=portaqor-host`.

**Enhanced authorization**, a Microsoft preview. Read
[how Portaqor decides there](permissions.md#the-permission-model) before you set `"PermissionModel": "Enhanced"`.
`"ActAs": "PortalUser"` needs `Portaqor Act For Contacts` on both application users.

**Two portals.** Name each in [`Portaqor:Sites`](../contracts.md#environments-and-sites) instead of `Site`, each with its own
certificate, client ID, origin and issuer; a second Dataverse environment also needs `Environments`.
