import { execFileSync } from 'node:child_process';
import { createHash } from 'node:crypto';
import { constants, copyFileSync, existsSync, linkSync, readFileSync } from 'node:fs';
import { homedir } from 'node:os';
import { dirname, join, posix, win32 } from 'node:path';

function installed(name, env, windows) {
  if (windows) {
    const programs = env.ProgramFiles ?? 'C:/Program Files';
    if (name === 'git') return win32.join(programs, 'Git', 'cmd', name);
    if (name === 'dotnet') return win32.join(programs, 'dotnet', name);
    return win32.join(env.SystemRoot ?? 'C:/Windows', 'System32', name);
  }
  if (name === 'dotnet') {
    const local = posix.join(homedir(), '.dotnet', name);
    if (existsSync(local)) return local;
    if (existsSync('/usr/local/bin/dotnet')) return '/usr/local/bin/dotnet';
  }
  return posix.join('/usr/bin', name);
}

// The hook resolves Git and the SDK before starting Node. Never invoke a bare
// command name or a shell, including when a Windows installation path has spaces.
export function tool(name, env = process.env, platform = process.platform) {
  const windows = platform === 'win32';
  const paths = windows ? win32 : posix;
  const path = env['PORTAQOR_' + name.toUpperCase()] ?? installed(name, env, windows);
  const executable = windows && !path.toLowerCase().endsWith('.exe') ? path + '.exe' : path;
  const expected = windows ? name + '.exe' : name;
  if (!paths.isAbsolute(executable) || paths.basename(executable).toLowerCase() !== expected) {
    throw new Error('Expected an absolute path to ' + expected);
  }
  return executable;
}

// Each run owns a new directory under the cache. Extract only its verified copy.
export function verifiedArchive(folder, name, digest, download) {
  const cached = join(dirname(folder), name);
  const local = join(folder, name);
  let downloaded = false;
  try {
    copyFileSync(cached, local, constants.COPYFILE_EXCL);
  } catch (error) {
    if (error.code !== 'ENOENT') throw error;
    download(local);
    downloaded = true;
  }
  if (createHash('sha256').update(readFileSync(local)).digest('hex') !== digest) {
    throw new Error('Analyzer checksum mismatch. Check the download and remove any stale copy at ' + cached);
  }
  if (downloaded) publishCopy(local, cached);
  return local;
}

function publishCopy(local, cached) {
  // Publish a complete, separate file atomically. Another run might already have won.
  const staged = local + '.ready';
  copyFileSync(local, staged, constants.COPYFILE_EXCL);
  try {
    linkSync(staged, cached);
  } catch (error) {
    if (error.code !== 'EEXIST') throw error;
  }
}

export function analyzerArchive(folder, name, digest, url) {
  return verifiedArchive(folder, name, digest, path => {
    execFileSync(tool('curl'), ['--disable', '-fsSL', '--proto', '=https', '--retry', '3', '--max-time', '90', '--output', path, url]);
  });
}

// The system tar on Windows and macOS is libarchive and also reads zip files.
export function extractZip(archive, folder, ...entries) {
  if (process.platform === 'win32' || process.platform === 'darwin') {
    execFileSync(tool('tar'), ['-xf', archive, ...entries], { cwd: folder });
  } else {
    execFileSync(tool('unzip'), ['-q', archive, ...entries], { cwd: folder });
  }
}
