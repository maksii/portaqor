-- Optional per-send metadata. A single ID covers every site copy, including wake-up events.
ALTER TABLE portaqor.event
    ADD COLUMN message_id uuid,
    ADD COLUMN sender_site text COLLATE "C",
    ADD COLUMN message_sender text COLLATE "C",
    ADD COLUMN expires_at timestamptz;

ALTER TABLE portaqor.notification
    ADD COLUMN message_id uuid,
    ADD COLUMN sender_site text COLLATE "C",
    ADD COLUMN message_sender text COLLATE "C",
    ADD COLUMN expires_at timestamptz;
