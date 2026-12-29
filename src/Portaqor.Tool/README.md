# Portaqor.Tool

Run an application built on [Portaqor](https://www.nuget.org/packages/Portaqor) on your computer with one command. It starts a
temporary PostgreSQL, creates the schema, reads the public key of the simulated portal and starts your application with these
settings. Everything ends together. It is for development only.

## Install

```bash
dotnet new tool-manifest
dotnet tool install Portaqor.Tool
```

## Run

Name the addresses of your simulator, for example [Paqvilo](../../docs/guides/paqvilo.md).

```bash
dotnet portaqor dev --project src/ServiceDesk --portal http://127.0.0.1:8101 --dataverse http://127.0.0.1:8110
```

You need the .NET 11 SDK, and PostgreSQL 16 or later or Docker.

[Guide](../../docs/guides/paqvilo.md#start-everything-with-one-command) · [Report an issue](https://github.com/maksii/portaqor/issues) ·
[MIT license](../../LICENSE)
