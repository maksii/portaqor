-- portaqor: no transaction
CREATE INDEX CONCURRENTLY IF NOT EXISTS notification_receipt_contact ON portaqor.notification_receipt (environment, contact_id);
