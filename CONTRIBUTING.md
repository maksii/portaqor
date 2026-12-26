# Contributing

Open an issue before a large change. Portaqor holds reusable backend infrastructure for Power Pages; business rules, queries, mappings and UI
belong to the applications that use it.

## Build and test

You need the .NET SDK of `global.json`, Node.js 26.13.1 or later in the 26.x line, Docker and Git.

On macOS, follow the [Mac setup](eng/README.md#macos) for the full checks. For a first build and the client unit tests
you can run `/bin/bash eng/check.sh client-build build client-unit` without Docker.

```bash
bash eng/check.sh
```

[eng/README.md](eng/README.md) lists the other tools and the single steps. [AGENTS.md](AGENTS.md) shows the layout.

## Pull requests

- Keep the change small. Add a package only when you need it, and only under a permissive licence.
- Add a test that fails without your fix.
- Build without warnings, and keep every test and analyzer as strict as it is.
- Update [the reference](docs/contracts.md) and the guides with the code; the tests compile and run their examples.
- Use [conventional commit](https://www.conventionalcommits.org) messages.
- Use invented data: no secrets and no names of real tenants, sites or people.
- Copy no code or data from Paqvilo, which is under AGPLv3.

Your contribution is under the [MIT license](LICENSE). Report vulnerabilities as [SECURITY.md](SECURITY.md) says.
