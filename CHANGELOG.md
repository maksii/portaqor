# Change log

## [Unreleased]

- Verify portal identity in your own routes. Custom rules can use the result of a portal permission, role or access path check.
- Notify other contacts on the same page or send a public notice to all connected pages of a site.
- Receive unbound Dataverse Custom API calls through webhooks with typed inputs.
- In the sample, send `@version` from `case.read` as `version` when calling `case.tag` or `case.delete`.
  You can also create a case for an account, change just the description and remove a tag.
- Read the due time and skipped runs in a scheduled job, and set how late it may be queued.
- Find a job and its audit by ID. Staff can inspect running jobs and retry failed ones.
- Opt in with `Resubmittable()` to let staff start a fresh job from a completed or failed contact job without a file.
  The new job can repeat earlier changes.

If the sample host already receives Power Automate notes, [prepare the comment key](deploy/power-automate/README.md#the-sample-comment-key)
in Dataverse before starting any new worker.

[Upgrade the database](docs/guides/upgrade.md) before replacing the instances. Migration 0004 indexes job history.
Migration 0005 links each new submission to its source. Enable resubmission and the new notifications after all
instances have been replaced.

## [1.0.0]

The first release.

- Verified portal identity, with pinned public keys per site.
- Permissions for every operation: web roles and table permissions of standard and enhanced sites, access paths, your own rules and limited
  public operations.
- Filtered Dataverse access with paging, bulk writes and throttling.
- Jobs with steps, input, schedules and fair shares, stored in PostgreSQL.
- Live updates to open pages.
- Files as Dataverse notes, and temporary files for jobs.
- Incoming calls, Dataverse webhooks, change tracking, outgoing calls and signed webhooks.
- A staff page, audit, logs, metrics, traces, and export and erasure of a contact's data.
- The browser client `@portaqor/client`.
- A sample backend, container image, Compose and Azure deployments, a Dataverse solution and [guides](docs/guides/README.md).
