# Running Portaqor in containers

Run your host with PostgreSQL 16 or later wherever a .NET container runs.
[Azure](azure/README.md), the [Dataverse solution](dataverse-solution/README.md) and [Power Automate](power-automate/README.md)
have their own pages.

| File | What it starts |
| --- | --- |
| `Dockerfile` | The image of a host, here `samples/Sample.Host`, run without root and without settings or secrets |
| `compose.yml` | The complete system on one machine with a simulated portal and Dataverse |
| `compose.offline.yml` | Added to `compose.yml`: internal networks only |
| `compose.single-host.yml` | One server with TLS that signs in to Dataverse with certificates |
| `compose.single-host.ipv6.yml` | Added to the file above: IPv6 |
| `compose.single-host.mirage.yml` | A rehearsal of the server file against the simulator |
| `compose.dev.yml` | PostgreSQL and a telemetry dashboard for a host that runs on your machine |

## The complete system

Run this in the `deploy` folder. Compose pulls the [Paqvilo Mirage](../docs/guides/paqvilo.md#start) image automatically.

```bash
docker compose up -d --wait
```

- Open `http://127.0.0.1:8101/cases` and sign in as `ada`. `bram` approves her imports at `/orders`.
- The staff page is at `http://127.0.0.1:8100/admin`. Accept the certificate of its sign-in at `https://127.0.0.1:8111`.
  Use Chrome, Edge or Firefox for it. WebKit does not send its cookies over plain `http`.
- Traces, metrics and logs are at `http://127.0.0.1:8188`.
- `docker compose down -v` removes everything.

Running `docker compose up -d --wait` again rebuilds the host and browser client from the checkout.
When Compose replaces the client container, Mirage restarts to load the new script. Restarting Mirage
resets its simulated Dataverse records. The PostgreSQL volume stays in place.

`SAMPLE_PORTS` sets the first two digits of the ports. To build without nuget.org, set `PORTAQOR_PACKAGES` to a NuGet
package folder. The browser client still needs the npm registry once. After building and starting
the system once while connected, run
`docker compose -f compose.yml -f compose.offline.yml up --no-build -d --wait` to reuse the images without a way out
of Docker. This file needs [Docker Engine 28 or later](https://docs.docker.com/engine/release-notes/28/) for an isolated
bridge with no host address.

## One host outside Azure

1. Register two applications in Microsoft Entra, for pages and for jobs, each with its own certificate. Add them as
   application users in Dataverse with the [roles](dataverse-solution/README.md).
2. Put into `certificates/`: `pages.pem` and `jobs.pem` (certificate and private key), `<site>.pem` (public key of the
   portal), and `tls/tls.crt` and `tls/tls.key` of the backend's address. User 1654 must be able to read the folder, and
   whoever else can read it can sign in as your applications.
3. Copy `single-host/settings.env.example` to `single-host/settings.env` and fill it in.
4. Build your host's image. For the sample, from the root: `docker build -f deploy/Dockerfile -t portaqor-host .`. For a
   host of your own, see [Variants](../docs/guides/installation.md#variants).
5. Start it. The `upgrade` service prepares the database first.

```bash
export POSTGRES_PASSWORD=<a long random password>
export PORTAQOR_SERVICE_PASSWORD=<another one>
PORTAQOR_IMAGE=portaqor-host docker compose -f compose.single-host.yml up -d --wait
```

Keep both passwords: they are set when the database is created.

| Variable | Sets |
| --- | --- |
| `PORTAQOR_BIND_PORT`, `PORTAQOR_BIND_ADDRESS` | Where the proxy listens, by default port 443 on every IPv4 address |
| `PORTAQOR_SUBNET`, `PORTAQOR_PROXY_ADDRESS` | The Docker network, when it collides with yours |
| `PORTAQOR_SUBNET_IPV6`, `PORTAQOR_PROXY_ADDRESS_IPV6`, `PORTAQOR_BIND_ADDRESS_IPV6` | The same for IPv6 |

The proxy serves at most 1,000 requests of one address at a time (`proxy/tls.conf.template`). Raise it behind a load
balancer or when many users share an address, and limit connections per address in the host's firewall.

### Limit diagnostic data

For example, add these settings to `single-host/settings.env` to leave network prefixes and error text out of
the request journal and its refusal logs, disable detailed logging and keep database log entries for a day.

```ini
Portaqor__Diagnostics__OmitNetwork=true
Portaqor__Diagnostics__OmitReasons=true
Portaqor__Diagnostics__MaxDetailHours=0
Portaqor__Retention__Logs=1.00:00:00
```

Use the same [settings](../docs/contracts.md#database-limits-and-retention) for each process, including commands.
Check your application and external log stores separately. If you also run the staff page, you can
[limit its actions, exports and visible pages](../docs/guides/operations.md#sessions-reasons-and-the-audit).

### IPv6

Publish no AAAA record unless you add the IPv6 file, on Linux with Docker Engine 27 or later and `ip6tables` on. Without
it, all IPv6 callers can appear as one address.

```bash
PORTAQOR_IMAGE=portaqor-host docker compose -f compose.single-host.yml -f compose.single-host.ipv6.yml up -d --wait
```

### Rehearsal

After `docker compose build`, run the server file against the simulator:

```bash
PORTAQOR_IMAGE=portaqor-sample:local POSTGRES_PASSWORD=rehearsal PORTAQOR_SERVICE_PASSWORD=rehearsal-service docker compose -f compose.single-host.yml -f compose.single-host.mirage.yml up -d --wait
```

## Another proxy or orchestrator

- Name the proxy in `Portaqor:Proxy`, and let it set `X-Forwarded-For`.
- Speak HTTP/2 to browsers, and do not buffer streams. Allow long streams and uploads.
- Set no body limit below your largest file. In nginx: `client_max_body_size 0;` and `proxy_request_buffering off;`.
- Let it buffer little of an answer. In nginx: `proxy_max_temp_file_size 0;`.
- Keep query strings out of its logs.
- Check `/health/live` for restarts and `/health/ready` for traffic. Where a proxy waits for the container, as in Compose, check
  `/health/started`.
- With a connection pooler, set `Portaqor:Database:DirectConnectionString`.
