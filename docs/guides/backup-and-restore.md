# Backup and restore

A PostgreSQL restore can bring back work that already finished in Dataverse or another system.
**Start the service paused** and check that work before letting workers run it again.

Keep settings, certificates and secrets in your vault. A database restore cannot recover them.

## Back up

Use your PostgreSQL service's backups and enable point-in-time recovery where available.
For a logical backup, run the following command.

```bash
pg_dump --no-unlogged-table-data -Fc -f portaqor.dump <database>
```

`--no-unlogged-table-data` excludes temporary upload contents. Disk snapshots can still contain them.
Protect backups as carefully as the database. They contain contact IDs, job inputs, retained notifications,
their audiences and receipts, and Data Protection keys.

## Restore

1. Stop all instances and note the time with its time zone.
2. Restore to the chosen point in time with your PostgreSQL service, or load the dump into a new, empty
   database. On a new server, create the owner and service roles first. For a dump, run these commands
   as a superuser.

   ```bash
   createdb <database>
   pg_restore -d <database> --exit-on-error portaqor.dump
   ```

3. With the role that owns the schema, run `upgrade --service-role portaqor_service`.
4. Start every instance with `Portaqor__Paused=true`. Automatic schedules stop. Workers can run only jobs
   that have been released, including outgoing webhook deliveries. Pages still work and can submit new jobs.
   If you need to review [retained notifications](live-updates.md#notify-one-active-tab) first, keep
   page traffic off the restored hosts. `Paused` does not block notification claims.

## After a restore

List unfinished jobs. Compare the groups with the [job history](operations.md#follow-a-job) and the
records in the receiving system. For example, check which orders already shipped.

```bash
<your host> work list
```

**Discard only a group you have checked.** This command cancels every unreleased, unfinished job of
the specified site and type created **before** the cutoff. Use the stop time from step 1, such as
`2026-05-01T14:30:00Z`. A time without an offset is UTC. If only some jobs should run, keep the group
paused until you have reconciled the individual jobs.

```bash
<your host> work discard --site <site> --type <job type> --before <time of step 1>
```

Release a group when all remaining jobs in it may run. This command has **no cutoff**. It includes new
jobs submitted while paused. You cannot use `work discard` on released jobs.

```bash
<your host> work release --site <site> --type <job type>
```

Run `work list` again. Once all remaining work is safe to run, remove `Paused` and restart the instances.
Automatic schedules resume and every remaining unfinished job becomes eligible to run.

PostgreSQL changes since the restore point are lost. Ask senders to resend missing events or use a
[catch-up](integrations.md#catch-up) for Dataverse row changes. Jobs whose temporary files are missing
need fresh uploads.

A restore can also lose notifications sent after the restore point or undo acknowledgements. A
notification that was already handled can become available again. Check the business record before
repeating an action. Reapply [contact erasures](personal-data.md#erase-a-contacts-data) made since
the restore point before reopening access.
