# Backup and restore

Back up the PostgreSQL database, and restore it without running finished work again. Settings, certificates and secrets are
not in the database: keep them in your vault.

## Back up

Use the backups of your PostgreSQL service, with point-in-time recovery when you can. For a dump:

```bash
pg_dump --no-unlogged-table-data -Fc -f portaqor.dump <database>
```

The option keeps temporary files out of the dump. A disk snapshot can hold them. Protect backups like the database: they
hold contact IDs, job inputs and Data Protection keys.

## Restore

1. Stop all instances and note the time with its time zone.
2. Restore with your service's point-in-time restore. From a dump, restore into a new, empty database. On a new server,
   first create the owner role and the service role. Then, as a superuser:

   ```bash
   createdb <database>
   pg_restore -d <database> --exit-on-error portaqor.dump
   ```

3. With the role that owns the schema, run `upgrade --service-role portaqor_service`.
4. Start all instances with `Portaqor__Paused=true`. Pages work, and no job, schedule or outgoing webhook runs.

## After a restore

Without this step, work that had already finished runs again.

```bash
<your host> work list
<your host> work discard --site <site> --type <job type> --before <time of step 1>
<your host> work release --site <site> --type <job type>
```

Discard what must not happen again, such as orders that were already sent. Give the time as `2026-05-01T14:30:00Z`; without
an offset it is UTC. Release what may run now. Then remove `Paused` and restart: every unfinished job that you did not
discard runs.

Data after the backup point is gone. Ask senders to send their events again, or let a
[catch-up](integrations.md#catch-up) find changes in Dataverse. Jobs with temporary files ask for a new upload.
