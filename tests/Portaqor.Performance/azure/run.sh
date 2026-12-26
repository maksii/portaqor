#!/usr/bin/env bash
# One measurement on Azure: deploy the lab, run it, save the results, delete it. About an hour; README.md has the cost.
#   bash run.sh <group> <registry name> <pull identity> <environment> <database subnet id> <database DNS zone id> <image> [results folder]
# It needs az, signed in. The password of the database exists only for this run.
set -euo pipefail
export MSYS_NO_PATHCONV=1
group=$1 registry=$2 pull=$3 environment=$4 subnet=$5 zone=$6 image=$7 out=${8:-artifacts/performance/azure}
prefix=portaqor-perf-
here=$(cd "$(dirname "$0")" && pwd)
command -v cygpath > /dev/null && here=$(cygpath -m "$here")
mkdir -p "$out"
# az takes "@/c/..." of Git Bash for the text itself and not for a file.
command -v cygpath > /dev/null && out=$(cygpath -m "$out")

# Short windows, one after the other, so that no run disturbs another. The size of the database over an hour is not part of it.
runs=${PERF_RUNS:-"calls duration=5m; throughput duration=5m; streams-5000; streams-contacts idle=3m; streams-15000; jobstart; jobstart-nolisten; jobrate duration=10m sample=1m"}

delete() {
  for app in dv host-1 host-2 host-3 $(az resource list -g "$group" --query "[?starts_with(name, '${prefix}client-')].name" -o tsv | tr -d '\r' | sed "s/^$prefix//"); do az containerapp delete -g "$group" -n "$prefix$app" --yes -o none || echo "DELETE FAILED: $prefix$app"; done
  az containerapp job delete -g "$group" -n "${prefix}runner" --yes -o none || echo "DELETE FAILED: ${prefix}runner"
  [ -z "${server:-}" ] || az postgres flexible-server delete -g "$group" -n "$server" --yes -o none || echo "DELETE FAILED: $server"
  az identity delete -g "$group" -n "${prefix}runner" -o none || echo "DELETE FAILED: ${prefix}runner identity"
  az resource list -g "$group" --query "[?starts_with(name, '$prefix')].name" -o tsv
}
# KEEP=1 leaves everything for another run, as during a trial: delete it with "bash run.sh ..." without KEEP, or by hand.
[ -n "${KEEP:-}" ] || trap delete EXIT

server=$(az resource list -g "$group" --query "[?starts_with(name, '${prefix}db-')].name" -o tsv | tr -d '\r')
password="Pq1-$(openssl rand -hex 24)"
# The environment says where everything is made: a resource group may be in another region.
location=$(az containerapp env show -g "$group" -n "$environment" --query location -o tsv | tr -d '\r ' | tr '[:upper:]' '[:lower:]')
server=$(az deployment group create -g "$group" -n portaqor-perf -f "$here/lab.bicep" --query properties.outputs.databaseServer.value -o tsv \
  -p location="$location" environmentName="$environment" registryName="$registry" pullIdentityName="$pull" databaseSubnetId="$subnet" databaseZoneId="$zone" \
  image="$image" commit="${image##*:}" runs="$runs" clients="${PERF_CLIENTS:-3}" sample="${PERF_SAMPLE:-false}" databasePassword="$password" | tr -d '\r')
az postgres flexible-server restart -g "$group" -n "$server" -o none

execution=$(az containerapp job start -g "$group" -n "${prefix}runner" --query name -o tsv | tr -d '\r')
echo "Running $execution"
while :; do
  sleep 60
  status=$(az containerapp job execution show -g "$group" -n "${prefix}runner" --job-execution-name "$execution" --query properties.status -o tsv | tr -d '\r')
  echo "$(date +%T) $status"
  case $status in Running|Processing|Unknown) ;; *) break ;; esac
done

# The log arrives in Log Analytics some minutes later, and it must be read before anything is deleted only because of the check below.
workspace=$(az containerapp env show -g "$group" -n "$environment" --query properties.appLogsConfiguration.logAnalyticsConfiguration.customerId -o tsv | tr -d '\r')
sleep 300
printf '{"query":"ContainerAppConsoleLogs_CL | where ContainerGroupName_s startswith '\''%s'\'' | order by TimeGenerated asc | project TimeGenerated, Log_s"}' "$execution" > "$out/query.json"
az rest --method post --resource https://api.loganalytics.io --url "https://api.loganalytics.io/v1/workspaces/$workspace/query" \
  --body "@$out/query.json" --headers Content-Type=application/json -o json > "$out/$execution.json"
rm "$out/query.json"
echo "$status; the log is in $out/$execution.json"
# Each result in a file of its own, in the order of the runs, for "accept".
mkdir -p "$out/$execution"
n=0
while IFS= read -r line; do
  n=$((n + 1))
  scenario=$(printf '%s' "$line" | sed 's/^{"scenario":"\([a-z0-9-]*\)".*/\1/')
  printf '%s\n' "$line" > "$out/$execution/$(printf '%02d' "$n")-$scenario.json"
done < <(az rest --method post --resource https://api.loganalytics.io --url "https://api.loganalytics.io/v1/workspaces/$workspace/query" \
  --body "{\"query\":\"ContainerAppConsoleLogs_CL | where ContainerGroupName_s startswith '$execution' and Log_s startswith 'RESULT ' | order by TimeGenerated asc | project substring(Log_s, 7)\"}" \
  --headers Content-Type=application/json --query "tables[0].rows[].[@][][]" -o tsv | tr -d '\r')
echo "$n results are in $out/$execution/"
bash "$here/collect.sh" "$group" "$out/$execution.json" | tee "$out/$execution.cpu.txt"
