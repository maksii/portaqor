# Checks and release

```bash
bash eng/check.sh                        # every check and test, about 15 minutes
bash eng/check.sh --release              # a check that could not run fails the run
bash eng/check.sh build licences sign    # only the named steps
```

Logs are in `artifacts/checks`, packages in `artifacts/packages` and `artifacts/signed`, image contents in `artifacts/sbom`.

## What you need

Docker, Node 26, the .NET SDK of `global.json`, Git, OpenSSL and the image `pq-paqvilo:1.0.0-local`
([build it](../docs/guides/paqvilo.md#start)). On Windows, use Git Bash.

The checks look for these programs in the folder of `PORTAQOR_TOOLS`, in `.portaqor/tools/bin` above the repository, then on `PATH`. A missing one
shows as `NOT CHECKED`.

| Program | Version | From |
| --- | --- | --- |
| syft | 1.58.0 | <https://github.com/anchore/syft/releases> |
| trivy | 0.77.0 | <https://github.com/aquasecurity/trivy/releases> |
| cosign | 3.1.7 | <https://github.com/sigstore/cosign/releases> |
| bicep | 0.50.24 | <https://github.com/Azure/bicep/releases> |

`bash eng/install-tools.sh <folder>` downloads them and axe-core for Linux x64. Image signing also needs the image `registry:2`.

| For | Set up |
| --- | --- |
| Tests in Chrome and Edge | The image `pq-browser-branded` of [branded.Dockerfile](../tests/browser/branded.Dockerfile) |
| Accessibility tests | `PORTAQOR_TESTS_AXE`: a folder with `axe.min.js` of [axe-core](https://github.com/dequelabs/axe-core) 4.14.1 |
| Upgrade tests | The image and client of `0.9.0-preview.1` in `.portaqor/baseline` or `PORTAQOR_BASELINE`; `none` skips them |
| Private names | One name per line in `.portaqor/private-names.txt` or the file of `PORTAQOR_PRIVATE_NAMES` |

## Steps

| Step | Fails when |
| --- | --- |
| `licences` | A shipped package or image has a licence that `eng/licences.json` does not allow |
| `vulnerabilities` | A dependency has a known vulnerability |
| `private` | A file holds a private name, something copied from Paqvilo, or an internal number or paper |
| `bicep`, `compose` | A template or Compose file is invalid or has a warning |
| `paqvilo` | The install command of the [guide](../docs/guides/paqvilo.md#start) fails |
| `site` | The [website](../site/README.md) does not build |
| `packages` | Two builds of a package differ, or its contents list, symbols or SourceLink are missing |
| `sign` | Signing or verifying a package fails |
| `image` | An image fails its contents, licence, vulnerability or signing check |
| `leaks` | A log or output of the run holds a token, a secret or an invented person's name |

On GitHub, `checks.yml` runs the steps in four groups. Add a new step to one group. Require the job `checks` for your branch.

The long tests run only when named: `bash eng/check.sh build outages-long` or `bash eng/check.sh build live-long`.

## A release

1. Set `<Version>` in [Directory.Build.props](../Directory.Build.props) and add a heading such as `## [1.2.3]` to [the change log](../CHANGELOG.md).
2. Run `npm ci` and `npm run sync` in `site/`, then commit.
3. Run `bash eng/check.sh --release` on a computer with the upgrade baseline; the build server has none.
4. Push the tag `v1.2.3`. `release.yml` checks, builds, publishes the image to `ghcr.io`, makes a GitHub release and publishes the website.

For a new major or minor version, also update `ClientVersions` in `src/Portaqor/Pipeline`.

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
