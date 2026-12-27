#!/usr/bin/env bash
# Processor use of each measured window of a run, from the metrics of Azure: bash collect.sh <group> <log file of run.sh>
# The metrics have one value a minute and can be about a minute late, so a window is widened to whole minutes and one more. Cores of the apps, percent of the database server.
set -euo pipefail
export MSYS_NO_PATHCONV=1
group=$1 log=$2
sub=$(az account show --query id -o tsv | tr -d '\r')
base=/subscriptions/$sub/resourceGroups/$group/providers
server=$(az resource list -g "$group" --query "[?starts_with(name, 'portaqor-perf-db-')].name" -o tsv | tr -d '\r')

value() { # resource, metric, start, end
  az monitor metrics list --resource "$1" --metric "$2" --start-time "$3" --end-time "$4" --interval PT1M --aggregation Average Maximum \
    --query "value[0].timeseries[0].data[].[average, maximum]" -o tsv 2>/dev/null </dev/null | tr -d '\r' |
    awk -v scale="$5" '$1 != "None" && $1 != "" { s += $1; n++; if ($2 > m) m = $2 } END { if (n) printf "%.2f\t%.2f", s / n / scale, m / scale; else printf "-\t-" }'
}

printf 'scenario\tfrom\tto\twhat\taverage\tmost\n'
# Each line of a window names its scenario: the lines of a log can arrive in another order than they were written.
grep -oE 'WINDOW [a-z0-9-]+ [0-9TZ:-]+ [0-9TZ:-]+' "$log" | sort -k3 -u | while read -r _ scenario second third; do
  from=${second%:*}:00Z
  if [[ $OSTYPE == darwin* ]]; then
    to=$(date -j -u -v+2M -f '%Y-%m-%dT%H:%M:%SZ' "$third" +%Y-%m-%dT%H:%M:00Z)
  else
    to=$(date -u -d "@$(($(date -u -d "$third" +%s) + 120))" +%Y-%m-%dT%H:%M:00Z)
  fi
  for app in host-1 host-2 host-3 dv $(az resource list -g "$group" --query "[?starts_with(name, 'portaqor-perf-client-')].name" -o tsv | tr -d '\r' | sed 's/^portaqor-perf-//'); do
    printf '%s\t%s\t%s\t%s cores\t%s\n' "$scenario" "$second" "$third" "$app" "$(value "$base/Microsoft.App/containerApps/portaqor-perf-$app" UsageNanoCores "$from" "$to" 1000000000)"
  done
  printf '%s\t%s\t%s\trunner cores\t%s\n' "$scenario" "$second" "$third" "$(value "$base/Microsoft.App/jobs/portaqor-perf-runner" UsageNanoCores "$from" "$to" 1000000000)"
  printf '%s\t%s\t%s\tdatabase %%\t%s\n' "$scenario" "$second" "$third" "$(value "$base/Microsoft.DBforPostgreSQL/flexibleServers/$server" cpu_percent "$from" "$to" 1)"
done
