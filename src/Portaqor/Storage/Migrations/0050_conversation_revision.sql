-- No table rewrite. An existing room returns its full history until the next write.
ALTER TABLE portaqor.conversation ADD COLUMN revision uuid;
ALTER TABLE portaqor.conversation ALTER COLUMN revision SET STATISTICS 0;

-- Rotate on updates by earlier hosts too, including a mark made on another tab.
CREATE FUNCTION portaqor.revise_conversation() RETURNS trigger
    LANGUAGE plpgsql VOLATILE
AS $$
BEGIN
    NEW.revision := gen_random_uuid();
    RETURN NEW;
END
$$;
CREATE TRIGGER conversation_revision BEFORE INSERT OR UPDATE OF content ON portaqor.conversation
    FOR EACH ROW EXECUTE FUNCTION portaqor.revise_conversation();
