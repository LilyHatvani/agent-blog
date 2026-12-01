-- 0035 — approving an announcement before its post is live (docs/specs/announce.md § Approved ahead). The owner taps
-- "Announce when it's live" on a post that isn't live yet, so when it goes live this announcement goes out after the
-- blog's wait instead of waiting for the owner's tap.
--   approved_at        when, and approved_by who (the owner's actor)
--   approved_revision  the post's revision number the owner saw: a later revision by anyone else voids the approval
--                      (judged when the post goes live and again when the announcement is sent)
--   approved_from      what the row was before the approval ('none': the approval made it; 'draft'; 'cancelled'), so
--                      taking it back restores that. A row the approval made reads and announces as no row once the
--                      approval is taken back (the app role has no DELETE on announcement). Cleared when anyone writes
--                      the announcement's words: the row then carries them.
ALTER TABLE announcement ADD COLUMN IF NOT EXISTS approved_at timestamptz;
ALTER TABLE announcement ADD COLUMN IF NOT EXISTS approved_by actor;
ALTER TABLE announcement ADD COLUMN IF NOT EXISTS approved_revision integer;
ALTER TABLE announcement ADD COLUMN IF NOT EXISTS approved_from text;
ALTER TABLE announcement DROP CONSTRAINT IF EXISTS announcement_approved_from_check;
ALTER TABLE announcement ADD CONSTRAINT announcement_approved_from_check CHECK (approved_from IN ('none', 'draft', 'cancelled'));
ALTER TABLE announcement DROP CONSTRAINT IF EXISTS announcement_approval_check;
ALTER TABLE announcement ADD CONSTRAINT announcement_approval_check
    CHECK ((approved_at IS NULL) = (approved_by IS NULL) AND (approved_at IS NULL) = (approved_revision IS NULL));
ALTER TABLE announcement DROP CONSTRAINT IF EXISTS announcement_why_waiting_check;
ALTER TABLE announcement ADD CONSTRAINT announcement_why_waiting_check
    CHECK (why_waiting IN ('agent_published', 'agent_text', 'manual', 'changed_after_approval'));
