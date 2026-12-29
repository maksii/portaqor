// Directory.Build.props sets the Portaqor version and eng/paqvilo/package.json sets the simulator version.
// "npm run sync" writes their copies. The website build and the release fail when a copy differs.
//
//   Version <!--version-->text<!--/-->   the version (never at the start of a line, or Markdown reads it as HTML)
import { readFileSync } from 'node:fs';
import path from 'node:path';

/** The files that are not Markdown and carry the version, each with the change that writes it. */
const carriers = {
  'src/client/package.json': (text, version) => packageVersion(clientFiles(text, version), version),
  'src/client/package-lock.json': packageVersion,
  'src/client/src/version.ts': (text, version) => text.replace(/(export const version = ')[^']*/, `$1${version}`),
  // A solution of Dataverse has four numbers and no suffix: a pre-release and its release carry the same.
  'deploy/dataverse-solution/Other/Solution.xml': (text, version) => text.replace(/(<Version>)[^<]*/, `$1${version.split('-')[0]}.0`),
  'deploy/power-automate/portaqor.swagger.json': (text, version) => text.replace(/("info": \{[^}]*?"version": ")[^"]*/, `$1${version}`),
};

export const marked = [
  'README.md', 'docs/README.md', 'docs/guides/installation.md', 'docs/guides/tutorial.md', 'docs/guides/try.md', 'docs/guides/upgrade.md',
  'docs/guides/paqvilo.md', 'docs/guides/browser-integration.md', 'samples/environment/README.md', 'src/client/README.md', ...Object.keys(carriers),
];

function packageVersion(text, version) {
  return text.replace(/("name": "portaqor",\s*"version": ")[^"]*/g, `$1${version}`);
}

/** The names of the files of the browser client carry its version. */
function clientFiles(text, version) {
  return text.replace(/portaqor-client-\d+\.\d+\.\d+(?:-[\w.-]+?)?(?=(?:\.(?:browser|core))?(?:\.classic)?\.(?:js|tgz)\b)/g, `portaqor-client-${version}`);
}

/** The checkout and its release notes, plus the first versioned heading for downloads between releases. */
export function projectOf(root) {
  const read = file => readFileSync(path.join(root, file), 'utf8');
  const version = /<Version>([^<]+)<\/Version>/.exec(read('Directory.Build.props'))[1];
  const heading = new RegExp(`^\\[?v?${RegExp.escape(version)}\\]?(\\s|$)`);
  const log = read('CHANGELOG.md');
  const section = log.split(/^## /m).slice(1).find(text => heading.test(text));
  return {
    version,
    paqvilo: JSON.parse(read('eng/paqvilo/package.json')).devDependencies.paqvilo,
    released: section !== undefined,
    latestRelease: /^## \[?v?(\d+\.\d+\.\d+(?:-[\w.-]+)?)\]?(?:\s|$)/m.exec(log)?.[1],
    changes: section?.split('\n').slice(1).join('\n').trim(),
  };
}

/** GitHub release notes link to the files of this tag. Keep the Markdown out of shell commands. */
export function releaseNotes({ version, changes }, repository) {
  const source = `${repository}/blob/v${version}`;
  const linked = changes.replace(/\]\((?![a-z]+:|\/|#)([^)\s]+)\)/gi, `](${source}/$1)`);
  return `${linked}

### Downloads

Download the signed assets below. For registry installs, see [Portaqor](https://www.nuget.org/packages/Portaqor),
[Portaqor.Admin](https://www.nuget.org/packages/Portaqor.Admin),
[Portaqor.Testing](https://www.nuget.org/packages/Portaqor.Testing),
[Portaqor.Tool](https://www.nuget.org/packages/Portaqor.Tool) and the [npm client](https://www.npmjs.com/package/portaqor).
The [installation guide](${source}/docs/guides/installation.md#6-your-host) covers the installation.

[Verify the signatures and provenance](${source}/eng/README.md#verify-what-you-download) of the files and image.
Verify \`SHA256SUMS\` with its Sigstore bundle before running \`sha256sum -c SHA256SUMS\` in the download folder.
`;
}

export function apply(file, text, project) {
  if (carriers[file]) return carriers[file](text, project.version);
  // The installation and upgrade guides build the same tag that readers can download.
  // The tutorial builds the current checkout. Before the first release all three use main.
  const release = project.released ? project.version : project.latestRelease;
  const guide = file === 'docs/guides/installation.md' || file === 'docs/guides/upgrade.md' || file === 'docs/guides/browser-integration.md';
  const version = guide && release ? release : project.version;
  // Keep the candidate number numeric so rc.2.dev sorts before rc.3.
  const development = /[.-]dev$/.test(version) ? version : version + (version.includes('-') ? '.dev' : '-dev');
  let next = text
    .replace(/(<!--version-->)[^<]*(?=<!--\/-->)/g, `$1${project.version}`)
    .replace(/(version=)\d\S*?[.-]dev(?=\.g\$\()/gi, `$1${development}`)
    .replace(/(git -C portaqor checkout )(?:origin\/main|v\d\S*)/g, `$1${release ? `v${release}` : 'origin/main'}`);
  if (file === 'src/client/README.md') next = clientFiles(next, project.version);
  if (file === 'docs/guides/browser-integration.md') next = next.replace(/npm install portaqor@\d[\w.-]*/g, `npm install portaqor@${version}`);
  if (project.paqvilo) next = next.replace(/`paqvilo@[^`\s]+`/g, '`paqvilo@' + project.paqvilo + '`');
  if (file === 'docs/guides/installation.md')
    next = clientFiles(next, version)
      .replace(/^version=\S+$/gm, `version=${version}`)
      .replace(/(dotnet add package Portaqor(?:\.Admin)? --version )\d\S*/g, `$1${version}`);
  return next;
}

/** What keeps the repository from being released, for the tag if one is given. Empty when nothing does. */
export function releaseProblems(root, tag) {
  const project = projectOf(root);
  const problems = [];
  if (tag && tag !== `v${project.version}`) problems.push(`the tag ${tag} is not v${project.version}, the <Version> of Directory.Build.props.`);
  if (tag && !project.released) problems.push(`CHANGELOG.md has no heading "## [${project.version}]".`);
  if (tag && project.released && !project.changes) problems.push(`CHANGELOG.md has no release notes for ${project.version}.`);
  for (const file of marked) {
    const text = readFileSync(path.join(root, file), 'utf8').replaceAll('\r\n', '\n');
    if (apply(file, text, project) !== text) problems.push(`${file} is out of date. Run "npm run sync" in site/.`);
  }
  return problems;
}
