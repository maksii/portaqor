#!/usr/bin/env bash
# Every check and every test of the repository, with one command:
#   bash eng/check.sh                        all of it; about 15 minutes on a quiet machine
#   bash eng/check.sh --release              as a release: a check that could not run fails it too
#   bash eng/check.sh build licences sign    only the named steps; the names are those of the output below
#   bash eng/check.sh build outages-long     the long outage tests, about 12 minutes; only when named
#   bash eng/check.sh build live-long        the 15-minute recording of live updates through stops of instances; only when named
# It needs Docker, Node 26, the .NET SDK of global.json and the Paqvilo CLI and image (docs/guides/paqvilo.md).
# eng/README.md names the other tools. Logs are in artifacts/checks, packages in artifacts/packages and artifacts/signed.
set -uo pipefail
# Keep one physical path for NuGet, even when the checkout is under a link such as /tmp on macOS.
cd -P "$(dirname "$0")/.." || exit 1
strict=; only=
for argument in "$@"; do
  case $argument in --release) strict=--strict;; -*) echo "Unknown option $argument"; exit 2;; *) only="$only $argument";; esac
done

# The logs of the steps are apart from the result of the last one, which searches them.
D=$PWD/artifacts/checks; L=$D/logs; rm -rf "$D"; mkdir -p "$L"; failed=$D/failed
X=$L; exe=
case $(uname -s) in MINGW*|MSYS*|CYGWIN*) X=$(cygpath -m "$L"); exe=.exe;; esac
# No test is skipped in a run that counts. Git Bash must not rewrite the paths that the steps give to Docker.
export PORTAQOR_TESTS_NO_SKIP=1 MSYS_NO_PATHCONV=1
N=Portaqor.IntegrationTests

wanted() { [ -z "$only" ] || [[ " $only " == *" $1 "* ]]; }
step() { n=$1; shift; wanted "$n" || return 0
  s=$SECONDS; if "$@" > "$L/$n.log" 2>&1; then r=ok; else r=FAILED; echo "$n" >> "$failed"; fi
  echo "$r $n $((SECONDS-s))s $(grep -aE 'Total:|^. (pass|fail) [0-9]|^ +[0-9]+ (passed|failed)|Warn(ing)?\(s\)|Error\(s\)|^[a-z]+: (passed|failed)' "$L/$n.log" | tr -s ' ' | tr '\n' ' ')"; }
tests() { n=$1; shift; PORTAQOR_TESTS_NAME=c-$n step "$n" "$@" -maxThreads 4 -xml "$X/$n.xml"; }
release() { dotnet run --project eng/Release -c Release -- "$@" $strict; }
program() { echo "tests/$1/bin/Release/net11.0/$1$exe"; }
client() { (cd src/client && npm run "$1"); }
# The website, from the documentation: every link leads somewhere, every page has its place, nothing is loaded from elsewhere. site/README.md.
site() { (cd site && npm ci --ignore-scripts --prefer-offline --no-audit --no-fund && npm test && npm run build); }
# Exercise the exact static output with the browser client's Chromium image, without network access.
site_browser() {
  local version args=()
  version=$(node -p "require('./src/client/package.json').devDependencies['@playwright/test']") || return 1
  if [ -n "${PORTAQOR_TESTS_AXE:-}" ]; then
    args=(-v "$PORTAQOR_TESTS_AXE:/axe:ro" -e PORTAQOR_TESTS_AXE=/axe)
  elif [ -n "$strict" ]; then
    echo "Set PORTAQOR_TESTS_AXE for the release accessibility checks."
    return 1
  fi
  # The Bash of macOS counts an empty array as an unset variable.
  docker run --rm --init --network none --shm-size=1g -w /project \
    -v "$PWD/site:/project/site:ro" -v "$PWD/tests/browser:/project/tests/browser:ro" \
    -v "$PWD/src/client:/project/src/client:ro" -v "$PWD/artifacts/site:/project/artifacts/site:ro" \
    ${args[@]+"${args[@]}"} "mcr.microsoft.com/playwright:v$version-noble" node site/browser.mjs
}
prepare() { (cd src/client && npm ci --ignore-scripts --prefer-offline && npm run build &&
  node scripts/cdn.mjs --check && npm run pack:check); }
