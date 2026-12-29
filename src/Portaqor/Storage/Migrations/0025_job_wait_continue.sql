-- Waits that end without an answer. A job that waited before has none, so it still fails at its deadline.
ALTER TABLE portaqor.job ADD COLUMN wait_continue text COLLATE "C";
COMMENT ON COLUMN portaqor.job.wait_continue IS
    'Only read in the state waiting: the wait, such as approval#1, that ends without an answer at wait_deadline. Null when the job fails then.';
COMMENT ON COLUMN portaqor.job_input.originator_kind IS
    'Who sent it, for JobInput.From. ''erased'' after the data of the contact who sent it was erased. ''deadline'' when nobody did: the wait in used_by ended without an answer, or was a delay, which has no name.';
COMMENT ON COLUMN portaqor.job_timeline.kind IS
    'started, file_released, waiting, delayed, input, no_input, given_back, attempt_failed, worker_lost, cancel_requested, retried, resubmitted, released, or the final state of the job. Order by seq, never by time: the clock can step.';
