-- 0036 — the picture a post's shared link shows (docs/specs/social.md § The picture a shared link shows), chosen per
-- revision like the rest of a post's content:
--   share_image  'auto' (its first own picture, else its card; what every post did before) or 'card' (always its card)
-- Existing revisions read as 'auto' through the column default: no row is rewritten (revisions are never updated).
ALTER TABLE post_revision ADD COLUMN IF NOT EXISTS share_image text NOT NULL DEFAULT 'auto';
ALTER TABLE post_revision DROP CONSTRAINT IF EXISTS post_revision_share_image_check;
ALTER TABLE post_revision ADD CONSTRAINT post_revision_share_image_check CHECK (share_image IN ('auto', 'card'));
