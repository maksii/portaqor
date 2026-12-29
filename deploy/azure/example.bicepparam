// An example of the settings for app.bicep, with invented values. Copy it to app.local.bicepparam in this folder, which Git ignores, and fill in yours.
// Elsewhere the line "using" would not find the template.
using 'app.bicep'

param name = 'portaqor'
param image = 'contoso.azurecr.io/portaqor-host:1.0.0'
param registryServer = 'contoso.azurecr.io'
param alertEmail = 'operations@contoso.example'

param settings = {
  Portaqor__Dataverse__Url: 'https://contoso.crm4.dynamics.com'
  Portaqor__Site__Name: 'portal'
  Portaqor__Site__WebsiteId: '00000000-0000-4000-8000-0000000000a1'
  Portaqor__Site__PermissionModel: 'Enhanced'
  // Children inherit the root permission's web roles. On 1.1.2 and later, uncomment to also require a role on each child that lists roles.
  // Portaqor__Site__RequireChildPermissionRoles: 'true'
  Portaqor__Site__Issuer: 'contoso.powerappsportals.com'
  Portaqor__Site__Origin: 'https://contoso.powerappsportals.com'
  Portaqor__Site__ClientId: 'portaqor'
  Portaqor__Site__PublicKeys__0: '/keys/portal.pem'
  // Staff sign in with Microsoft Entra ID, with an app registration of your own.
  Portaqor__Admin__TenantId: '00000000-0000-4000-8000-0000000000a2'
  Portaqor__Admin__ClientId: '00000000-0000-4000-8000-0000000000a3'
  Portaqor__Admin__PublicUrl: 'https://portaqor.contoso.example'
  Portaqor__Admin__Certificate__File: '/keys/staff.pem'
  // The sample host uses this certificate for data protection. app.bicep sets Sample__SignIn__* separately.
  Sample__DataProtection__CertificateFile: '/keys/data-protection.pem'
}

// Environment variable: name of the secret in the vault.
param settingsFromVault = {
  Portaqor__Callers__dataverse__KeyHashes__0: 'dataverse-caller-key-hash'
}

// File under /keys: name of the secret in the vault.
param keyFiles = {
  'portal.pem': 'portal-public-key'
  'staff.pem': 'staff-certificate'
  'data-protection.pem': 'data-protection-certificate'
}
