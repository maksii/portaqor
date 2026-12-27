#!/usr/bin/env bash
# Test collect.sh locally with the system date command, including a UTC year boundary.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT

az() {
  case "$*" in
    "account show "*) echo subscription ;;
    "resource list "*db-*) echo portaqor-perf-db-trial ;;
    "resource list "*client-*) echo portaqor-perf-client-1 ;;
    "monitor metrics list "*)
      echo "$*" >> "$tmp/requests"
      printf '1200000000\t2100000000\n' ;;
    *) exit 1 ;;
  esac
}

echo '{"rows":[["WINDOW calls 2026-12-31T23:59:49Z 2026-12-31T23:59:59Z"]]}' > "$tmp/log.json"
(source "$here/collect.sh" group "$tmp/log.json") > "$tmp/result"
[ "$(grep -c -- '--start-time 2026-12-31T23:59:00Z --end-time 2027-01-01T00:01:00Z' "$tmp/requests")" = 7 ]
[ "$(grep -c 'cores[[:space:]]1.20[[:space:]]2.10' "$tmp/result")" = 6 ]
