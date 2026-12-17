-- 0037 — the owner reads an announcement in the Inbox (docs/specs/announce.md § In the Inbox):
--   read_at        when the owner marked it read, and read_by who
--   read_seen_at   the row's updated_at the owner saw, and read_revision the post's revision then. It is read while
--                  both still hold: a row that changes (it failed, its words were rewritten, it waits again) or a post
--                  with a new revision (the words it would post come from the post) is unread again.
ALTER TABLE announcement ADD COLUMN IF NOT EXISTS read_at timestamptz;
ALTER TABLE announcement ADD COLUMN IF NOT EXISTS read_by actor;
ALTER TABLE announcement ADD COLUMN IF NOT EXISTS read_seen_at timestamptz;
ALTER TABLE announcement ADD COLUMN IF NOT EXISTS read_revision uuid;
