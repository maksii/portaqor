# Try it locally

Run a service desk on your computer. Sign in as two customers and watch a saved change reach another open page.
[Paqvilo Mirage](paqvilo.md) simulates Power Pages and Dataverse.

You need [Docker with Compose](https://docs.docker.com/get-started/get-docker/), Git and Bash (Git Bash on Windows).
Docker builds the .NET service and browser client. You don't need a Microsoft account.

## Start

Build the simulator once, then start the sample. If you've already cloned Portaqor, open the repository and skip the first line.

```bash
git clone https://github.com/maksii/portaqor && cd portaqor

# Build Paqvilo Mirage
git clone -c core.longpaths=true --branch 1.0.0 https://github.com/maksii/paqvilo .portaqor/paqvilo
git -C .portaqor/paqvilo checkout 8f178231149f92b64f9d4d53ec61e74dfda6bc56
docker build -t pq-paqvilo:1.0.0-local --build-arg VARIANT=slim .portaqor/paqvilo

docker compose -f deploy/compose.yml up -d --wait
```

Open [Cases][local-cases] at `http://127.0.0.1:8101/cases` and sign in as `ada`. Look for **C-1001** in the case list.
Use `127.0.0.1` throughout. The portal and backend expect that exact address.

## Look around

| Open | What you see |
| --- | --- |
| [Cases][local-cases] | A case list with live updates, a dialog with a form, files and comments |
| [Orders][local-orders] | An import with live progress. `bram` approves it |
| [Case status][local-status] | A public page |
| [Staff page][local-staff] | Expect a certificate warning at simulator sign-in. Accept it only for this local sample |
| [Telemetry dashboard][local-dashboard] | Traces, metrics and logs |

Open the staff page in Chrome, Edge or Firefox. WebKit sign-in fails over plain HTTP.
See [sample contacts and roles](paqvilo.md#people) for each account's permissions.

## Edit an account case

1. As `ada`, choose **New case**. Under **Share with account**, select **Fernhollow North**. Enter a title and save.
2. In a private window, sign in as `bram` and open the same case. Change the description as `ada` and save.
   The second window shows the change.
3. Try **Delete case** as `bram`. The service refuses. As `ada`, choose **Delete case**, cancel, then try again and confirm.
   The case disappears from both lists. A personal case has different permissions and cannot be deleted here.

See the [operation inputs](../contracts.md#editing-and-deleting-a-case) to use these handlers from your own page.

## Notify other pages

1. Open [Orders][local-orders] as `ada`. Open the same page in a private window as `bram`.
   Ada sees **Someone else opened this page**. Opening another tab as Ada won't trigger that notice.
2. Open **Cases** in both windows. Open C-1001 as Ada and type a draft. Open C-1002 as Bram, then close it
   and open C-1001. Only the second visit gives Ada a notice. Her draft stays in place.
3. Close Ada's dialog. Under **Planned maintenance**, set the minutes and click **Send notice**.
   Look for the start time in both windows, even inside Bram's dialog. A fresh tab gets only subsequent announcements.

The notice tells Ada that someone opened the page. It doesn't tell her who's still there.
See [how the sample sends notices](live-updates.md#page-visits-and-maintenance-notices) for the handlers and browser tests.

## Stop the sample

To stop the containers and keep the volumes, run this from the repository root.

```bash
docker compose -f deploy/compose.yml stop
```

Start them again with `docker compose -f deploy/compose.yml up -d --wait`. To remove the containers **and delete the
sample volumes**, including the PostgreSQL database, use `docker compose -f deploy/compose.yml down -v`.

[Build your own service locally](tutorial.md), [connect a Power Pages site](installation.md) or
[run the backend in containers](../../deploy/README.md).

[local-cases]: http://127.0.0.1:8101/cases
[local-orders]: http://127.0.0.1:8101/orders
[local-status]: http://127.0.0.1:8101/status
[local-staff]: http://127.0.0.1:8100/admin
[local-dashboard]: http://127.0.0.1:8188
