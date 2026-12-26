-- The ID that the sender of an input makes, so that a commit that is sent again after a lost answer stores the input once.
-- Without a default in ADD COLUMN, and with the default set afterwards, the table is not rewritten. Inputs of before stay without an ID, and a
-- service of the version before, which does not know the column, gets one for each input that it stores.
ALTER TABLE portaqor.job_input ADD COLUMN id uuid;
ALTER TABLE portaqor.job_input ALTER COLUMN id SET DEFAULT gen_random_uuid();
COMMENT ON COLUMN portaqor.job_input.id IS 'Made by the sender, so that a commit that is sent again after a lost answer stores the input once.';
