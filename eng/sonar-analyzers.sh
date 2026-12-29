#!/usr/bin/env bash
# The UI requires an interactive login. Fetch the same Roslyn bundles from the
# authenticated plugin API and prime SonarScanner for .NET 12.2's private cache.
set -euo pipefail
cache="${TMPDIR:?}/.sonarqube/resources"
mkdir -p "$cache"
cd "$cache"
version=10.35.0.4138
install_analyzer() {
  local plugin=$1 slot=$2 digest=$3 archive="SonarAnalyzer-$1-$version.zip"
  mkdir "$slot"
  curl -fsS --retry 3 --header @- -o "$slot/plugin.jar" \
    "${SONAR_HOST_URL:?}/api/plugins/download?plugin=$plugin" <<<"Authorization: Bearer ${SONAR_TOKEN:?}"
  unzip -p "$slot/plugin.jar" "static/$archive" > "$slot/$archive"
  echo "$digest  $slot/$archive" | sha256sum --check
  unzip -q "$slot/$archive" -d "$slot"
  rm "$slot/plugin.jar"
}
install_analyzer csharp 0 cbae6e679cf21ca81668b9508a0376297226eca132b125dd28a4663f656a3a41
install_analyzer vbnet 1 0abe62c751c0b7b7f64449018facd9f767276c3de0b2da39872d213ea1a93600
node --input-type=module - "$version" <<'JS'
import { writeFileSync } from 'node:fs';
import { resolve } from 'node:path';
const version = process.argv[2];
const entries = ['csharp', 'vbnet'].map((plugin, i) =>
  [`${plugin}/${version}/SonarAnalyzer-${plugin}-${version}.zip`, resolve(String(i))]);
writeFileSync('index.json', JSON.stringify(Object.fromEntries(entries)));
JS