# CI makes a restore that differs from the lock files an error.
build() { CI=true dotnet build Portaqor.slnx -c Release -m:8 --nologo; }
# The solution builds the plug-in DLL. Build the same sources with the test entry point in a separate folder.
plugin() {
  local program=samples/DataversePlugin/bin/Release/tests/net462/DataversePlugin.Tests.exe
  CI=true dotnet build samples/DataversePlugin -c Release -p:PluginTests=true --nologo || return 1
  if [ -n "$exe" ]; then "$program"; else mono "$program"; fi || return 1
  pwsh -NoLogo -NoProfile -File samples/DataversePlugin/setup/Test-SubmitReview.ps1
}
adapters() {
  local area
  for area in model-driven server-logic canvas; do
    echo "Testing $area"
    # Node can succeed with no matches and counts an empty test file as a passing test named after the file.
    node --test --test-reporter=tap "samples/power-platform/$area/*.test.mjs" | awk '
      { print }
      /^ok [0-9]+ - .*\.test\.mjs$/ { empty++ }
      /^# pass / { ran = ($3 > empty) }
      END { if (!ran) { print "No sample test ran"; exit 1 } }' || return 1
  done
}
# A file that only adds to another names in its first lines how the two are used: docker compose -f first.yml -f second.yml. It is checked
# that way, in a copy where each settings file that is made from an example exists and is empty.
compose() { local copy file line name args other count=0
  copy=$(mktemp -d) && cp -r deploy samples "$copy" || return 1
  if [ -n "$exe" ]; then copy=$(cygpath -m "$copy"); fi
  find "$copy" -name '*.env.example' -exec sh -c ': > "${1%.example}"' _ {} \;
  for file in "$copy"/deploy/compose*.y*ml "$copy"/samples/environment/compose*.y*ml; do
    [ -f "$file" ] || continue
    name=$(basename "$file"); args=()
    line=$(head -20 "$file" | grep -E -- "docker compose .*-f ${name//./\\.}( |$)" | grep -vw build | head -1)
    while IFS= read -r other; do args+=(-f "$(dirname "$file")/$other"); done < <(grep -oE -- '-f [^ ]+' <<< "$line" | cut -d' ' -f2)
    [ ${#args[@]} -gt 0 ] || args=(-f "$file")
    if ! POSTGRES_PASSWORD=check PORTAQOR_SERVICE_PASSWORD=check-service PORTAQOR_IMAGE=portaqor-host docker compose "${args[@]}" config --quiet; then echo "$name is not valid"; rm -rf "$copy"; return 1; fi
    echo "$name is valid"; count=$((count+1))
  done
  rm -rf "$copy"
  [ $count -gt 0 ]; }
# Install and run the locked CLI with the npm bundled with each Node version, independent of any local installation.
paqvilo() { local folder=$PWD/eng image result=0
  node --test samples/environment/tools.test.mjs deploy/rehearsal/certificate.test.mjs || return 1
  if [ -n "$exe" ]; then folder=$(cygpath -m "$folder"); fi
  for image in node:26.13.1-slim node:26-slim; do
    echo "$image: bash eng/install-paqvilo.sh"
    docker run --rm -v "$folder:/test/eng:ro" -w /test "$image" bash eng/install-paqvilo.sh || result=1
  done
  return $result; }

step client-build prepare
step build build
# A named deployment run needs the same verified release as a full run.
if wanted deploy && ! wanted baseline; then only="$only baseline"; fi
step baseline bash eng/install-baseline.sh
if [ -e "$failed" ]; then echo "Stopped: see $D"; exit 1; fi

step licences release licences
step vulnerabilities release vulnerabilities
step private release private
step bicep release bicep
step azure-smoke node --test deploy/azure/smoke.test.mjs
step azure-metrics bash tests/Portaqor.Performance/azure/collect.test.sh
step dataverse-plugin plugin
step power-platform adapters
step compose compose
step site site
step site-browser site_browser
step paqvilo paqvilo

# The Compose tests build images. They restore from this folder, so that nothing is downloaded from nuget.org a second time.
locked=$(mktemp -d); if [ -n "$exe" ]; then locked=$(cygpath -m "$locked"); fi
if { wanted deploy || wanted pages || wanted pages-slow; } &&
    dotnet run --project eng/Release -c Release -- locked-packages "$locked" > "$L/locked-packages.log" 2>&1; then export PORTAQOR_PACKAGES=$locked; fi

# Docker Desktop sometimes stands still for up to a minute, and then tests with short limits fail. This says when, so that nobody looks for a fault in the product.
watch="pq-checks-watch-$$"; watcher=
stop_watch() { [ -n "$watcher" ] || return 0; touch "$L/done"; wait "$watcher"; docker rm --force "$watch" > /dev/null 2>&1; watcher=; }
finish() { stop_watch; rm -rf "$locked"; }
trap finish EXIT
# A named build or unit test should not wait for a diagnostic image to download.
if { [ -z "$only" ] || docker image inspect nginx:1.29 > /dev/null 2>&1; } &&
    docker run -d --rm --name "$watch" -p 127.0.0.1::80 nginx:1.29 > /dev/null; then
  port=$(docker port "$watch" 80 | head -1 | sed 's/.*://')
  stalls() { while [ ! -e "$L/done" ]; do a=$SECONDS; curl -s -o /dev/null --max-time 120 "http://127.0.0.1:$port/"; b=$((SECONDS-a)); [ $b -ge 5 ] && echo "$(date +%T) Docker stood still for $b s"; sleep 1; done; }
  stalls > "$L/stalls.txt" & watcher=$!
fi

I=$(program $N); R=$(program Portaqor.Tests); K=$(program Portaqor.TestKit.Tests)
rest=(); for m in EndToEnd Sigil Threshold Tether Vestige Traverse Storage Echo Files Logs Deployment Admin SampleConsumer Outages Solution Guides; do rest+=(-namespace- "$N.$m"); done

# Long recordings run only when they are named, each alone. The normal tests have a short form of each.
named() { [[ " $only " == *" $1 "* ]]; }
if named outages-long; then tests outages-long "$I" -namespace $N.Outages -explicit on; fi
if named live-long; then PORTAQOR_TESTS_LIVE_MINUTES=15 tests live-long "$I" -method '*.No_accepted_message_is_missing_while_instances_are_stopped_at_random'; fi

# A part that runs beside others needs up to 4 GB: Mirage with its portals, containers and browsers. On a computer of less than 24 GB, such as the
# build server with 16 GB, two run at a time, or the system kills Mirage in the middle of a test. turn waits for a free place.
most=100
if [ -r /proc/meminfo ] && [ "$(awk '/^MemTotal/ {print int($2 / 1048576)}' /proc/meminfo)" -lt 24 ]; then most=2; fi
# Docker Desktop has its own memory limit, often much smaller than the Mac's RAM.
if [ "$(uname -s)" = Darwin ]; then most=2; fi
turn() {
  while [ "$(jobs -rp | grep -vcx "${watcher:-none}")" -ge "$most" ]; do
    # The Bash shipped with macOS predates wait -n.
    if (( BASH_VERSINFO[0] > 4 || (BASH_VERSINFO[0] == 4 && BASH_VERSINFO[1] >= 3) )); then wait -n; else sleep 1; fi
  done
}
# Where the places are few, what runs beside a wave ends before the wave starts.
apart() { [ $most -gt 2 ] || for p in $(jobs -p); do [ "$p" = "$watcher" ] || wait "$p"; done; }

# The Compose tests and the browser tests of the sample pages start whole systems of containers. They wait mostly and need few client ports
# of this machine, so they run beside the waves. The tests of the pages that take minutes have a system of their own.
slow='used for minutes|signing out in another tab|were stopped and started again'
if [ -z "$only" ]; then echo "-- compose and pages, beside the waves"; fi
turn; tests deploy "$I" -namespace $N.Deployment &
if [ -d tests/browser ]; then
  turn; step pages-slow node tests/browser/run.mjs --project=chromium --grep "$slow" &
  turn; PORTAQOR_TESTS_FIRST_PORTS=93 step pages node tests/browser/run.mjs --grep-invert "$slow" &
fi

# Two waves: with all parts at once Windows runs out of client ports. Each is a shell of its own, so that it waits for its parts only.
apart
if [ -z "$only" ]; then echo "-- tests, wave 1"; fi
(
  turn; tests unit "$R" & turn; tests kit "$K" & turn; step client-unit client test &
  turn; tests flows "$I" -namespace $N.EndToEnd -namespace $N.Sigil & turn; tests echo "$I" -namespace $N.Echo &
  turn; tests threshold "$I" -namespace $N.Threshold & turn; tests tether "$I" -namespace $N.Tether -namespace $N.Vestige &
  turn; tests rest "$I" "${rest[@]}" -class- $N.Rift.HookProcessTests &
  # A test project that this file does not name yet runs here too.
  for project in tests/*/*.csproj; do
    name=$(basename "$project" .csproj)
    case $name in Portaqor.Tests|Portaqor.TestKit.Tests|"$N") continue;; esac
    if grep -q 'Include="xunit.v3"' "$project"; then turn; tests "$name" "$(program "$name")" & fi
  done
  wait
)
# The release steps need few client ports, so they run beside the second wave. Each uses what the one before has made.
if [ -z "$only" ]; then echo "-- tests, wave 2, and release"; fi
turn; ( step packages release packages; step sign release sign; step image release image ) &
apart
(
  # On Windows these groups can exhaust the TCP port range even with ample RAM.
  # Keep the same tests and timeouts, with at most three groups opening connections at once.
  if [ -n "$exe" ] && [ "$most" -gt 3 ]; then most=3; fi
  # Each part keeps its PostgreSQL databases on one disposable Docker volume until that part ends.
  turn; tests staff "$I" -namespace $N.Admin -namespace $N.SampleConsumer -namespace $N.Outages -namespace $N.Solution -namespace $N.Guides &
  turn; tests jobs "$I" -namespace $N.Traverse -namespace $N.Storage & turn; tests files "$I" -namespace $N.Files -namespace $N.Logs &
  turn; tests hooks "$I" -class $N.Rift.HookProcessTests & turn; step browser client test:browser &
  wait
)
for p in $(jobs -p); do [ "$p" = "$watcher" ] || wait "$p"; done

stop_watch
# The last step: nothing that the run wrote holds a token, a secret or a name of an invented person.
L=$D step leaks dotnet run tests/Portaqor.TestKit/Tools/leaks.cs -- "$X"

if [ -s "$L/stalls.txt" ]; then cat "$L/stalls.txt"; fi
shopt -s nullglob; logs=("$L"/*.log "$D"/*.log)
if [ ${#logs[@]} -gt 0 ]; then grep -hE '\[FAIL\]|\[SKIP\]|^PROBLEM |^NOT CHECKED ' "${logs[@]}"; fi
if [ -e "$failed" ]; then echo "FAILED: $(tr '\n' ' ' < "$failed") - the logs are in $D"; exit 1; fi
if [ ${#logs[@]} -gt 0 ] && grep -qh '^NOT CHECKED ' "${logs[@]}"; then
  if [ -n "$strict" ]; then echo "FAILED: a release needs every check, see the lines above"; exit 1; fi
  echo "GREEN, but not everything was checked, see the lines above"
else echo "ALL GREEN"; fi
