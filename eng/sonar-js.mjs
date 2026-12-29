// Run the SonarJS bridge locally with the same public plugin as the server.
// No SonarQube account, project key or upload. Run from the repository root.
import { execFileSync, spawn } from 'node:child_process';
import { createHash } from 'node:crypto';
import { copyFileSync, existsSync, mkdirSync, mkdtempSync, readdirSync, readFileSync, realpathSync, rmSync, writeFileSync } from 'node:fs';
import { createRequire } from 'node:module';
import { dirname, join, relative, resolve, sep } from 'node:path';
import { createInterface } from 'node:readline';
import { addedIssues, fileType, included, profileRules, projectContext } from './sonar-js/changes.mjs';
import { tool, extractZip } from './sonar-js/tools.mjs';

const version = '14.0.0.46108';
const digest = '7b22c36730ea1938557c01c1b64ded684808c896f6baba05b0d4725a75dfd1b7';
const cache = resolve('artifacts/sonar-js');
const read = file => readFileSync(file, 'utf8');
const git = (...args) => execFileSync(tool('git'), args, { encoding: 'utf8', maxBuffer: 32 * 1024 * 1024 });

function changes(base, head) {
  const before = {}, after = {};
  const commit = ref => git('rev-parse', '--verify', '--end-of-options', ref + '^{commit}').trim();
  const rows = git('diff', '--raw', '--no-abbrev', '--no-renames', '--diff-filter=AMT', '-z', commit(base), commit(head)).split('\0');
  for (let i = 0; i + 1 < rows.length; i += 2) {
    const file = rows[i + 1];
    if (!/\.[cm]?[jt]sx?$/i.test(file) || !included(file)) continue;
    const [oldMode, mode, oldId, id] = rows[i].slice(1).split(' ');
    if (!mode.startsWith('100')) throw new Error('Expected a regular source file at ' + file);
    const snapshot = blob => ({ fileType: fileType(file), fileContent: git('cat-file', 'blob', blob), fileStatus: 2 });
    if (oldMode.startsWith('100')) before[resolve(file)] = snapshot(oldId);
    after[resolve(file)] = snapshot(id);
  }
  return { before, after };
}

async function plugin() {
  const name = `sonar-javascript-plugin-${version}.jar`;
  const jar = join(cache, name);
  let bytes;
  if (existsSync(jar)) bytes = readFileSync(jar);
  else {
    const url = `https://repo.maven.apache.org/maven2/org/sonarsource/javascript/sonar-javascript-plugin/${version}/${name}`;
    const download = await fetch(url, { signal: AbortSignal.timeout(60_000) });
    if (!download.ok) throw new Error('Cannot download SonarJS. HTTP ' + download.status);
    bytes = new Uint8Array(await download.arrayBuffer());
  }
  if (createHash('sha256').update(bytes).digest('hex') !== digest) throw new Error('SonarJS checksum mismatch. Delete ' + jar);
  if (!existsSync(jar)) writeFileSync(jar, bytes);
  return jar;
}

async function prepare(folder) {
  const jar = await plugin();
  const rules = 'org/sonar/l10n/javascript/rules/javascript';
  const proto = 'grpc/src/proto/analyze-project.proto';
  extractZip(jar, folder, 'sonarjs-1.0.0.tgz', proto, rules + '/*.json');
  execFileSync(tool('tar'), ['-xzf', 'sonarjs-1.0.0.tgz'], { cwd: folder });
  const dir = join(folder, rules);
  const metadata = readdirSync(dir).map(name => JSON.parse(read(join(dir, name))));
  for (const name of ['package.json', 'package-lock.json']) copyFileSync(join('eng/sonar-js', name), join(folder, name));
  const npm = process.platform === 'win32'
    ? join(dirname(process.execPath), 'node_modules/npm/bin/npm-cli.js')
    : realpathSync(join(dirname(process.execPath), 'npm'));
  execFileSync(process.execPath, [npm, 'ci', '--ignore-scripts', '--no-fund', '--no-audit', '--prefer-offline'], { cwd: folder });
  const load = createRequire(join(folder, 'package.json'));
  const grpc = load('@grpc/grpc-js');
  const definition = load('@grpc/proto-loader').loadSync(join(folder, proto));
  const { AnalyzeProjectService } = grpc.loadPackageDefinition(definition).sonarjs.analyzeproject.v1;
  return { grpc, AnalyzeProjectService, rules: profileRules(metadata) };
}

