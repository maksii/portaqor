-- A worker of an older version does not distinguish an end handler from a notice. While any such instance advertises the job, keep its lock.
ALTER TABLE portaqor.instance ADD COLUMN lock_end_states text[];
COMMENT ON COLUMN portaqor.instance.lock_end_states IS 'Job types and outcomes that keep the exclusive lock for cleanup, as type:state. Null on older instances.';

CREATE OR REPLACE FUNCTION portaqor.queue_job_end() RETURNS trigger
    LANGUAGE plpgsql VOLATILE
AS $$
DECLARE
    protect boolean;
    cleanup uuid;
BEGIN
    SELECT bool_or(NEW.lock_hash IS NOT NULL AND (i.lock_end_states IS NULL OR (NEW.job_type || ':' || NEW.state) = ANY (i.lock_end_states)))
      INTO protect
      FROM portaqor.instance i
     WHERE NEW.job_type = ANY (i.ended_types) AND i.seen_at > (SELECT max(seen_at) FROM portaqor.instance) - interval '1 minute';
    IF protect IS NULL THEN RETURN NULL; END IF;

    cleanup := gen_random_uuid();
    INSERT INTO portaqor.job (id, environment, site, job_type, job_version, originator_kind, originator_name, max_failures, reference, trace_id,
                              record_table, record_id, context, input, ends, single_checked, released, lock_checked, lock_name, lock_hash)
    VALUES (cleanup, NEW.environment, NEW.site, 'ended:' || NEW.job_type, 1, 'system', 'ended', 10, NEW.reference, NEW.trace_id,
            NEW.record_table, NEW.record_id, '{"information": {}}',
            jsonb_build_object('state', NEW.state, 'code', NEW.error_code, 'attempt', NEW.attempt, 'at', NEW.finished_at), NEW.id, true, NEW.released,
            true, CASE WHEN protect THEN NEW.lock_name END, CASE WHEN protect THEN NEW.lock_hash END);

    IF protect THEN
        -- job_end fires before job_unlock. Transfer this job's lock in place so no other claim or operation can get between them.
        UPDATE portaqor.exclusive_lock
           SET job_id = cleanup, originator_kind = 'system', contact_id = NULL, originator_name = 'ended'
         WHERE environment = NEW.environment AND key_hash = NEW.lock_hash AND job_id = NEW.id;
        IF NOT FOUND THEN
            -- A job cancelled in the queue or during a released wait might not own the key. Its cleanup must queue behind any holder.
            PERFORM portaqor.take_lock(NEW.environment, NEW.lock_hash, NEW.lock_name, NEW.site, cleanup, NULL, NULL, NULL,
                                       'system', NULL, 'ended', NEW.reference);
        END IF;
    END IF;
    RETURN NULL;
END
$$;

COMMENT ON TABLE portaqor.exclusive_lock IS 'One holder per environment and key. Jobs normally keep the lock across waits, retries and cleanup. An operation holds it until its end or expiry.';
