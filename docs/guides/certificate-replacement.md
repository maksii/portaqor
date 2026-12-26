# Certificate and secret replacement

Replace the certificates and secrets of a running service without failing calls. Portaqor warns in the log and on the staff
page 30 and 14 days before a portal certificate ends, and 30 days before a service, staff sign-in or pinned caller
certificate ends. It does not warn about your [Dataverse sign-in](#dataverse-sign-in).

## The portal's signing certificate

1. Export the public part of the new certificate. Never copy the PFX or a private key to the backend.

   ```bash
   openssl pkcs12 -in new.pfx -clcerts -nokeys -out new.pem
   ```

2. List it beside the old one in `PublicKeys` of the site:

   <!-- example: none -->
   ```json
   "PublicKeys": [ "certificates/site.pem", "certificates/site-next.pem" ]
   ```

3. Restart the instances one after another, and run `check`. It must show no error.
4. [Upload the certificate to the portal](https://learn.microsoft.com/power-pages/admin/manage-custom-certificates) and set
   the site setting `CustomCertificates/ImplicitGrantflow` to its thumbprint. A site takes two certificates; keep the one
   that you may go back to. The portal can take some minutes to use the new one.
5. Open `https://<portal>/_services/auth/publickey` (signed in, on a private site). It shows the new key. Then run one
   operation as a contact.
6. After an hour, remove the old key from `PublicKeys` and restart again.

If the old certificate was lost or copied, remove its key at once. Signed-in pages get `sign_in` until they have a new
token.

## Dataverse sign-in

Your host's code signs in, so watch the end date yourself. With the sample host's certificates:

1. Add the new certificate to the app registration.
2. Replace the files and restart the instances one after another.
3. Remove the old certificate from the app registration.

Managed identities need none of this.

## Other certificates and secrets

| What | How |
| --- | --- |
| Certificate of a [service](../contracts.md#services) | Add it to the app registration, replace the files, remove the old one. No restart |
| Staff sign-in | Add it to the app registration and replace it in the settings. Certificate files with the same names need no restart |
| A caller's `KeyHashes` or `Secrets` | Add the new value, restart, change the caller, remove the old value |
| A receiver's `WebhookEndpoints:{name}:Secrets` | Add the new value, change the receiver, remove the old value. Environment variables need a restart, settings files do not |
| [Data Protection](security.md#data-protection-keys) certificate | Keep the old one for decrypting for 90 days. The sample host reads `Sample:DataProtection:PreviousCertificateFile` |
