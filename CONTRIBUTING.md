# Contributing

Start with [how a request works](docs/architecture.md) and the [repository layout](AGENTS.md).
Portaqor handles the infrastructure shared by Power Pages backends. Keep business rules, queries, mappings and UI in
the application that uses it.

Before a large change, [open an issue](https://github.com/maksii/portaqor/issues/new) and describe the problem you want
to solve. For a suspected vulnerability, follow the [private reporting instructions](SECURITY.md).

## Build and test

Use the [.NET SDK specified in global.json](global.json), Node.js 26.13.1 or later in the 26.x line, Docker with
Compose, Git and OpenSSL. On Windows, run the commands in Git Bash.

Run `bash eng/install-hooks.sh` from the repository root once per clone. This tests and enables
the tracked hooks. It stops if another hooks path is configured. Install the simulator with
`bash eng/install-paqvilo.sh` for the .NET tests.

Use [Conventional Commits](https://www.conventionalcommits.org) for commits and pull request titles.
Start with a lowercase type, optionally add a scope in parentheses and a breaking-change marker,
then a colon, space and short description. For example, `fix(client): reconnect after a timeout`
or `feat(jobs)!: change the retry contract`. Leave a blank line before the body or footer.
The PR title becomes the squash commit subject.

The hooks check staged files for whitespace, private paths and syntax, then validate the commit
message. Push the checked-out commit with a clean tracked tree. The push hook checks the outgoing
diff, tests the hooks and requires [local validation](eng/README.md#before-a-push), including
the database, browser and package tests. Run it before connecting to the remote to avoid keeping
the connection open during a long test run.

```bash
git fetch origin main
bash eng/verify-push.sh
git push
```

The hook can reuse that success once within 15 minutes on the same commit and comparison base.
If the checks fail, fix the problem and rerun them.

From the repository root, build the solution and the browser client and run the client unit tests.

```bash
bash eng/check.sh client-build build client-unit
```

For the full suite, [install the Paqvilo CLI, pull its image and prepare the test tools](eng/README.md#what-you-need).
Then run the checks from the repository root.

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
- Use invented data. Keep credentials, exports and identifying details of real people and environments out of the repository.
- Run Paqvilo (AGPLv3) as a separate program. Do not copy its code or data into Portaqor.

Contributions are licensed under the [MIT license](LICENSE).