async function address(output) {
  const lines = createInterface({ input: output });
  for await (const line of lines) {
    const match = /listening on (127\.0\.0\.1:\d+)/.exec(line);
    if (match) return match[1];
  }
  throw new Error('SonarJS did not start.');
}

function collect({ filePath, result }, files) {
  const path = relative(process.cwd(), filePath).replaceAll(sep, '/');
  const failure = result.error || result.parsingErrors?.[0]?.message;
  if (failure) throw new Error(path + ' - ' + failure);
  const lines = files[filePath].fileContent.split('\n');
  return (result.issues ?? []).map(({ line, ruleId, message }) => ({
    path, line, ruleId, message, source: lines[line - 1]?.trim(),
  }));
}

async function analyze(client, rules, files) {
  const pending = new Set(Object.keys(files));
  if (!pending.size) return [];
  const configuration = {
    ...projectContext(git('ls-files', '-z', '--', 'tsconfig.json', '*/tsconfig.json').split('\0').filter(Boolean)),
    baseDir: process.cwd(), skipAst: true, analysisMode: 1, allowTsParserJsFiles: true,
    canAccessFileSystem: true, createTsProgramForOrphanFiles: true,
  };
  const stream = client.analyzeProject({ configuration, files, rules }, { deadline: Date.now() + 120_000 });
  const findings = [];
  let completed = false;
  for await (const { fileResult, meta } of stream) {
    if (fileResult) {
      pending.delete(fileResult.filePath);
      findings.push(...collect(fileResult, files));
    }
    if (meta?.warnings?.length) throw new Error(meta.warnings.join('\n'));
    if (meta) completed = true;
  }
  if (!completed) throw new Error('Incomplete SonarJS analysis.');
  // Like the server, the bridge omits minified publication copies. Any other
  // skipped input is unexpected and could make the local result misleading.
  for (const file of pending) {
    const path = relative(process.cwd(), file).replaceAll(sep, '/');
    if (!/^cdn\/(?:client|core|browser)(?:\.classic)?\.js$/.test(path)) {
      throw new Error('SonarJS did not analyze ' + path);
    }
  }
  return findings;
}

async function scan(folder, { before, after }) {
  const { grpc, AnalyzeProjectService, rules } = await prepare(folder);
  const child = spawn(process.execPath, [join(folder, 'package/bin/server.cjs'), '0', '127.0.0.1'], {
    stdio: ['ignore', 'pipe', 'inherit'], timeout: 270_000,
  });
  let client;
  try {
    client = new AnalyzeProjectService(await address(child.stdout), grpc.credentials.createInsecure(), {
      'grpc.enable_http_proxy': 0, 'grpc.max_receive_message_length': 64 * 1024 * 1024,
    });
    child.stdout.resume();
    const previous = await analyze(client, rules, before);
    return addedIssues(previous, await analyze(client, rules, after));
  } finally {
    client?.close();
    child.kill();
  }
}

async function main(base, head = 'HEAD') {
  if (!base) throw new Error('Usage: node eng/sonar-js.mjs <base-commit> [head-commit]');
  const files = changes(base, head);
  const count = Object.keys(files.after).length;
  if (!count) return;
  console.log(`Checking ${count} changed JavaScript and TypeScript files with SonarJS ${version}.`);
  mkdirSync(cache, { recursive: true });
  const folder = mkdtempSync(join(cache, 'run-'));
  try {
    const issues = await scan(folder, files);
    const advisories = issues.filter(issue => issue.ruleId === 'S9382');
    for (const issue of issues) {
      if (issue.ruleId === 'S9382') continue;
      console.error(`${issue.path}:${issue.line} error ${issue.ruleId} ${issue.message}`);
      process.exitCode = 1;
    }
    // Keep ordered polling or retries visible for review. The public profiles
    // additionally report these awaits in loops compared with the server.
    if (advisories.length) {
      console.warn('S9382 advisory. Review serial awaits in loops at ' +
        advisories.map(issue => issue.path + ':' + issue.line).join(', '));
    }
    console.log(`SonarJS found ${issues.length - advisories.length} new blocking issues and ${advisories.length} advisories.`);
  } finally {
    rmSync(folder, { recursive: true, force: true });
  }
}

await main(...process.argv.slice(2));
