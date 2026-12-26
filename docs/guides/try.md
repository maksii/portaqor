# Try it locally

Run the sample portal of an invented service desk on your computer, without a Microsoft account or Azure. The portals and
Dataverse are simulated by [Paqvilo Mirage](paqvilo.md).

You need [Docker](https://docs.docker.com/get-started/get-docker/) with Compose, Git and a POSIX shell (on Windows Git Bash).

## Start

```bash
git clone https://github.com/maksii/portaqor && cd portaqor

# Paqvilo Mirage, built once
git clone -c core.longpaths=true --branch 1.0.0 https://github.com/maksii/paqvilo .portaqor/paqvilo
git -C .portaqor/paqvilo checkout be508dcc931b23d096f02c769551ca4c693170f4
docker build -t pq-paqvilo:1.0.0-local --build-arg VARIANT=slim .portaqor/paqvilo

docker compose -f deploy/compose.yml up -d --wait
```

## Look around

| Open | What you see |
| --- | --- |
| `http://127.0.0.1:8101/cases`, sign in as `ada` | A case list with live updates, a dialog with a form, files and comments |
| `http://127.0.0.1:8101/orders` | An import with live progress. `bram` approves it |
| `http://127.0.0.1:8101/status` | A public page |
| `http://127.0.0.1:8100/admin` | The staff page. Accept the browser's certificate warning at sign-in |
| `http://127.0.0.1:8188` | Traces, metrics and logs |

Use `127.0.0.1`, not `localhost`. Open the staff page in Chrome, Edge or Firefox: the sign-in fails in WebKit over plain
`http`. The [sample people](paqvilo.md#people) say who may do what.

To remove everything: `docker compose -f deploy/compose.yml down -v`.

Next: [Build your first service](tutorial.md), [Set it up from zero](installation.md) or
[run it in containers](../../deploy/README.md).
