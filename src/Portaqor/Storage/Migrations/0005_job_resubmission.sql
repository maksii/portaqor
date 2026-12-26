-- Both links survive independent retention. Jobs from previous versions have neither.
-- Old hosts can still attempt a retry. Enforce the invariant for every new write without scanning existing rows.
ALTER TABLE portaqor.job
    ADD COLUMN resubmitted_from uuid,
    ADD COLUMN resubmitted_as uuid,
    ADD CONSTRAINT job_resubmitted_finished CHECK (resubmitted_as IS NULL OR state IN ('failed', 'succeeded')) NOT VALID;
COMMENT ON COLUMN portaqor.job.resubmitted_from IS 'Source of a new job started by staff with the original contact and input.';
COMMENT ON COLUMN portaqor.job.resubmitted_as IS 'Only one fresh job can replace this job. Set under the same row lock as retry.';
