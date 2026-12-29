-- What a type does after each end of its jobs. The database queues that work itself, in the transaction of the end: a job can end in its worker, in a
-- sweep, by a page, by staff or in an instance of the version before, and none of them may forget it.
ALTER TABLE portaqor.job ADD COLUMN ends uuid;
COMMENT ON COLUMN portaqor.job.ends IS 'The job whose end this one works on. Only for the types ended:{job type}.';

ALTER TABLE portaqor.instance ADD COLUMN ended_types text[] NOT NULL DEFAULT '{}';
COMMENT ON COLUMN portaqor.instance.ended_types IS 'Job types that this instance has work for when one of their jobs ends.';

-- The instances that were seen last decide, also while none runs: staff can cancel a job from the command line then.
CREATE FUNCTION portaqor.queue_job_end() RETURNS trigger
    LANGUAGE plpgsql VOLATILE
AS $$
BEGIN
    IF EXISTS (
        SELECT 1 FROM portaqor.instance i
         WHERE NEW.job_type = ANY (i.ended_types) AND i.seen_at > (SELECT max(seen_at) FROM portaqor.instance) - interval '1 minute')
    THEN
        INSERT INTO portaqor.job (id, environment, site, job_type, job_version, originator_kind, originator_name, max_failures, reference, trace_id,
                                  record_table, record_id, context, input, ends, single_checked, released)
        VALUES (gen_random_uuid(), NEW.environment, NEW.site, 'ended:' || NEW.job_type, 1, 'system', 'ended', 10, NEW.reference, NEW.trace_id,
                NEW.record_table, NEW.record_id, '{"information": {}}',
                jsonb_build_object('state', NEW.state, 'code', NEW.error_code, 'attempt', NEW.attempt, 'at', NEW.finished_at), NEW.id, true, NEW.released);
    END IF;
    RETURN NULL;
END
$$;
CREATE TRIGGER job_end AFTER UPDATE OF finished_at ON portaqor.job
    FOR EACH ROW WHEN (OLD.finished_at IS NULL AND NEW.finished_at IS NOT NULL AND NEW.ends IS NULL) EXECUTE FUNCTION portaqor.queue_job_end();

-- Export and erasure of a contact include the work after the end of their jobs.
CREATE OR REPLACE FUNCTION portaqor.contact_jobs(environment text, contact uuid) RETURNS SETOF uuid
    LANGUAGE sql STABLE
AS $$
    WITH own AS (
        SELECT j.id FROM portaqor.job j WHERE j.contact_id = $2 AND j.environment = $1
        UNION
        SELECT j.id FROM portaqor.job j WHERE j.record_table = 'contact' AND j.record_id = $2 AND j.environment = $1
        UNION
        SELECT i.job_id FROM portaqor.incoming_event i WHERE i.contact_id = $2 AND i.environment = $1
        UNION
        SELECT d.job_id FROM portaqor.webhook_delivery d WHERE d.contact_id = $2 AND d.environment = $1
    )
    SELECT id FROM own
    UNION
    SELECT j.id FROM portaqor.job j JOIN own ON j.ends = own.id
$$;
