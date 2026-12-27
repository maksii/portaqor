# The lab on Azure

Run the scenarios of the [performance lab](../README.md) on Azure Container Apps. By default the run creates seven apps with 2 cores and 4 GB, a runner job with
4 cores and 8 GB and a PostgreSQL flexible server with 2 vCores, and deletes them afterwards. Put these into the Azure price calculator; logs can be
the largest part of the bill.

You need a Container Apps environment in a virtual network with Log Analytics, a pull identity in the same resource group,
and a subnet and private DNS zone for the database. [The infrastructure template](../../../deploy/azure/infrastructure.bicep)
creates these resources. With `name = 'portaqor'`, pass `portaqor-host` as the pull identity and `portaqor-environment`
as the environment. Supply your own registry and grant the identity access to pull images from it.

```bash
bash tests/Portaqor.Performance/azure/build.sh <registry name>    # builds and pushes the image, prints its name
bash tests/Portaqor.Performance/azure/run.sh <group> <registry name> <pull identity> <environment> <subnet id> <zone id> <image>
```

The default runs take about 75 minutes. Each result is saved to a file. `PERF_RUNS` chooses other runs, separated by `;`, `PERF_CLIENTS` the
number of load generators, and `KEEP=1` keeps the resources.

Run `dotnet run --project tests/Portaqor.Performance -c Release -- compare <result.json>` locally to compare with
`accepted/<scenario>.json` in this folder. Use `accept` in place of `compare` to replace the accepted result.

`endurance` and `platform-save` do not run on Azure. With `overload`, use `callers=10000` at most.
