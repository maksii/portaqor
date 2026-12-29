import assert from 'node:assert/strict';
import { test } from 'node:test';
import { rootCertificates } from 'node:tls';
import { publicCertificate } from './certificate.mjs';

test('registration sends one public certificate even when a bundle was mounted', () => {
  const bundle = Buffer.from(`${rootCertificates[0]}\nprivate material\n${rootCertificates[1]}`);
  const pem = publicCertificate(bundle);
  // PEM line wrapping differs between Node's certificate store and the serializer.
  assert.equal(pem.replaceAll(/\s/g, ''), rootCertificates[0].replaceAll(/\s/g, ''));
});

test('registration refuses a file without a public certificate', () => {
  assert.throws(() => publicCertificate(Buffer.from('unrelated content')));
});
