# Certificate and secret replacement

For a planned rotation, let both credentials work while you switch the sender. Verify a call with the new
credential before removing the old one. **If a portal signing key is lost or exposed, remove it immediately.**
Signed-in pages will receive `sign_in` until they obtain a new token.

Check the host logs and [staff page](operations.md#the-staff-page) for expiry warnings. Portaqor warns
30 and 14 days before a portal certificate expires and 30 days before a service, staff sign-in or pinned
caller certificate expires. Monitor [Dataverse credentials](#dataverse-sign-in) yourself.

## The portal's signing certificate

1. Export the public part of the new certificate. Never copy the PFX or a private key to the backend.

   ```bash
   openssl pkcs12 -in new.pfx -clcerts -nokeys -out new.pem
   ```

2. Add the new file alongside the old one in the site's `PublicKeys` list.

   <!-- example: none -->
   ```json
   "PublicKeys": [ "certificates/site.pem", "certificates/site-next.pem" ]
   ```

3. Restart the instances one after another, and run `check`. It must show no error.
4. [Upload the certificate to the portal](https://learn.microsoft.com/power-pages/admin/manage-custom-certificates) and set
   the site setting `CustomCertificates/ImplicitGrantflow` to its thumbprint. The site accepts two certificates.
   Keep the old one for rollback. Allow a few minutes for the switch.
5. Open `https://<portal>/_services/auth/publickey`. Sign in first on a private site. Confirm the new key
   appears, then run an operation as a contact with a fresh token.
6. After an hour, remove the old key from `PublicKeys` and restart the instances one at a time.

## Dataverse sign-in

Your host obtains the Dataverse tokens. If it uses certificates like the sample host, track their expiry dates.

1. Add the new certificate to the app registration.
2. Replace the files and restart the instances one after another.
3. Remove the old certificate from the app registration.

Skip these steps for managed identities.

## Other certificates and secrets

| What | How |
| --- | --- |
| Certificate of a [service](../contracts.md#services) | Add it to the app registration, replace the files, remove the old one. No restart |
| Staff sign-in | Add it to the app registration and replace it in the settings. Certificate files with the same names need no restart |
| A caller's `KeyHashes` or `Secrets` | Add the new value, restart, change the caller, remove the old value |
| A receiver's `WebhookEndpoints:{name}:Secrets` | Add the new value, change the receiver, remove the old value. Environment variables need a restart, settings files do not |
| [Data Protection](security.md#data-protection-keys) certificate | Keep the old certificate for 90 days to decrypt existing data. The sample host reads `Sample:DataProtection:PreviousCertificateFile` |
