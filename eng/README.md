# Checks and release

```bash
bash eng/check.sh                        # every check and test, about 15 minutes
bash eng/check.sh --release              # a check that could not run fails the run
bash eng/check.sh build licences sign    # only the named steps
```

Logs are in `artifacts/checks`, packages in `artifacts/packages` and `artifacts/signed`, image contents in `artifacts/sbom`.

## What you need

Use Docker with Compose, Node.js 26.13.1 or later in the 26.x line, the .NET SDK of `global.json`, Git and OpenSSL.
On Windows, use Git Bash.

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
| Upgrade tests | The image and client of `0.9.0-preview.1` in `.portaqor/baseline` or `PORTAQOR_BASELINE`; `none` skips them |
| Private names | One name per line in `.portaqor/private-names.txt` or the file of `PORTAQOR_PRIVATE_NAMES` |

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

Chrome and Edge use x64 Linux packages. On Apple silicon this one image needs Docker's amd64 emulation.
The other browsers run natively. Build the image once to include Chrome and Edge.

```bash
version=$(node -p "require('./src/client/package.json').devDependencies['@playwright/test']")
docker build --platform linux/amd64 -t "pq-browser-branded:$version" --build-arg PLAYWRIGHT_VERSION="$version" -f tests/browser/branded.Dockerfile tests/browser
```

For each shell, set the path to axe-core. If you have neither the unpublished upgrade preview nor a private names list,
declare that as the public build does. Leave out the corresponding assignment when you have either one.

```bash
export PORTAQOR_TESTS_AXE="$PWD/.portaqor/tools/bin/axe"
export PORTAQOR_BASELINE=none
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
| `paqvilo` | The [CLI installer](../docs/guides/paqvilo.md#get-it) fails |
| `site` | The [website](../site/README.md) does not build |
| `packages` | Two builds differ, required contents or symbols are missing, Admin allows a different core version, or a clean ASP.NET Core host cannot install and register the packages |
| `sign` | Signing or verifying a package fails |
| `image` | An image fails its contents, licence, vulnerability or signing check |
| `leaks` | A log or output of the run holds a token, a secret or an invented person's name |

On GitHub, `checks.yml` runs the steps in four groups. Add a new step to one group. Require the job `checks` for your branch.

The long tests run only when named: `bash eng/check.sh build outages-long` or `bash eng/check.sh build live-long`.

## A release

1. Set `<Version>` in [Directory.Build.props](../Directory.Build.props) and write the release notes under a heading
   such as `## [1.2.3]` in [the change log](../CHANGELOG.md). GitHub shows this section with the image digest and verification instructions.
2. Run `npm ci` and `npm run sync` in `site/`, then commit.
3. Run `bash eng/check.sh --release` on a computer with the upgrade baseline; the build server has none.
4. Push the tag `v1.2.3`. `release.yml` checks, builds, publishes the image to `ghcr.io`, makes a GitHub release and publishes the website.

For a new major or minor version, also update `ClientVersions` in `src/Portaqor/Pipeline`.
Add the checksums of any new migrations to `MigrationTests` before tagging.
For a concurrent index, follow migration 0004. Use one `CREATE [UNIQUE] INDEX CONCURRENTLY IF NOT EXISTS`
statement on a `portaqor` table with unquoted names and the default btree method. Match the keys and
predicate to the output of `pg_get_indexdef(indexrelid, 0, true)` so an upgrade can verify an existing index.

For a release candidate, use a version such as `1.2.3-rc.1` and a tag such as `v1.2.3-rc.1`.
The workflow signs the same files and versioned image, marks the GitHub release as a pre-release,
keeps the latest stable release and publishes the candidate's documentation.

Once per repository:

- Under **Pages**, choose **GitHub Actions**; in the environment `github-pages`, allow tags `v*`.
- Set the secret `PORTAQOR_PRIVATE_NAMES`.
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

From the files of the release, after verifying them:

```sh
gh release download v<version> --repo <owner>/<repository> --dir release
dotnet nuget push "release/*.nupkg" --source https://api.nuget.org/v3/index.json --api-key <key>
npm publish release/portaqor-client-<version>.tgz --access public             # a release
npm publish release/portaqor-client-<version>.tgz --access public --tag next  # or a pre-release
```

The packages have no author signature. To add one, run
`dotnet run --project eng/Release -- sign --certificate <pfx> --password-variable <name> --timestamper <url>`.
