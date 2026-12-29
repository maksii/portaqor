-- Optional server-only lifecycle metadata. No transcript or profile data goes into a callback.
CREATE UNLOGGED TABLE portaqor.conversation_control (
    environment text COLLATE "C" NOT NULL,
    site text COLLATE "C" NOT NULL,
    scope text COLLATE "C" NOT NULL,
    scope_key text COLLATE "C" NOT NULL,
    id uuid NOT NULL,
    recipients uuid[] NOT NULL,
    observe boolean NOT NULL,
    authors boolean NOT NULL,
    remember interval NOT NULL,
    retention interval NOT NULL,
    remaining uuid[] NOT NULL DEFAULT '{}',
    reason text,
    ended_by uuid,
    contact_id uuid,
    ended_at timestamptz,
    forget_at timestamptz,
    PRIMARY KEY (environment, site, id)
);
CREATE INDEX conversation_previous ON portaqor.conversation_control
    (environment, site, scope, scope_key, recipients, ended_at DESC) WHERE ended_at IS NOT NULL;
CREATE INDEX conversation_forget ON portaqor.conversation_control (forget_at) WHERE forget_at IS NOT NULL;
CREATE INDEX conversation_observe ON portaqor.conversation_control (environment, site, id) WHERE observe AND ended_at IS NULL;
ALTER TABLE portaqor.conversation_control
    ALTER COLUMN id SET STATISTICS 0, ALTER COLUMN scope_key SET STATISTICS 0,
    ALTER COLUMN recipients SET STATISTICS 0, ALTER COLUMN remaining SET STATISTICS 0,
    ALTER COLUMN contact_id SET STATISTICS 0, ALTER COLUMN ended_by SET STATISTICS 0;

CREATE UNLOGGED TABLE portaqor.conversation_author (
    environment text COLLATE "C" NOT NULL,
    site text COLLATE "C" NOT NULL,
    id uuid NOT NULL,
    viewer_id uuid NOT NULL,
    contact_id uuid NOT NULL,
    PRIMARY KEY (environment, site, id, viewer_id),
    FOREIGN KEY (environment, site, id) REFERENCES portaqor.conversation (environment, site, id) ON DELETE CASCADE
);
ALTER TABLE portaqor.conversation_author
    ALTER COLUMN id SET STATISTICS 0, ALTER COLUMN viewer_id SET STATISTICS 0, ALTER COLUMN contact_id SET STATISTICS 0;

CREATE UNLOGGED TABLE portaqor.conversation_change (
    number bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    environment text COLLATE "C" NOT NULL,
    site text COLLATE "C" NOT NULL,
    scope text COLLATE "C" NOT NULL,
    scope_key text COLLATE "C" NOT NULL,
    id uuid NOT NULL,
    kind text NOT NULL,
    at timestamptz NOT NULL DEFAULT clock_timestamp(),
    viewer uuid,
    available timestamptz NOT NULL DEFAULT now(),
    expires_at timestamptz NOT NULL
);
CREATE INDEX conversation_order ON portaqor.conversation_change (environment, site, id, number);
CREATE INDEX conversation_deadline ON portaqor.conversation_change (expires_at);
CREATE INDEX conversation_available ON portaqor.conversation_change (available);
ALTER TABLE portaqor.conversation_change
    ALTER COLUMN id SET STATISTICS 0, ALTER COLUMN scope_key SET STATISTICS 0, ALTER COLUMN viewer SET STATISTICS 0;

CREATE FUNCTION portaqor.remember_author() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    INSERT INTO portaqor.conversation_author
    SELECT NEW.environment, NEW.site, NEW.id, NEW.viewer_id, NEW.contact_id
     WHERE EXISTS (SELECT 1 FROM portaqor.conversation_control
                    WHERE (environment, site, id) = (NEW.environment, NEW.site, NEW.id) AND authors)
    ON CONFLICT DO NOTHING;
    RETURN NULL;
END
$$;
CREATE TRIGGER remember_author AFTER INSERT ON portaqor.conversation_entry
    FOR EACH ROW EXECUTE FUNCTION portaqor.remember_author();

-- Remember new visits only. The sweep removes each once, after its last page and grace period have gone.
CREATE FUNCTION portaqor.conversation_visits() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    IF TG_OP = 'INSERT' THEN
        UPDATE portaqor.conversation_control SET remaining = NEW.participants
         WHERE (environment, site, id) = (NEW.environment, NEW.site, NEW.id) AND observe;
    ELSIF OLD.participants IS DISTINCT FROM NEW.participants THEN
        UPDATE portaqor.conversation_control SET remaining = ARRAY(
            SELECT unnest(remaining) UNION
            (SELECT unnest(NEW.participants) EXCEPT SELECT unnest(OLD.participants)))
         WHERE (environment, site, id) = (NEW.environment, NEW.site, NEW.id) AND observe;
    END IF;
    RETURN NULL;
END
$$;
CREATE TRIGGER conversation_visits AFTER INSERT OR UPDATE OF participants ON portaqor.conversation
    FOR EACH ROW EXECUTE FUNCTION portaqor.conversation_visits();

-- One path handles page ends, explicit server ends, erasure and both ways a reader or sweep can find a dead room.
CREATE FUNCTION portaqor.conversation_ended() RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE
    w portaqor.conversation_control%ROWTYPE;
    cause text;
    closed timestamptz := clock_timestamp();
BEGIN
    SELECT * INTO w FROM portaqor.conversation_control
     WHERE (environment, site, id) = (OLD.environment, OLD.site, OLD.id) FOR UPDATE;
    IF NOT FOUND THEN RETURN NULL; END IF;
    cause := coalesce(w.reason, CASE WHEN OLD.expires_at <= closed THEN 'Idle' ELSE 'Empty' END);
    IF w.observe THEN
        IF cause = 'Erased' THEN
            DELETE FROM portaqor.conversation_change WHERE (environment, site, id) = (w.environment, w.site, w.id);
        ELSE
            INSERT INTO portaqor.conversation_change (environment, site, scope, scope_key, id, kind, viewer, expires_at)
            SELECT w.environment, w.site, w.scope, w.scope_key, w.id, 'Left', v, closed + w.retention
              FROM unnest(w.remaining) v WHERE NOT EXISTS (
                 SELECT 1 FROM portaqor.live_presence p
                  WHERE (p.environment, p.site, p.scope, p.scope_key) = (w.environment, w.site, w.scope, w.scope_key)
                    AND p.viewer_id = v AND p.expires_at > closed);
        END IF;
        INSERT INTO portaqor.conversation_change (environment, site, scope, scope_key, id, kind, viewer, expires_at)
        VALUES (w.environment, w.site, w.scope, w.scope_key, w.id, cause, w.ended_by, closed + w.retention);
    END IF;
    IF w.remember > interval '0' AND cause <> 'Erased' THEN
        UPDATE portaqor.conversation_control
           SET reason = cause, ended_at = closed, forget_at = closed + w.remember, remaining = '{}'
         WHERE (environment, site, id) = (w.environment, w.site, w.id);
    ELSE
        DELETE FROM portaqor.conversation_control WHERE (environment, site, id) = (w.environment, w.site, w.id);
    END IF;
    RETURN NULL;
END
$$;
CREATE TRIGGER conversation_ended AFTER DELETE ON portaqor.conversation
    FOR EACH ROW EXECUTE FUNCTION portaqor.conversation_ended();
