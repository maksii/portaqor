#!/usr/bin/env bash
# The previous release is public. Reuse verified local artifacts when the machine is offline.
set -euo pipefail
cd -P "$(dirname "$0")/.."
version=$(node -p "require('./eng/upgrade-baseline.json').version")
image=$(node -p "require('./eng/upgrade-baseline.json').image")
expected=$(node -p "require('./eng/upgrade-baseline.json').clientSha256")
cache=${PORTAQOR_BASELINE:-.portaqor/baseline}
if [ "$cache" = none ]; then echo "PORTAQOR_BASELINE must name a cache directory. Unset it for the default." >&2; exit 1; fi
mkdir -p "$cache"
name="portaqor-client-$version.tgz"
package="$cache/$name"

if [ ! -f "$package" ]; then
  temp=$(mktemp "$cache/.download.XXXXXX")
  trap 'rm -f "$temp"' EXIT
  curl --fail --silent --show-error --location --retry 3 --output "$temp" "https://github.com/maksii/portaqor/releases/download/v$version/$name"
  package=$temp
fi
if [ "$(openssl dgst -sha256 < "$package" | awk '{print $NF}')" != "$expected" ]; then
  echo "Wrong checksum for $name. Check the release and the baseline cache." >&2
  exit 1
fi
if [ "$package" != "$cache/$name" ]; then mv "$package" "$cache/$name"; fi
# The published host has one architecture. New hosts and other services use the machine's native platform.
if ! docker image inspect "$image" >/dev/null 2>&1; then docker pull --platform linux/amd64 "$image"; fi
echo "Verified $name and found $image"
