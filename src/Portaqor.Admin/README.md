# Portaqor.Admin

Add a staff dashboard to an existing [Portaqor](https://www.nuget.org/packages/Portaqor) host.
Trace a request by its reference number, inspect the job timeline, review audit events and check
service health and queue delays across all instances.

## Install

In your .NET 11 web project, install the same version as the core package. Admin requires that exact version.

```bash
dotnet add package Portaqor.Admin
```

## Enable the dashboard

Import `Portaqor.Admin` and add `p.AddAdmin();` inside the existing `builder.AddPortaqor(p => { ... })`
registration. The host's `app.MapPortaqor();` maps the staff page at `/admin`.

Before starting the host, [configure Microsoft Entra sign-in and the staff roles](../../docs/guides/installation.md).
The `Portaqor:Admin` settings are required. Sign in at `/admin` with a **Portaqor Viewer** account to
inspect a request or a **Portaqor Admin** account to retry a job.

[Dashboard guide](../../docs/guides/operations.md#the-staff-page) · [Upgrades](../../docs/guides/upgrade.md) ·
[Report an issue](https://github.com/maksii/portaqor/issues) · [MIT license](../../LICENSE)
