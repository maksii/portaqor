# Offline Power Pages and Dataverse

Four simulated portals and two Dataverse organizations for developing and testing Portaqor without a Microsoft account.
[Paqvilo Mirage](https://github.com/maksii/paqvilo) 1.0.0, a separate AGPL program, does the simulation. Everything in the
data is invented.

[Local testing with Paqvilo](../../docs/guides/paqvilo.md) says how to get, start and use it.

| File | Content |
| --- | --- |
| `compose.mirage.yml`, `compose.offline.yml` | The environment in Docker, and a network without a way out |
| `tools.mjs` | Commands for tests: tokens, rows, role changes, webhooks, limits, reset |
| `check.mjs` | Checks that the running environment does what it should |
| `mirage/model.mjs` | People, roles, permissions, tables and rows. Start here |
| `mirage/sources.mjs`, `mirage/pack.mjs` | Turn the model into portal exports, a Solution and data |
| `mirage/plugins.mjs` | The plug-in of the sample |
| `mirage/start.mjs`, `mirage/environment.mjs`, `mirage/baseline.mjs` | Start; ports, addresses and ids; reset |
| `pages/` | The portal pages and their scripts |
