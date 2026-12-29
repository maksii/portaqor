// Run from the repository root with node eng/sonar-dotnet.mjs [base-ref].
// This is a local Roslyn check. The private server profile, coverage, hotspots
// and duplication still require the hosted scanner.
import { execFileSync } from 'node:child_process';
import { createHash } from 'node:crypto';
import { existsSync, mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { basename, join, relative, resolve, sep } from 'node:path';
import { fileURLToPath } from 'node:url';
import { extractZip, tool } from './sonar-js/tools.mjs';

const version = '10.35.0.4138';
const digest = '253e3678f5b33849f6727e7570c0c43bc8603e327df5b0e28967a19b1de3ed04';
const output = resolve('artifacts/sonar-dotnet');

// Keep this development tool separate from the solution and shipped packages.
// The complete NuGet archive includes licenses/LICENSE.txt (Sonar Source-Available
// License v1.0) and third-party notices. Verify cached copies before every use.
function install(folder) {
  if (!readFileSync('eng/sonar-analyzers.sh', 'utf8').split('\n').includes('version=' + version)) {
    throw new Error('Update the local C# analyzer version, digest and Sonar Way configuration together with the scanner.');
  }
  const name = 'sonaranalyzer.csharp.' + version + '.nupkg';
  const archive = join(output, name);
  const cached = existsSync(archive);
  const download = join(folder, name);
  if (!cached) {
    const url = 'https://api.nuget.org/v3-flatcontainer/sonaranalyzer.csharp/' + version + '/' + name;
    execFileSync(tool('curl'), ['-fsSL', '--retry', '3', '--max-time', '90', '--output', download, url]);
  }
  const bytes = readFileSync(cached ? archive : download);
  if (createHash('sha256').update(bytes).digest('hex') !== digest) {
    throw new Error('Unexpected SonarAnalyzer.CSharp archive. Check the download and remove ' + archive);
  }
  if (!cached) writeFileSync(archive, bytes);
  extractZip(archive, folder);
}

export function changes(diff) {
  const ranges = new Map();
  let file;
  for (const line of diff.split('\n')) {
    if (line.startsWith('+++ b/')) {
      file = line.slice(6).trimEnd();
      ranges.set(file, []);
    }
    const match = /^@@ -\d+(?:,\d+)? \+(\d+)(?:,(\d+))? @@/.exec(line);
    if (!match || !file) continue;
    const start = Number(match[1]);
    const count = Number(match[2] ?? 1);
    if (count) ranges.get(file).push([start, start + count - 1]);
  }
  return ranges;
}

function source(result, diff) {
  const location = result.locations?.[0]?.physicalLocation;
  if (!location?.region) return;
  const file = relative('.', fileURLToPath(location.artifactLocation.uri)).split(sep).join('/');
  const { startLine, endLine = startLine } = location.region;
  const ranges = diff.get(file);
  if (!ranges) return;
  const overlaps = (start, end = start) => ranges.some(([first, last]) => first <= end && last >= start);
  // A method's signature may be unchanged even though new branches increased its complexity.
  const related = result.relatedLocations?.some(({ physicalLocation: site }) =>
    site?.artifactLocation?.uri === location.artifactLocation.uri && site.region && overlaps(site.region.startLine, site.region.endLine));
  if (overlaps(startLine, endLine) || related) return { file, line: startLine };
}

// Use the pinned Sonar Way metadata. Approximate the hosted extended profile
// with serious product issues, security, reliability, async calls and test-only
// rules. Preserve all remaining findings in the local advisory report.
function blocks(rule, file) {
  const { category, tags = [] } = rule.properties;
  if (!tags.includes('SonarWay')) return false;
  if (file.startsWith('tests/')) return tags.includes('TestSourceScope') && !tags.includes('MainSourceScope');
  return tags.includes('MainSourceScope') &&
    (/^(Blocker|Critical) /.test(category) || / (Bug|Vulnerability|Hotspot)$/.test(category) || rule.id === 'S6966');
}

function checkAnalyzer(run) {
  const rules = run.tool.driver.rules;
  const present = rules.some(rule => rule.id === 'S3776' && rule.properties.tags.includes('SonarWay'));
  const active = run.invocations.some(invocation => invocation.ruleConfigurationOverrides?.some(
    entry => entry.descriptor.id === 'S3776' && entry.configuration.level === 'warning'));
  if (!present || !active) throw new Error('Missing SonarAnalyzer.CSharp or its S3776 configuration.');
}

export function inspect(run, diff) {
  checkAnalyzer(run);
  const findings = [];
  for (const result of run.results) {
    if (result.suppressions?.length) continue;
    const id = result.ruleId;
    if (result.level === 'error' || /^(AD\d+|CS8032|CS8034|CS9057)$/.test(id)) {
      throw new Error(id + ' ' + (result.message?.text ?? 'Analyzer failed.'));
    }
    const where = source(result, diff);
    if (!where) continue;
    const blocking = !/^S\d+$/.test(id) || blocks(run.tool.driver.rules[result.ruleIndex], where.file);
    findings.push({ ...where, id, blocking, text: result.message.text });
  }
  return findings;
}

function git(...args) {
  return execFileSync(tool('git'), args, { encoding: 'utf8', maxBuffer: 64 * 1024 * 1024 });
}

function analyze(folder, diff) {
  console.log('Reading the solution diagnostics for ' + diff.size + ' changed C# files.');
  // Compiler warnings must reach SARIF even when they concern old code.
  // Use fresh output so the normal warnings-as-errors build cannot reuse these binaries.
  execFileSync(tool('dotnet'), ['build', 'Portaqor.slnx', '-m:2', '-c', 'Release', '--no-incremental',
    '--artifacts-path', join(folder, 'build'), '-p:RestoreLockedMode=true', '-p:TreatWarningsAsErrors=false',
    '-p:ExamplesDirectory=' + join(folder, 'examples'), '-clp:ErrorsOnly',
    '-p:CustomAfterMicrosoftCommonTargets=' + resolve('eng/sonar-dotnet.targets'),
    '-p:PortaqorSonarDirectory=' + folder], { stdio: 'inherit' });
  const projects = readFileSync('Portaqor.slnx', 'utf8').matchAll(/<Project Path="([^"]+)\.csproj"/g);
  const findings = [];
  let count = 0;
  for (const [, project] of projects) {
    const report = join(folder, basename(project) + '.sarif');
    const [run] = JSON.parse(readFileSync(report, 'utf8')).runs;
    findings.push(...inspect(run, diff));
    count++;
  }
  if (!count) throw new Error('No projects found in Portaqor.slnx.');
  console.log('Checked ' + count + ' projects with SonarAnalyzer.CSharp ' + version + ' and the solution analyzers.');
  return findings;
}

