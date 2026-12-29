-- The receipt remains valid after its optional response body expires.
ALTER TABLE portaqor.request_key ADD COLUMN result_until timestamptz;
