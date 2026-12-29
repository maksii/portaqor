import { createPublicKey, generateKeyPairSync } from 'node:crypto';
import fs from 'node:fs';
import path from 'node:path';

function publicPart(file) {
  const descriptor = fs.openSync(file, fs.constants.O_RDONLY | fs.constants.O_NOFOLLOW | fs.constants.O_NONBLOCK);
  try {
    if (!fs.fstatSync(descriptor).isFile()) throw new Error('A portal key must be a regular file.');
    return createPublicKey(fs.readFileSync(descriptor)).export({ type: 'spki', format: 'pem' });
  } finally {
    fs.closeSync(descriptor);
  }
}

/** Publish a complete key without replacing a key that another start has already installed. */
export function portalKey(file) {
  try {
    return publicPart(file);
  } catch (error) {
    if (error.code !== 'ENOENT') throw error;
  }

  const folder = path.dirname(file);
  fs.mkdirSync(folder, { recursive: true, mode: 0o700 });
  const temp = fs.mkdtempSync(path.join(folder, 'key-'));
  try {
    const draft = path.join(temp, 'private.pem');
    const { privateKey } = generateKeyPairSync('rsa', { modulusLength: 2048 });
    fs.writeFileSync(draft, privateKey.export({ type: 'pkcs8', format: 'pem' }), { flag: 'wx', mode: 0o600 });
    try {
      fs.linkSync(draft, file);
    } catch (error) {
      if (error.code !== 'EEXIST') throw error;
    }
  } finally {
    fs.rmSync(temp, { recursive: true, force: true });
  }
  return publicPart(file);
}
