# Contributing

Start with [how a request works](docs/architecture.md) and the [repository layout](AGENTS.md).
Portaqor handles the infrastructure shared by Power Pages backends. Keep business rules, queries, mappings and UI in
the application that uses it.

Before a large change, [open an issue](https://github.com/maksii/portaqor/issues/new) and describe the problem you want
to solve. For a suspected vulnerability, follow the [private reporting instructions](SECURITY.md).

## Build and test

Use the [.NET SDK specified in global.json](global.json), Node.js 26.13.1 or later in the 26.x line, Docker with
Compose, Git and OpenSSL. On Windows, run the commands in Git Bash.

From the repository root, build the solution and the browser client and run the client unit tests.

```bash
bash eng/check.sh client-build build client-unit
```

For the full suite, [build the Paqvilo Mirage image](docs/guides/paqvilo.md) and
[install the remaining tools](eng/README.md#what-you-need). Then run the checks from the repository root.

On macOS, follow the [Mac setup](eng/README.md#macos) for the full checks. For a first build and the client unit tests
you can run `/bin/bash eng/check.sh client-build build client-unit` without Docker.

```bash
bash eng/check.sh
```

Each step writes a log to `artifacts/checks/logs`. You can [run individual steps](eng/README.md#steps) while you work.

## Pull requests

- Keep the change focused. Add a dependency only when you need it and its license is permissive.
- For a bug fix, include a test that fails before the fix.
- Build without warnings. Keep existing tests and analyzers at least as strict as they were.
- Update the [reference](docs/contracts.md) and [guides](docs/guides/README.md) with the code. The suite compiles
  and runs their C# examples.
- Use [Conventional Commits](https://www.conventionalcommits.org) for commit messages.
- Use invented data. Keep credentials, exports and identifying details of real people and environments out of the repository.
- Run Paqvilo (AGPLv3) as a separate program. Do not copy its code or data into Portaqor.

Contributions are licensed under the [MIT license](LICENSE).
