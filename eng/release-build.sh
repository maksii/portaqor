#!/usr/bin/env bash
# What a release publishes, built from a clean checkout: the packages in artifacts/packages, the image of the sample host in
# artifacts/image.tar and its list of contents in artifacts/sbom. It runs after eng/check.sh --release, and apart from it, so that nothing that
# the tests downloaded and ran has touched what gets signed. Nothing is published or signed here.
#   bash eng/release-build.sh [tag]     with a tag such as v1.2.3 the version of everything must be 1.2.3
# It needs Docker, Git, Node 26, the .NET SDK of global.json, and syft, trivy, cosign and the image registry:2 (eng/README.md).
set -euo pipefail
cd -P "$(dirname "$0")/.."
tag=${1:-}
# The tag, the files that carry the version and the change log agree, or nothing is built (site/release-version.mjs).
mkdir -p artifacts
version=$(node site/release-version.mjs "$tag" artifacts/release-notes.md)
export CI=true MSYS_NO_PATHCONV=1
dotnet restore Portaqor.slnx
dotnet run --project eng/Release -c Release -- packages --strict
locked=$(mktemp -d); trap 'rm -rf "$locked"' EXIT
case $(uname -s) in MINGW*|MSYS*|CYGWIN*) locked=$(cygpath -m "$locked");; esac
dotnet run --project eng/Release -c Release -- locked-packages "$locked"
docker build --file deploy/Dockerfile --build-context packages="$locked" \
  --label "org.opencontainers.image.source=${GITHUB_SERVER_URL:-https://github.com}/${GITHUB_REPOSITORY:-example/portaqor}" \
  --label "org.opencontainers.image.revision=$(git rev-parse HEAD)" --label "org.opencontainers.image.version=$version" \
  --label "org.opencontainers.image.created=$(git log -1 --format=%cI)" \
  --label "org.opencontainers.image.title=Portaqor sample host" \
  --label "org.opencontainers.image.description=The sample host of Portaqor, a backend framework for Microsoft Power Pages. The licences are in /app/licenses." \
  --tag portaqor-host:release .
dotnet run --project eng/Release -c Release -- image --image portaqor-host:release --strict
docker save --output artifacts/image.tar portaqor-host:release
