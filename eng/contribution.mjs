import { execFileSync } from 'node:child_process';
import { mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { basename, isAbsolute, join } from 'node:path';

function validate(text, title) {
  const [subject, separator] = text.replaceAll('\r\n', '\n').split('\n');
  const colon = subject.indexOf(': ');
  const prefix = subject.slice(0, colon);
  if (colon < 1 || !/^[a-z][a-z0-9-]*(?:\([^()\s]+\))?!?$/.test(prefix) ||
      !/^\S/.test(subject.slice(colon + 2)) || (title && separator !== undefined)) {
    throw new Error('Use a Conventional Commit such as fix(client): close the stream');
  }
  if (separator?.trim()) throw new Error('Leave a blank line before the body or footer.');
}

function privateFile(file) {
  return /(^|\/)(\.portaqor|\.paqvilo|\.playwright-mcp)(\/|$)/i.test(file) ||
    /(^|\/)\.env(?!\.example$)/i.test(file) || /\.(key|pem|pfx|p12)$/i.test(file);
}

function staged(git) {
  if (!git || !isAbsolute(git) || !/^git(?:\.exe)?$/i.test(basename(git))) {
    throw new Error('Expected the absolute path to Git from the hook.');
  }
  const diff = execFileSync(git, ['diff', '--cached', '--name-only', '--diff-filter=ACMRT', '-z'], { encoding: 'utf8' });
  for (const file of diff.split('\0').filter(Boolean)) {
    if (privateFile(file)) {
      throw new Error('Refusing to commit a private file: ' + file);
    }
    if (!/\.(mjs|cjs|js|ts|json)$/.test(file)) continue;
    const input = execFileSync(git, ['show', ':' + file], { maxBuffer: 32 * 1024 * 1024 });
    if (file.endsWith('.json')) {
      JSON.parse(input.toString().replace(/^\uFEFF/, ''));
    } else if (file.endsWith('.ts')) {
      // Node's --check needs a filename to recognise TypeScript modules.
      const folder = mkdtempSync(join(tmpdir(), 'portaqor-index-'));
      try {
        const path = join(folder, 'staged.mts');
        writeFileSync(path, input);
        execFileSync(process.execPath, ['--check', path], { stdio: 'inherit' });
      } finally {
        rmSync(folder, { recursive: true, force: true });
      }
    } else {
      const type = file.endsWith('.cjs') ? 'commonjs' : 'module';
      execFileSync(process.execPath, ['--check', '--input-type=' + type], { input, stdio: ['pipe', 'inherit', 'inherit'] });
    }
  }
}

try {
  switch (process.argv[2]) {
    case 'message': validate(readFileSync(process.argv[3], 'utf8'), false); break;
    case 'title': validate(process.env.PR_TITLE ?? '', true); break;
    case 'staged': staged(process.argv[3]); break;
    default: throw new Error('Expected message <file>, title or staged.');
  }
} catch (error) {
  console.error(error.message);
  process.exitCode = 1;
}
