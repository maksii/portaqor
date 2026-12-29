-- portaqor: no transaction
-- Messages of one site, newest first.
CREATE INDEX CONCURRENTLY IF NOT EXISTS webhook_delivery_site ON portaqor.webhook_delivery (environment, site, id);
