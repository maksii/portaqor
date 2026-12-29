-- Jobs that the followers of a scope see. The database tells them itself, in the transaction of each change: a job changes in its worker, in a sweep, by a
-- page, by staff or in an instance of the version before, and none of them may forget it.
ALTER TABLE portaqor.job
    ADD COLUMN shown_on   text[] COLLATE "C",
    ADD COLUMN shown_lost timestamptz;
COMMENT ON COLUMN portaqor.job.shown_on IS
    'Topics whose followers see type, state and percent of this job, built by the server only. Null: nobody does, or an instance that does not know the rule stored it.';
COMMENT ON COLUMN portaqor.job.shown_lost IS
    'The value of lease_until with which followers were told that the worker is gone. Only as long as no other worker takes the job over.';

-- Nothing of the input, the result, the step or the progress data may get in here. The contact has its own column, so that an erasure finds it.
CREATE FUNCTION portaqor.tell_shown_job() RETURNS trigger
    LANGUAGE plpgsql VOLATILE
AS $$
BEGIN
    INSERT INTO portaqor.event (environment, site, topic, kind, subject, revision, contact_id, payload)
    SELECT NEW.environment, NEW.site, shown.topic, 'shown', NEW.id::text, NEW.revision, NEW.contact_id,
           jsonb_build_object('state', CASE WHEN NEW.finished_at IS NOT NULL OR NEW.shown_lost = NEW.lease_until THEN 'ended' ELSE NEW.state END,
                              'percent', NEW.percent)
      FROM unnest(NEW.shown_on) AS shown (topic);
    RETURN NULL;
END
$$;
-- A new job gets its topics in the statement after its own, so an insert needs no trigger.
CREATE TRIGGER job_shown AFTER UPDATE OF shown_on, shown_lost, state, percent ON portaqor.job
    FOR EACH ROW WHEN (NEW.shown_on IS NOT NULL AND (NEW.shown_on, NEW.shown_lost, NEW.state, NEW.percent) IS DISTINCT FROM (OLD.shown_on, OLD.shown_lost, OLD.state, OLD.percent))
    EXECUTE FUNCTION portaqor.tell_shown_job();
