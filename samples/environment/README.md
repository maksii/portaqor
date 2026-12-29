# Offline Power Pages and Dataverse

Four simulated portals and two Dataverse organizations for developing and testing Portaqor without a Microsoft account.
[Paqvilo Mirage](https://github.com/maksii/paqvilo) runs as a separate AGPL program with invented data.
Compose pulls the published image. For Node.js, the installer uses `paqvilo@1.0.0` from npm.

[Local testing with Paqvilo](../../docs/guides/paqvilo.md) says how to get, start and use it.

| File | Content |
| --- | --- |
| `compose.mirage.yml`, `compose.offline.yml` | The environment in Docker, and a network without a way out |
| `tools.mjs` | Commands for tests: tokens, rows, role changes, webhooks, limits, reset |
| `check.mjs` | Checks that the running environment does what it should |
| `mirage/model.mjs` | People, roles, permissions, tables and rows. Start here |
| `mirage/sources.mjs`, `mirage/pack.mjs` | Turn the model into portal exports, a Solution and data |
| `mirage/plugins.mjs` | The plug-in of the sample |
| `mirage/start.mjs`, `mirage/environment.mjs`, `mirage/keys.mjs`, `mirage/baseline.mjs` | Startup, generated addresses and IDs, signing keys and reset |
| `tools.test.mjs` | Run `node --test tools.test.mjs` to check the commands and fixtures without starting Mirage |
| `pages/` | The portal pages and their scripts |
