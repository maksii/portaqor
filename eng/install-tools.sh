#!/usr/bin/env bash
# Downloads syft, trivy, cosign, bicep and axe-core for macOS or Linux x64 into a folder, in the versions that the checks were written with, and compares
# each download with its checksum: the one that its publisher gives (GitHub for bicep, the npm registry for axe-core). For the build server: bash eng/install-tools.sh <folder>
set -euo pipefail
mkdir -p "${1:?folder for the tools}"; folder=$(cd "$1" && pwd); work=$(mktemp -d); trap 'rm -rf "$work"' EXIT; cd "$work"
get() { curl --fail --silent --show-error --location --retry 3 --output "$2" "$1"
  case $3 in
    sha256:*) actual=sha256:$(openssl dgst -sha256 < "$2" | awk '{print $NF}');;
    sha512:*) actual=sha512:$(openssl dgst -sha512 -binary "$2" | openssl base64 -A);;
    *) echo "$2 has no checksum"; exit 1;;
  esac
  [ "$actual" = "$3" ] || { echo "$2 is not the expected file"; exit 1; }; }

case $(uname -s)-$(uname -m) in
  Darwin-arm64)
    get https://github.com/anchore/syft/releases/download/v1.58.0/syft_1.58.0_darwin_arm64.tar.gz syft.tar.gz sha256:24818be31c9473ad791e80802412e0942da8a2747facb53432b0c3053a699053
    get https://github.com/aquasecurity/trivy/releases/download/v0.77.0/trivy_0.77.0_macOS-ARM64.tar.gz trivy.tar.gz sha256:83a0ed9b360e31c07b9bdfed3dadea01136f83fbe3b7f6f57112b2aa033783c5
    get https://github.com/sigstore/cosign/releases/download/v3.1.7/cosign-darwin-arm64 cosign sha256:b631fe3891235e5359c0564b789b958862b36cb16ef476954caac7e57c150522
    get https://github.com/Azure/bicep/releases/download/v0.50.24/bicep-osx-arm64 bicep sha256:73ad379452de172d53c552efd2c5352bd544fe375c03c4d76e38729646e4cd71
    ;;
  Darwin-x86_64)
    get https://github.com/anchore/syft/releases/download/v1.58.0/syft_1.58.0_darwin_amd64.tar.gz syft.tar.gz sha256:2c9a9b71cc4437e3cf32a4f1ff05867cb4afc8a8f7fa93ee1dc4dcd6de632cc4
    get https://github.com/aquasecurity/trivy/releases/download/v0.77.0/trivy_0.77.0_macOS-64bit.tar.gz trivy.tar.gz sha256:80418b41b3371b2013a28d438f6051e0d430ba6619a71efb4bcb423b367fdfd7
    get https://github.com/sigstore/cosign/releases/download/v3.1.7/cosign-darwin-amd64 cosign sha256:95e7b4de8ede9874d7e3550e80ba792341490fa6ad33b8dd704dec9fa86943b6
    get https://github.com/Azure/bicep/releases/download/v0.50.24/bicep-osx-x64 bicep sha256:891f97bb29f1d02deae5f8da6b992e56b495cb3d2158fcd7f56b42715d8d5e1d
    ;;
  Linux-x86_64)
    get https://github.com/anchore/syft/releases/download/v1.58.0/syft_1.58.0_linux_amd64.tar.gz syft.tar.gz sha256:8bf6b1b9f1cd0b9eaca595f8f4b45f5d2815850a5b0f78d31fac0023772d24e8
    get https://github.com/aquasecurity/trivy/releases/download/v0.77.0/trivy_0.77.0_Linux-64bit.tar.gz trivy.tar.gz sha256:c9504e6ff8184b91e8e7266c84ad8538f76347f1e5488e07cb083855883cd9a6
    get https://github.com/sigstore/cosign/releases/download/v3.1.7/cosign-linux-amd64 cosign sha256:51c91de4d1a42872db0067b48518175e8cb08f6c1d53c21bdc8cb1c552f53afe
    get https://github.com/Azure/bicep/releases/download/v0.50.24/bicep-linux-x64 bicep sha256:34ed5bae619f0f3ed2a131ea8b297a4a7236ca848ff31118a36732b52885a01f
    ;;
  *) echo "Unsupported platform: $(uname -sm)" >&2; exit 1;;
esac
get https://registry.npmjs.org/axe-core/-/axe-core-4.14.1.tgz axe.tgz sha512:FHfa+lmNjQZfJz1q8wKqIDwC6DExcHt/pkjNQb09a3NPjCKg2rhu5qb2S4r76ASyFNNtuFooJpZe37OgudVGtQ==
tar -xzf syft.tar.gz syft; tar -xzf trivy.tar.gz trivy; tar -xzf axe.tgz package/axe.min.js
install -m 0755 syft trivy cosign bicep "$folder"
# Only the tests read it: axe-core is under MPL and is neither copied into the repository nor shipped.
mkdir -p "$folder/axe"; install -m 0644 package/axe.min.js "$folder/axe"
