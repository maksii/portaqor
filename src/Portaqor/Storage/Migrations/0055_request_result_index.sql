-- portaqor: no transaction
CREATE INDEX CONCURRENTLY IF NOT EXISTS request_result_expiry ON portaqor.request_key (result_until) WHERE result_until IS NOT NULL;