function summarize(findings) {
  const issues = new Set();
  const advice = new Set();
  for (const item of findings) {
    const line = item.file + ':' + item.line + ' ' + item.id + ' ' + item.text;
    (item.blocking ? issues : advice).add(line);
  }
  const path = join(output, 'advisory.txt');
  const bySource = (a, b) => a.localeCompare(b);
  writeFileSync(path, [...advice].toSorted(bySource).join('\n') + '\n');
  for (const issue of [...issues].toSorted(bySource)) console.error(issue);
  console.log(issues.size + ' blocking C# findings. ' + advice.size + ' advisory findings in ' + relative('.', path));
  if (issues.size) process.exitCode = 1;
}

function main(base) {
  const commit = git('rev-parse', '--verify', '--end-of-options', base + '^{commit}').trim();
  const ancestor = git('merge-base', 'HEAD', commit).trim();
  const diff = changes(git('-c', 'core.quotePath=false', 'diff', '--no-ext-diff', '--no-textconv',
    '--no-color', '--dst-prefix=b/', '--unified=0', '--diff-filter=ACMRT', ancestor, '--', '*.cs'));
  if (!diff.size) {
    console.log('No changed C# sources since ' + ancestor + '.');
    return;
  }
  mkdirSync(output, { recursive: true });
  const folder = mkdtempSync(join(output, 'analysis-'));
  try {
    install(folder);
    summarize(analyze(folder, diff));
  } finally {
    rmSync(folder, { recursive: true, force: true });
  }
}

if (import.meta.main) main(process.argv[2] ?? 'origin/main');
