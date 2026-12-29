#!/usr/bin/env bash
# On a hosted Linux x64 runner, install both tools into a disposable directory.
set -euo pipefail
cd "$(dirname "$0")/.."
if [[ ${1:-} == --install ]]; then
  tools=$(mktemp -d)
  trap 'rm -rf "$tools"' EXIT
  (
    cd "$tools"
    curl -fsSL --retry 3 -o lint.tgz https://github.com/rhysd/actionlint/releases/download/v1.7.12/actionlint_1.7.12_linux_amd64.tar.gz
    curl -fsSL --retry 3 -o shell.txz https://github.com/koalaman/shellcheck/releases/download/v0.12.0/shellcheck-v0.12.0.linux.x86_64.tar.xz
    echo '8aca8db96f1b94770f1b0d72b6dddcb1ebb8123cb3712530b08cc387b349a3d8  lint.tgz' | sha256sum -c -
    echo '28827970d4166f58329182a0593f506ea54b40e34f18414ff43392baff9dc754  shell.txz' | sha256sum -c -
    tar -xzf lint.tgz actionlint
    tar -xJf shell.txz --strip-components=1 shellcheck-v0.12.0/shellcheck
  )
  export PATH="$tools:$PATH"
fi
shellcheck .githooks/* eng/install-hooks.sh eng/lint-workflows.sh eng/sonar-analyzers.sh eng/verify-push.sh
actionlint -shellcheck "$(command -v shellcheck)"
