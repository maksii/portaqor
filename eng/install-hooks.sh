#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."
current=$(git config --get core.hooksPath || true)
if [[ -n "$current" && "$current" != .githooks ]]; then
  echo "A custom hooks path is already configured ($current). Reconcile it before installing." >&2
  exit 1
fi
node --test eng/contribution.test.mjs
git config --local core.hooksPath .githooks
echo "Portaqor hooks enabled for this clone."
