-- portaqor: no transaction
CREATE INDEX CONCURRENTLY IF NOT EXISTS conversation_forget ON portaqor.conversation_control (forget_at) WHERE forget_at IS NOT NULL;
