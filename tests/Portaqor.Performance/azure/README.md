# The lab on Azure

Run the scenarios of the [performance lab](../README.md) on Azure Container Apps. The run creates seven apps with 2 cores and 4 GB, a runner job with
4 cores and 8 GB and a PostgreSQL flexible server with 2 vCores, and deletes them afterwards. Put these into the Azure price calculator; logs can be
the largest part of the bill.

You need a Container Apps environment in a virtual network, a registry, an identity that pulls from it, and a subnet and private DNS zone for the
database. [deploy/azure](../../../deploy/azure/README.md) creates them.

```bash
bash tests/Portaqor.Performance/azure/build.sh <registry name>    # builds and pushes the image, prints its name
bash tests/Portaqor.Performance/azure/run.sh <group> <registry name> <pull identity> <environment> <subnet id> <zone id> <image>
```

The default runs take about 75 minutes. Each result is saved to a file. `PERF_RUNS` chooses other runs, separated by `;`, `PERF_CLIENTS` the
number of load generators, and `KEEP=1` keeps the resources.

To accept a result, run `dotnet run --project tests/Portaqor.Performance -c Release -- accept <result.json>`; it goes to `accepted/` in this folder.

`endurance` and `platform-save` do not run on Azure. With `overload`, use `callers=10000` at most.
