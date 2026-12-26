#!/usr/bin/env bash
# Downloads syft, trivy, cosign, bicep and axe-core for Linux x64 into a folder, in the versions that the checks were written with, and compares
# each download with its checksum: the one that its publisher gives (GitHub for bicep, the npm registry for axe-core). For the build server: bash eng/install-tools.sh <folder>
set -euo pipefail
mkdir -p "${1:?folder for the tools}"; folder=$(cd "$1" && pwd); work=$(mktemp -d); trap 'rm -rf "$work"' EXIT; cd "$work"
get() { curl --fail --silent --show-error --location --retry 3 --output "$2" "$1"
  case $3 in
    sha256:*) echo "${3#sha256:}  $2" | sha256sum --check --quiet;;
    sha512:*) [ "sha512:$(openssl dgst -sha512 -binary "$2" | base64 --wrap=0)" = "$3" ] || { echo "$2 is not the expected file"; exit 1; };;
    *) echo "$2 has no checksum"; exit 1;;
  esac; }

get https://github.com/anchore/syft/releases/download/v1.58.0/syft_1.58.0_linux_amd64.tar.gz syft.tar.gz sha256:8bf6b1b9f1cd0b9eaca595f8f4b45f5d2815850a5b0f78d31fac0023772d24e8
get https://github.com/aquasecurity/trivy/releases/download/v0.77.0/trivy_0.77.0_Linux-64bit.tar.gz trivy.tar.gz sha256:c9504e6ff8184b91e8e7266c84ad8538f76347f1e5488e07cb083855883cd9a6
get https://github.com/sigstore/cosign/releases/download/v3.1.7/cosign-linux-amd64 cosign sha256:51c91de4d1a42872db0067b48518175e8cb08f6c1d53c21bdc8cb1c552f53afe
get https://github.com/Azure/bicep/releases/download/v0.50.24/bicep-linux-x64 bicep sha256:34ed5bae619f0f3ed2a131ea8b297a4a7236ca848ff31118a36732b52885a01f
get https://registry.npmjs.org/axe-core/-/axe-core-4.14.1.tgz axe.tgz sha512:FHfa+lmNjQZfJz1q8wKqIDwC6DExcHt/pkjNQb09a3NPjCKg2rhu5qb2S4r76ASyFNNtuFooJpZe37OgudVGtQ==
tar -xzf syft.tar.gz syft; tar -xzf trivy.tar.gz trivy; tar -xzf axe.tgz package/axe.min.js
install -m 0755 syft trivy cosign bicep "$folder"
# Only the tests read it: axe-core is under MPL and is neither copied into the repository nor shipped.
mkdir -p "$folder/axe"; install -m 0644 package/axe.min.js "$folder/axe"
