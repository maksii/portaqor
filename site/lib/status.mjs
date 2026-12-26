// The version and the commit of the simulator that the guides check out, each decided in one place: <Version> of Directory.Build.props and the
// setup of the build server. Everything else that names them holds the result, so that npm, Dataverse and GitHub read the same; "npm run sync"
// writes it, and the website build and the release fail when a file differs.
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
  'docs/guides/paqvilo.md', 'src/client/README.md', ...Object.keys(carriers),
];

function packageVersion(text, version) {
  return text.replace(/("name": "@portaqor\/client",\s*"version": ")[^"]*/g, `$1${version}`);
}

/** The names of the files of the browser client carry its version. */
function clientFiles(text, version) {
  return text.replace(/portaqor-client-\d+\.\d+\.\d+(?:-(?:preview|rc|alpha|beta)\.\d+)?(?=(?:\.classic)?\.(?:js|tgz))/g, `portaqor-client-${version}`);
}

/** The version, the commit of the simulator, and whether the change log has a heading for the version. */
export function projectOf(root) {
  const read = file => readFileSync(path.join(root, file), 'utf8');
  const version = /<Version>([^<]+)<\/Version>/.exec(read('Directory.Build.props'))[1];
  const heading = new RegExp(`^\\[?v?${RegExp.escape(version)}\\]?(\\s|$)`);
  const section = read('CHANGELOG.md').split(/^## /m).slice(1).find(text => heading.test(text));
  return {
    version,
    paqvilo: /repository: maksii\/paqvilo[^]*?ref: ([0-9a-f]{40})/.exec(read('.github/actions/setup/action.yml'))[1],
    released: section !== undefined,
    changes: section?.split('\n').slice(1).join('\n').trim(),
  };
}

/** GitHub release notes link to the files of this tag. Keep the Markdown out of shell commands. */
export function releaseNotes({ version, changes }, repository) {
  const source = `${repository}/blob/v${version}`;
  const linked = changes.replace(/\]\((?![a-z]+:|\/|#)([^)\s]+)\)/gi, `](${source}/$1)`);
  return `${linked}

### Downloads

Download the Portaqor and Portaqor.Admin NuGet packages and the browser client from the assets below.
This workflow does not publish to NuGet.org or npm.

[Verify the signatures and provenance](${source}/eng/README.md#verify-what-you-download) of the files and image.
Verify \`SHA256SUMS\` with its Sigstore bundle before running \`sha256sum -c SHA256SUMS\` in the download folder.
`;
}

export function apply(file, text, project) {
  if (carriers[file]) return carriers[file](text, project.version);
  let next = text
    .replace(/(<!--version-->)[^<]*(?=<!--\/-->)/g, `$1${project.version}`)
    // The version of a build from source: the number of the packages, then "-dev" and the commit.
    .replace(/(version=)\d\S*?(?=-dev\.g\$\()/gi, `$1${project.version}`)
    // What a build from source checks out. Before the first release there is no tag.
    .replace(/(git -C portaqor checkout )(?:origin\/main|v\d\S*)/g, `$1${project.released ? `v${project.version}` : 'origin/main'}`);
  if (file === 'src/client/README.md') next = clientFiles(next, project.version);
  if (project.paqvilo)
    next = next
      .replace(/(git -C \S*paqvilo\S* checkout )[0-9a-f]{40}/g, `$1${project.paqvilo}`)
      .replace(/(ref: )[0-9a-f]{40}(?= +# a commit of its branch)/g, `$1${project.paqvilo}`);
  if (file === 'docs/guides/installation.md')
    next = clientFiles(next, project.version)
      .replace(/^version=\S+$/gm, `version=${project.version}`)
      .replace(/(dotnet add package Portaqor(?:\.Admin)? --version )\d\S*/g, `$1${project.version}`);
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
    if (apply(file, text, project) !== text) problems.push(`${file} does not say what Directory.Build.props and the change log decide: run "npm run sync" in site/.`);
  }
  return problems;
}
