# Working on Portaqor

For people and coding agents who change the code. A local, ignored file, `.portaqor/AGENTS.private.md`, may add rules for your computer.

## Build and test

Run `bash eng/install-hooks.sh` once per clone. Use Conventional Commits for commits and PR
titles, for example `fix(client): close the stream`. Keep the hooks enabled. See [contributing](CONTRIBUTING.md).

```bash
dotnet build Portaqor.slnx -c Release
tests/Portaqor.Tests/bin/Release/net11.0/Portaqor.Tests    # unit tests
cd src/client && npm ci && npm run build && npm test       # browser client
bash eng/check.sh                                          # every check, see eng/README.md
```

## Layout

| Folder | Holds |
| --- | --- |
| `src` | The library, the staff page, the package for tests and the browser client |
| `tests` | Unit, integration, browser and performance tests, and the test kit |
| `samples` | A sample backend and the simulated environment |
| `deploy` | Container image, Compose, Azure and Dataverse files |
| `eng`, `site` | Checks, release and website |
| `docs` | Public documentation |

## Changes

- Read the code and [how it works](docs/architecture.md) first. Change only what the task needs.
- Fix a bug with a test that fails without the fix. Build without warnings and never weaken a test.
- Never commit secrets or names, addresses, IDs or exports of a real environment.
- Run Paqvilo (AGPLv3) as a separate program; copy nothing of it into this MIT repository.
- Ask before a live write or another irreversible action.

## Product boundaries

- Infrastructure only: business rules, queries, mappings and UI belong to the application.
- Runs offline in Docker; no package requires a cloud.
- No generic Dataverse proxy, browser-supplied outbound URL or dynamic code.
- A token proves identity only: every operation, job, subscription and event is authorized, and an unsupported check denies.
- Every stored record carries environment, site and originator.
- Temporary files are deleted.
- No token or secret in a log, database or URL.
