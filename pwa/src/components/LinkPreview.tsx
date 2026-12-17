import { useState } from 'preact/hooks';
import { api, type PostDetail } from '../api';
import { Icon } from './Icon';
import { Notice } from './ui';

/**
 * What a shared link to the post shows (docs/specs/social.md § The picture a shared link shows): the picture itself,
 * "Use the generated card" (saved at once as a revision, like the section), and Download of the card as a PNG. Disabled,
 * with why, when this person can't change the post.
 */
export function LinkPreview({ detail, onSaved }: { detail: PostDetail; onSaved: () => void }) {
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const { post, can } = detail;
  const useCard = post.share_image === 'card';
  const card = api.cardUrl(post.id, post.revision);
  const picture = useCard ? null : detail.first_picture;
  const why = can.edit ? undefined : can.mine ? 'Live or scheduled: an editor or the owner changes it.' : "Someone else's post.";

  const choose = async (next: boolean) => {
    setBusy(true);
    setError(null);
    try {
      await api.editPost(post.id, { base_revision: post.revision, share_image: next ? 'card' : 'auto' });
      onSaved();
    } catch (e) {
      setError((e as Error).message);
    } finally {
      setBusy(false);
    }
  };

  return (
    <details class="card link-preview">
      <summary><strong>Link preview</strong> <span class="quiet small">{useCard ? 'the generated card' : picture ? "the post's first picture" : 'the generated card'}</span></summary>
      <img class="share-picture" src={picture ? picture.path : card} alt={picture ? picture.alt : `The card for “${post.title}”`}
        width={1200} height={630} loading="lazy" />
      <label class="row nowrap check-row" title={why}>
        <input type="checkbox" checked={useCard} disabled={busy || !can.edit} onChange={(e) => choose((e.target as HTMLInputElement).checked)} />
        <span>Use the generated card</span>
      </label>
      <p class="quiet small">
        {useCard ? 'A shared link always shows the card, even when the post has pictures. It follows the title and date.'
          : picture ? "A shared link shows the post's first picture. Tick to show the card instead."
          : 'The post has no picture of its own, so a shared link shows the card.'}
        {post.status !== 'live' && ' Until it goes live, the card carries today\'s date.'}
      </p>
      {why && <p class="quiet small">{why}</p>}
      <div class="row">
        <DownloadCard href={card} slug={post.slug} />
      </div>
      {error && <Notice kind="error">{error}</Notice>}
    </details>
  );
}

/** Download of the card; before the post exists (no title saved yet) it is there, disabled, saying why. */
export function DownloadCard({ href, slug, why }: { href?: string; slug?: string; why?: string }) {
  if (!href || why)
    return <button type="button" class="ghost small" disabled title={why}><Icon name="download" /> Download card</button>;
  return <a class="button ghost small" href={href} download={`${slug ?? 'card'}.png`}><Icon name="download" /> Download card</a>;
}
