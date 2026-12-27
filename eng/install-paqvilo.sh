#!/usr/bin/env bash
# Keep the simulator and its dependencies separate from every Portaqor package.
set -euo pipefail
cd -P "$(dirname "$0")/.."
mkdir -p .portaqor/simulator
cp eng/paqvilo/package.json eng/paqvilo/package-lock.json .portaqor/simulator/
cd .portaqor/simulator
npm ci --ignore-scripts --no-audit --no-fund --include=dev
expected=$(node -p "require('./package.json').devDependencies.paqvilo")
actual=$(node node_modules/paqvilo/bin/paqvilo.mjs --version)
echo "Paqvilo $actual"
if [ "$actual" != "$expected" ]; then echo "Expected Paqvilo $expected" >&2; exit 1; fi
