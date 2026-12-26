-- portaqor: no transaction
-- What "ON CONFLICT (id)" of job_input needs. Built beside the running service.
CREATE UNIQUE INDEX CONCURRENTLY IF NOT EXISTS job_input_id ON portaqor.job_input (id);
