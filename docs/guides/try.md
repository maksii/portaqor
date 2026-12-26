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

## Edit an account case

1. As `ada`, choose **New case**. Under **Share with account**, select **Fernhollow North**. Enter a title and save.
2. In a private window, sign in as `bram` and open the same case. Change the description as `ada` and save.
   The second window shows the change.
3. Try **Delete case** as `bram`. The service refuses. As `ada`, cancel the confirmation once, then confirm.
   The case disappears from both lists. A personal case has different permissions and cannot be deleted here.

See the [operation inputs](../contracts.md#editing-and-deleting-a-case) to use these handlers from your own page.

## Notify other pages

1. Open `http://127.0.0.1:8101/orders` as `ada`. Open the same page in a private window as `bram`.
   Ada sees **Someone else opened this page**. Another tab of Ada's own never triggers the notice for her.
2. Open **Cases** in both windows. Open C-1001 as Ada and type a draft. Open C-1002 as Bram, then close it
   and open C-1001. Only the second visit gives Ada a notice. Her draft stays in place.
3. Close Ada's dialog. Under **Planned maintenance**, set the minutes and click **Send notice**.
   Look for the start time in both windows, even inside Bram's dialog. A fresh tab gets only subsequent announcements.

The [sample backend](../../samples/Sample.Host/Integration/Notifications.cs) chooses a fixed key for Orders and uses the
case ID with a read check for each case. In one transaction, `SendToSelfAsync` sends a private marker to the opening
contact and `SendToOthersAsync` sends an empty notice to other readers. Both messages use the same scope and key, so
they stay in order even while a permission check holds back delivery. The tab ignores notices before its marker.
If a reset arrives first, the tab can ask once for a replacement with `case.opened.marker` or `orders.opened.marker`.
Neither operation announces another visit. If both markers are lost, reopen the case or page to start a new visit.
The notice reports an opening, so it cannot say who is still there.

Only the **Notice Publisher** web role can call `maintenance.announce`. Use `BroadcastAsync` for public information only.
It reaches connected pages on the caller's site, including visitors following a report with its key. The [shared script](../../samples/environment/pages/sample.js)
uses `follow({ messages: true }, …)` for signed-in visitors even when they have no rows or jobs. The 0.9 preview client
requires a topic, so the sample follows a signed-in page scope or reuses a visible case scope with that client.
The [public page](../../samples/environment/pages/sample-status.js) listens for progress and notices on the same subscription
only during the report. A reconnect can replay missed notices. The sample replaces the banner and ignores expired notices.

To run the [browser tests](../../tests/browser/notifications.spec.mjs) from the repository root after building Paqvilo above,
use Node.js 24 or later and the .NET 11 SDK.

```bash
npm ci --prefix src/client
node tests/browser/run.mjs notifications.spec.mjs
```

## Stop the sample

To remove everything: `docker compose -f deploy/compose.yml down -v`.

Next: [Build your first service](tutorial.md), [Set it up from zero](installation.md) or
[run it in containers](../../deploy/README.md).
