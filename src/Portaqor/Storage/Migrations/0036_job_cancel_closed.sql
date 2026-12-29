-- A job can say that it is too late to cancel. The database keeps to it for everybody who cancels, also in an instance of the version before.
ALTER TABLE portaqor.job ADD COLUMN cancel_closed_at timestamptz;
COMMENT ON COLUMN portaqor.job.cancel_closed_at IS 'From DisallowCancelAsync: from then on the job goes on to its own end. Null: it can be cancelled.';

CREATE FUNCTION portaqor.refuse_late_cancel() RETURNS trigger
    LANGUAGE plpgsql VOLATILE
AS $$
BEGIN
    PERFORM portaqor.require(false, 'PQ004');
    RETURN NULL;
END
$$;
CREATE TRIGGER job_late_cancel BEFORE UPDATE OF cancel_requested_at ON portaqor.job
    FOR EACH ROW WHEN (OLD.cancel_requested_at IS NULL AND NEW.cancel_requested_at IS NOT NULL AND NEW.cancel_closed_at IS NOT NULL)
    EXECUTE FUNCTION portaqor.refuse_late_cancel();
