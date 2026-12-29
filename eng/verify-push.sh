#!/usr/bin/env bash
# Run before connecting to the remote so that a long local run cannot time out the push.
set -euo pipefail
cd -P "$(dirname "$0")/.."
hook=false
if [[ ${1:-} == --hook ]]; then hook=true; shift; fi
remote=${1:-origin}
head=$(git rev-parse HEAD)
base=$(git merge-base HEAD "refs/remotes/$remote/main" 2>/dev/null || git merge-base HEAD refs/heads/main)
receipt=$(git rev-parse --git-path portaqor-checked)
unchanged() {
  if [[ $(git rev-parse HEAD) != "$head" ]] || ! git diff --quiet HEAD; then
    echo 'Run push checks on a clean, unchanged commit.' >&2
    exit 1
  fi
}
unchanged
# Consume a successful manual run once, for this worktree, commit and comparison base.
if [[ -f $receipt ]]; then
  read -r checked against expires < "$receipt" || expires=0
  rm -f "$receipt"
  if [[ $hook == true && ${checked:-} == "$head" && ${against:-} == "$base" && $expires =~ ^[0-9]+$ && $expires -gt $(date +%s) ]]; then
    echo "Using the completed local checks for $head."
    exit 0
  fi
fi

if [[ -d .portaqor/tools/bin ]]; then
  export PATH="$PWD/.portaqor/tools/bin:$PATH"
  export PORTAQOR_TOOLS="${PORTAQOR_TOOLS:-$PWD/.portaqor/tools/bin}"
fi
if [[ -n ${PORTAQOR_TOOLS:-} && -d $PORTAQOR_TOOLS/axe ]]; then
  export PORTAQOR_TESTS_AXE="${PORTAQOR_TESTS_AXE:-$PORTAQOR_TOOLS/axe}"
fi
executable() {
  local file
  file=$(command -v "$1") || { echo "Missing $1 on PATH." >&2; return 1; }
  case $(uname -s) in
    MINGW*|MSYS*|CYGWIN*) cygpath -m "$file" ;;
    *) printf '%s\n' "$file" ;;
  esac
}
PORTAQOR_GIT=$(executable git)
PORTAQOR_DOTNET=$(executable dotnet)
export PORTAQOR_GIT PORTAQOR_DOTNET
git diff --check "$base" HEAD
bash eng/lint-workflows.sh
node --test eng/sonar-dotnet.test.mjs eng/sonar-js/changes.test.mjs eng/sonar-js/tools.test.mjs
npm ci --prefix src/client --ignore-scripts --prefer-offline --no-audit --no-fund
node eng/sonar-js.mjs "$base"
node eng/sonar-dotnet.mjs "$base"
# The same steps as the Linux matrix, with missing prerequisites treated as failures.
bash eng/check.sh --release
if [[ $(uname -s) == Darwin ]]; then
  (cd src/client && npm run --silent test:safari)
fi
unchanged
if [[ $hook == false ]]; then
  printf '%s %s %s\n' "$head" "$base" "$(( $(date +%s) + 900 ))" > "$receipt"
  echo "Local checks passed for $head. Push within 15 minutes to reuse this run."
fi
