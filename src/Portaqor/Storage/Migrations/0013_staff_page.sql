-- What the staff page shows and asks since 1.1.2. Every column has a default, so instances of the version before keep working.
ALTER TABLE portaqor.staff_session ADD COLUMN seen_at timestamptz NOT NULL DEFAULT now();
COMMENT ON COLUMN portaqor.staff_session.seen_at IS 'Last action of the person, to the minute. The refresh of an open overview is none.';

ALTER TABLE portaqor.instance ADD COLUMN host_version text, ADD COLUMN activity jsonb NOT NULL DEFAULT '{}';
COMMENT ON COLUMN portaqor.instance.host_version IS 'Informational version of the host that uses Portaqor.';
COMMENT ON COLUMN portaqor.instance.activity IS 'Streams and requests of the last minutes by site, for the overview of every instance. Counts only.';

ALTER TABLE portaqor.audit_entry ADD COLUMN is_start boolean NOT NULL DEFAULT false;
COMMENT ON COLUMN portaqor.audit_entry.is_start IS 'The entry says whether a job was accepted. How it ended is another entry with the same operation.';
