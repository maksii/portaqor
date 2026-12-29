-- What keeps the rules of 1.1.2 while instances of the version before share the tables. They do not write these columns, so every default means "from
-- an instance that does not know the rule".
ALTER TABLE portaqor.job
    ADD COLUMN wait_continue_at timestamptz,
    ADD COLUMN single_checked   boolean     NOT NULL DEFAULT false,
    ADD COLUMN discarded_at     timestamptz;
-- The staff page of the version before would otherwise start a job again that has no input any more. Every row is new here, so nothing has to be read.
ALTER TABLE portaqor.job ADD CONSTRAINT job_discarded CHECK (discarded_at IS NULL OR finished_at IS NOT NULL) NOT VALID;
COMMENT ON COLUMN portaqor.job.wait_continue_at IS
    'Only read in the state waiting with wait_deadline infinity: when the wait in wait_continue ends without an answer. An older instance fails every job whose wait_deadline has passed, so that column says never.';
COMMENT ON COLUMN portaqor.job.single_checked IS
    'An instance with OneAtATime for this type has decided on single_key. False: stored by one without the rule, so another one has to look at the job.';
COMMENT ON COLUMN portaqor.job.discarded_at IS
    'When what somebody entered and the result were removed, long before the job itself. Null: they are still here.';

ALTER TABLE portaqor.instance
    ADD COLUMN single_types text[] NOT NULL DEFAULT '{}',
    ADD COLUMN announces    text[] NOT NULL DEFAULT '{}';
COMMENT ON COLUMN portaqor.instance.single_types IS 'Job types with OneAtATime that this worker looks after.';
COMMENT ON COLUMN portaqor.instance.announces IS 'Scopes whose presence changes this instance tells the pages. Another one has to tell the changes of an instance that lacks a scope.';

-- A job of an instance without the rule waits a moment, until a worker with the rule knows whether another one has the same key. Without such a worker,
-- or when it is gone, the job runs as before.
CREATE FUNCTION portaqor.hold_unchecked_job() RETURNS trigger
    LANGUAGE plpgsql VOLATILE
AS $$
BEGIN
    IF NEW.state = 'queued' AND EXISTS (
        SELECT 1 FROM portaqor.instance i
         WHERE NEW.job_type = ANY (i.single_types) AND i.stopped_at IS NULL AND i.seen_at > now() - interval '1 minute')
    THEN
        NEW.run_after := greatest(NEW.run_after, now() + interval '30 seconds');
    END IF;
    RETURN NEW;
END
$$;
CREATE TRIGGER job_hold_unchecked BEFORE INSERT ON portaqor.job
    FOR EACH ROW WHEN (NOT NEW.single_checked) EXECUTE FUNCTION portaqor.hold_unchecked_job();

UPDATE portaqor.job SET wait_continue_at = wait_deadline, wait_deadline = 'infinity' WHERE state = 'waiting' AND wait_continue IS NOT NULL;
