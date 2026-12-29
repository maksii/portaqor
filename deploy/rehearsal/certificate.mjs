import { X509Certificate } from 'node:crypto';

// Only the public certificate belongs in a registration, even when the file also holds a private key.
export function publicCertificate(bytes) {
  return new X509Certificate(bytes).toString();
}
