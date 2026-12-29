-- portaqor: no transaction
-- What one staff member did.
CREATE INDEX CONCURRENTLY IF NOT EXISTS audit_entry_staff ON portaqor.audit_entry (originator_name, id) WHERE originator_kind = 'staff'::text;
