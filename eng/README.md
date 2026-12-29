# Checks and release

```bash
bash eng/check.sh                        # standard checks and tests
bash eng/check.sh --release              # a check that could not run fails the run
bash eng/check.sh build licences packages sign    # only the named steps
```

Logs are in `artifacts/checks`, packages in `artifacts/packages` and `artifacts/signed`, image contents in `artifacts/sbom`.

## Before a push

Install the prerequisites below and put actionlint and ShellCheck on your path. Fetch the remote
`main` branch. Run `bash eng/verify-push.sh` on a clean commit, passing the remote name if you use
one other than `origin`. The command runs workflow lint, local analysis of
[JavaScript and TypeScript](sonar-js/README.md) and [C#](sonar-dotnet.md) changes since the
merge base, then `bash eng/check.sh --release`. On macOS the hook also runs the built client
in native Safari. Enable Safari WebDriver on the Mac before the first run with
`sudo safaridriver --enable`. To repeat just that check, run `npm run test:safari`
from `src/client` after building the client. A missing required tool
or a failed step stops the push. These checks build and test local artifacts without publishing them.

The hook accepts one successful run in this worktree for the same commit and merge base for 15 minutes.
Otherwise it runs the checks itself. A push of several refs at the same commit runs them once.
Local analysis uses public analyzer packages and needs no server token. GitHub still runs Windows,
Safari, dependency review, CodeQL and the configured SonarQube quality gate, including coverage and
duplication. Review those results before merging.

## What you need

Use Docker with Compose, Node.js 26.13.1 or later in the 26.x line, the .NET SDK of `global.json`, Git and OpenSSL.
The Dataverse setup tests use PowerShell 7 (`pwsh`). The plug-in tests need .NET Framework 4.6.2 or later on Windows, or Mono on Linux and macOS
(`sudo apt-get install mono-devel` on Ubuntu, `brew install mono` on macOS). On Windows, use Git Bash.

Run `bash eng/check.sh build dataverse-plugin power-platform` to build the solution and test the plug-in
and Power Platform samples locally. These tests use no live environment.

`bash eng/check.sh client-build site site-browser` builds the website and checks layout, navigation
and search in Chromium. Set `PORTAQOR_TESTS_AXE` to include accessibility checks, as CI does.

The full suite runs [Paqvilo Mirage](../docs/guides/paqvilo.md#get-it) both as a separate Node.js process and in Docker.
From the repository root, install the CLI and pull the image before running the checks.

```bash
bash eng/install-paqvilo.sh
docker compose -f samples/environment/compose.mirage.yml pull mirage
```

The checks look for these programs in the folder of `PORTAQOR_TOOLS`, in `.portaqor/tools/bin` above the repository, then on `PATH`. A missing one
shows as `NOT CHECKED`.

| Program | Version | From |
| --- | --- | --- |
| syft | 1.58.0 | <https://github.com/anchore/syft/releases> |
| trivy | 0.77.0 | <https://github.com/aquasecurity/trivy/releases> |
| cosign | 3.1.7 | <https://github.com/sigstore/cosign/releases> |
| bicep | 0.50.24 | <https://github.com/Azure/bicep/releases> |

`bash eng/install-tools.sh <folder>` downloads them and axe-core for Linux x64 or macOS (Apple silicon and Intel). Image signing also needs the image `registry:2`.

| For | Set up |
| --- | --- |
| Tests in Chrome and Edge | The image `pq-browser-branded` of [branded.Dockerfile](../tests/browser/branded.Dockerfile) |
| Accessibility tests | `PORTAQOR_TESTS_AXE`: a folder with `axe.min.js` of [axe-core](https://github.com/dequelabs/axe-core) 4.14.1 |
| Upgrade tests | [Portaqor 1.0.0](https://github.com/maksii/portaqor/releases/tag/v1.0.0) host image and client, fetched automatically for `deploy` |
| Private names | One name per line in `.portaqor/private-names.txt` or the file of `PORTAQOR_PRIVATE_NAMES` |

### Upgrade and rollback

Run `bash eng/check.sh client-build build deploy leaks` to exercise the published host and client.
The `baseline` step pulls the image by digest and checks the client archive against the SHA-256 in
[upgrade-baseline.json](upgrade-baseline.json). It runs before `deploy` both locally and in CI.
For a machine that will be offline, run `bash eng/install-baseline.sh` while connected. The host image
stays in Docker and the client archive in `.portaqor/baseline`. To use another cache, set
`PORTAQOR_BASELINE` to its absolute path for both installation and tests. A missing download or
checksum mismatch fails the check. If a cached archive is corrupt, remove that archive and run the installer again.

The test starts two 1.0.0 hosts with schema 0003, applies all later migrations under load, replaces
one host at a time and rolls both back on the upgraded schema. A second test runs the released client
against the new hosts. The release files stay separate from the current build.
The worker group also tests the 1.1.1 schema (0012) with existing jobs, shared state and completed
request keys. It runs the older insert statements again after upgrading to check a mixed deployment.

## macOS

Install Git, the .NET SDK of [global.json](../global.json) and Node.js 26.13.1 or later in the 26.x line for your Mac.
The system Bash and OpenSSL work. From the repository root, build and test the client and build the .NET projects with
`/bin/bash eng/check.sh client-build build client-unit`.

For the full checks, start Docker Desktop with Linux containers and Docker Engine 28 or later.
The [offline system](../deploy/README.md#the-complete-system) uses an isolated bridge. Run the
[Paqvilo setup commands](#what-you-need) above, then prepare the test tools from the repository root.

```bash
/bin/bash eng/install-tools.sh .portaqor/tools/bin
docker pull registry:2
```

Chrome, Edge and the published Portaqor 1.0.0 image need Docker's amd64 emulation on Apple silicon.
The other browsers run natively. Build the image once to include Chrome and Edge.

```bash
version=$(node -p "require('./src/client/package.json').devDependencies['@playwright/test']")
docker build --platform linux/amd64 -t "pq-browser-branded:$version" --build-arg PLAYWRIGHT_VERSION="$version" -f tests/browser/branded.Dockerfile tests/browser
```

For each shell, set the path to axe-core. Set `PORTAQOR_PRIVATE_NAMES=none` only if you have no private names list.

```bash
export PORTAQOR_TESTS_AXE="$PWD/.portaqor/tools/bin/axe"
export PORTAQOR_PRIVATE_NAMES=none
/bin/bash eng/check.sh
```

The first run downloads container images. The checks run at most two groups of tests at a time on macOS to limit
memory use in Docker Desktop. Allow several GB of free Docker disk space for temporary PostgreSQL volumes.
Logs for each step are in `artifacts/checks/logs`.

## Steps

| Step | Fails when |
| --- | --- |
| `licences` | A shipped package or image has a licence that `eng/licences.json` does not allow |
| `vulnerabilities` | A dependency has a known vulnerability |
| `private` | A file holds a private name, something copied from Paqvilo, or an internal number or paper |
| `bicep`, `compose` | A template or Compose file is invalid or has a warning |
| `azure-smoke` | The Azure smoke script mishandles simulated job and stream responses |
| `azure-metrics` | The metrics collector requests the wrong time window or misreports simulated CPU usage |
| `dataverse-plugin` | The .NET Framework plug-in test program fails to build or run |
| `power-platform` | A model-driven app, Server Logic or canvas app sample test fails, or any of the three folders runs no tests |
| `baseline`, `deploy` | The previous release cannot be verified or a Compose, browser compatibility, upgrade or rollback test fails |
| `paqvilo` | The [CLI installer](../docs/guides/paqvilo.md#get-it) fails |
| `site` | The [website](../site/README.md) does not build |
| `packages` | Two builds differ, required contents or symbols are missing, Admin allows a different core version, or a clean ASP.NET Core host cannot install and register the packages |
| `sign` | Signing or verifying a package fails |
| `image` | An image fails its contents, licence, vulnerability or signing check |
| `leaks` | A log or output of the run holds a token, a secret or an invented person's name |

On GitHub, `checks.yml` runs the steps in eight groups. The worker stress tests run on a separate machine from file and webhook tests.
The Windows job also runs the development tool against an installed PostgreSQL server. Add a new step to one group. Require the job `checks` for your branch.

The long tests run only when named: `bash eng/check.sh build outages-long` or `bash eng/check.sh build live-long`.

## Repository protection

Require a pull request on `main`, including for administrators. Require an up-to-date branch,
resolved conversations, linear history and the GitHub Actions checks `checks`, `PR title` and
`Security gate`. Use the PR title and body when squashing. Block changes and deletion of
existing `v*` tags. Require full commit pins for external actions.

The [security workflow](../.github/workflows/security.yml) compares dependencies on pull requests
and runs extended CodeQL queries for Actions, C# and JavaScript/TypeScript on every PR, main push
and weekly schedule. The separate GitHub code scanning rule blocks missing analysis, errors
and high or critical security alerts on changed code. The existing package audits still check
the entire dependency tree. Dependabot groups weekly updates by ecosystem.

### SonarQube

Bind the private `portaqor` project to this repository with the SonarQube GitHub App. Set
`SONAR_HOST_URL` and a project analysis token in `SONAR_TOKEN`. Use the extended C# and Azure
Resource Manager profiles and the shared JavaScript and TypeScript profiles. Analyze `main`
before comparing pull requests. The new-code gate requires no new issues, all hotspots reviewed,
at most 3% duplication and at least 50% coverage.

The [analysis job](../.github/workflows/sonarqube.yml) runs SonarScanner for .NET around a fresh
solution build. The test projects and their fixture hosts count as tests. The published testing
library counts as product code. The job imports .NET unit and test kit coverage as XML and browser client
unit coverage as LCOV. Integration and browser journeys run separately. Fork and Dependabot
pull requests run the checks that need no SonarQube credentials.

The runner imports the Roslyn analyzers from the authenticated SonarQube plugin API.
When upgrading the server plugins, verify the version and both archive checksums in
[`eng/sonar-analyzers.sh`](sonar-analyzers.sh). After a scanner upgrade, check that the scanner
uses that cache and the analysis logs show both XML reports and the LCOV report.

## A release

1. Set `<Version>` in [Directory.Build.props](../Directory.Build.props) and write the release notes under a heading
   such as `## [1.2.3]` in [the change log](../CHANGELOG.md). GitHub shows this section with the image digest and verification instructions.
2. Run `npm ci` and `npm run sync` in `site/`. Rebuild the [CDN files](../cdn/README.md) with
   `cd src/client && npm ci && npm run build && node scripts/cdn.mjs --write` from the repository root.
   Commit the version changes, scripts and integrity manifest together. The `client-build` check compares
   the four CDN scripts and all hashes against a fresh build.
3. Run `bash eng/check.sh --release`. CI also tests the upgrade from the pinned release.
4. Push the tag `v1.2.3`. `release.yml` checks, builds, publishes the image to `ghcr.io`, makes a GitHub release and publishes the website.

For a new major or minor version, also update `ClientVersions` in `src/Portaqor/Pipeline`.
When the previous supported line changes, update the version, published image digest and client archive
checksum in `eng/upgrade-baseline.json` and the schema assertions in `ComposeTests.Upgrade.cs`.
Add the checksums of any new migrations to `MigrationTests` before tagging.
For a concurrent index, follow migration 0004. Use one `CREATE [UNIQUE] INDEX CONCURRENTLY IF NOT EXISTS`
statement on a `portaqor` table with unquoted names and the default btree method. Match the keys and
predicate to the output of `pg_get_indexdef(indexrelid, 0, true)` so an upgrade can verify an existing index.

For a release candidate, use a version such as `1.2.3-rc.1` and a tag such as `v1.2.3-rc.1`.
The workflow signs the same files and versioned image, marks the GitHub release as a pre-release,
keeps the latest stable release and publishes the candidate's documentation.

Once per repository:

- Under **Pages**, choose **GitHub Actions**; in the environment `github-pages`, allow tags `v*`.
- Run the private-name check locally with the private list or companion before a release.
  Without a list, hosted checks explicitly declare that part unavailable.
- Enable **Private vulnerability reporting**.
- After the first release, make the `ghcr.io` package public.

### Verify what you download

```sh
gh attestation verify <file> --repo <owner>/<repository>
gh attestation verify oci://ghcr.io/<owner>/<repository>:<version> --repo <owner>/<repository>

cosign verify-blob <file> --bundle <file>.sigstore.json \
  --certificate-identity https://github.com/<owner>/<repository>/.github/workflows/release.yml@refs/tags/v<version> \
  --certificate-oidc-issuer https://token.actions.githubusercontent.com
cosign verify ghcr.io/<owner>/<repository>:<version> \
  --certificate-identity https://github.com/<owner>/<repository>/.github/workflows/release.yml@refs/tags/v<version> \
  --certificate-oidc-issuer https://token.actions.githubusercontent.com
```

### Push to NuGet.org and npm

After a stable release, run [Publish packages](../.github/workflows/publish.yml) on `main`.
Supply the release tag and choose `both`, `nuget` or `npm`. The job checks
the provenance of the five published archives against the tag, commit and release workflow.
It publishes those files without rebuilding them or executing package scripts. Use a single
registry to finish a partial release. Never reuse a version for different files.

The signed GitHub archive for 1.1.0 still uses the original scoped name. For that version,
install `portaqor@1.1.0` from npm. Do not push the old archive to npm. For newer releases
the job checks the public name and version inside the archive before publishing.

Set up trusted publishing once per repository.

1. Limit the GitHub environment `registries` to the `main` branch. Set its variable `NUGET_USER`
   to the NuGet.org username that owns the publishing policy.
2. In [NuGet.org trusted publishing](https://learn.microsoft.com/en-us/nuget/nuget-org/trusted-publishing),
   select the package owner and **Push new packages and package versions**. Enter `Portaqor`,
   `Portaqor.Admin`, `Portaqor.Testing` and `Portaqor.Tool` as separate exact IDs. Add any new ID
   before tagging its first release and check both archives in `publish.yml`.
3. For [npm trusted publishing](https://docs.npmjs.com/trusted-publishers/), configure
   the unscoped package `portaqor` for GitHub Actions and allow direct publishing.
4. On both registries use the GitHub owner and repository of this project, workflow filename
   `publish.yml` and environment `registries`. No long-lived registry tokens are needed in GitHub.

For a manual upload, verify the downloaded files before either push:

```sh
gh release download v<version> --repo <owner>/<repository> --dir release
# Follow "Verify what you download" above before publishing.
dotnet nuget push "release/*.nupkg" --source https://api.nuget.org/v3/index.json --api-key <key>
npm publish release/portaqor-client-<version>.tgz --access public             # a release
npm publish release/portaqor-client-<version>.tgz --access public --tag next  # or a pre-release
```

The packages have no author signature. To add one, run
`dotnet run --project eng/Release -- sign --certificate <pfx> --password-variable <name> --timestamper <url>`.
