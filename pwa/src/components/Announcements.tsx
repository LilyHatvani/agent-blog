import { useEffect, useRef, useState } from 'preact/hooks';
import { api, when, type Announcement, type AnnouncementState, type Composed, type PostAnnouncements, type Status } from '../api';
import { networkName } from '../screens/Announce';
import { Notice, useAction } from './ui';

const stateWords: Record<AnnouncementState, string> = {
  none: 'not announced', draft: 'written, goes when the post is live', waiting: 'waits for you', scheduled: 'goes out soon',
  posted: 'posted', failed: 'failed', unconfirmed: 'may not have gone out', skipped: 'not sent', cancelled: 'cancelled',
};

/**
 * Where a post was announced, and what will be (docs/specs/announce.md): per account, the words with the network's own
 * count as they are typed, and the owner's buttons. Only the owner sends; nothing here is an agent's.
 */
export function Announcements({ post, status, revision }: { post: string; status: Status; revision: string }) {
  const [page, setPage] = useState<PostAnnouncements | null>(null);
  const [failed, setFailed] = useState<string | null>(null);
  const [showOthers, setShowOthers] = useState(false);
  const load = () => api.announcements(post).then(setPage).catch((e) => setFailed(e.message));
  // Reloaded when the post changes too: an approval carries the revision the page shows.
  useEffect(() => { load(); }, [post, status, revision]);

  if (failed) return <Notice kind="error">{failed}</Notice>;
  if (!page) return null;
  const list = page.announcements;
  if (list.length === 0) return <p class="quiet small">No social accounts yet. <a href="#/announce">Add one</a> to announce new posts.</p>;
  // An account kept to sections this post isn't in stays out of the way, unless something already happened there; the
  // owner can still open it, to approve or send this post there by hand.
  const shown = list.filter((a) => a.in_scope || a.state !== 'none');
  const others = list.filter((a) => !shown.includes(a));
  const card = (a: Announcement) => <AnnouncementCard key={a.account.id} post={post} status={status} page={page} a={a} onChange={load} />;
  return (
    <>
      {shown.map(card)}
      {others.length > 0 && (showOthers ? others.map(card) : (
        <button class="ghost small" onClick={() => setShowOthers(true)}>
          {others.length === 1 ? `${others[0].account.label}, kept to other sections` : `${others.length} accounts kept to other sections`}
        </button>
      ))}
    </>
  );
}

function AnnouncementCard({ post, status, page, a, onChange }: { post: string; status: Status; page: PostAnnouncements; a: Announcement; onChange: () => void }) {
  const [editing, setEditing] = useState(false);
  const [text, setText] = useState(a.text ?? a.composed?.text ?? '');
  const [count, setCount] = useState<Composed | null>(a.composed);
  const { busy, error, run } = useAction();
  const timer = useRef<number | undefined>(undefined);

  // The count as the network counts it, a moment after typing stops.
  useEffect(() => {
    if (!editing) return;
    clearTimeout(timer.current);
    timer.current = setTimeout(() => api.composeAnnouncement(post, a.account.id, text).then(setCount).catch(() => undefined), 300) as unknown as number;
    return () => clearTimeout(timer.current);
  }, [text, editing]);

  const act = (action: 'send' | 'resend' | 'done' | 'cancel' | 'unapprove') => run(async () => { await api.announcementAction(post, a.account.id, action); onChange(); });
  // Refused when the post or the words moved since this page loaded: the list reloads, so the next tap is on what is there.
  const approve = () => run(async () => {
    try { await api.approveAnnouncement(post, a.account.id, page.revision, a.text); } finally { onChange(); }
  });
  const save = (value: string | null) => run(async () => {
    await api.writeAnnouncement(post, a.account.id, value);
    setEditing(false);
    onChange();
  });
  const changeable = ['none', 'draft', 'waiting', 'scheduled', 'failed'].includes(a.state);
  // Patreon can't be posted to: the owner copies the words there and says so (docs/specs/announce.md § Patreon).
  const manual = a.account.network === 'patreon';
  const [copied, setCopied] = useState(false);
  const copy = () => run(async () => { await navigator.clipboard.writeText(words ?? ''); setCopied(true); });
  const live = status === 'live';
  const words = a.composed?.text;
  // Before the post is first live, the owner approves what will be posted (docs/specs/announce.md § Approved ahead), so
  // an agent's schedule doesn't call them back when it fires.
  const canApprove = !live && !page.was_live && status !== 'trash' && !manual && ['none', 'draft', 'cancelled'].includes(a.state);
  const approved = a.state === 'draft' && a.approved_at !== null;
  const agentText = a.text_by !== null && !a.text_by.startsWith('account:');
  const pill = approved && !a.approval_void && !live ? 'approved, goes when the post is live' : a.state === 'draft' && live ? 'written, not sent' : stateWords[a.state];

  return (
    <div class="card announcement">
      <div class="card-head">
        <span><strong>{a.account.label}</strong> {a.account.label !== networkName[a.account.network] && <span class="quiet small">{networkName[a.account.network]}</span>}</span>
        <span class={`pill ann-${a.state}`}>{pill}</span>
      </div>
      {a.state === 'waiting' && (
        <Notice kind="info">{a.why_waiting === 'manual'
          ? 'Patreon can\'t be posted to for you: copy this, post it on Patreon, then tap It\'s there.'
          : a.why_waiting === 'changed_after_approval'
          ? 'An agent changed the post after you approved this. Read what will be posted, and tap Announce.'
          : a.why_waiting === 'agent_text'
          ? `${a.text_by_label ?? 'An agent'} wrote what to say. Read it, change it if you like, and tap Announce.`
          : 'An agent published this post on its own. Read what will be posted, and tap Announce.'}</Notice>
      )}
      {canApprove && (approved
        ? (a.approval_void
          ? <Notice kind="info">An agent changed the post after you approved this. Read it as it is now, then approve again.</Notice>
          : <p class="quiet small">Approved {when(a.approved_at!)}: it goes out after the blog's wait once the post is live{page.publish_at ? ` (${when(page.publish_at)})` : ''}, whoever publishes it.</p>)
        : page.scheduled_by === 'agent' || agentText
          ? <Notice kind="info">{agentText ? `${a.text_by_label ?? 'An agent'} wrote what to say` : 'An agent scheduled this post'}: approve it now, or it waits for you when the post goes live.</Notice>
          : page.scheduled_by === 'owner' && a.in_scope && a.account.auto && a.state === 'none'
          ? <p class="quiet small">Goes out on its own after the blog's wait once the post is live.</p>
          : null)}
      {a.state === 'scheduled' && a.due_at && <p class="quiet small">Goes out {when(a.due_at)}{a.attempts > 0 ? `, try ${a.attempts + 1}` : ''}.</p>}
      {a.state === 'unconfirmed' && <Notice kind="error">The answer was lost, and {networkName[a.account.network]} can't be asked. Look there: if it's missing, Send again; if it's there, It's there.</Notice>}
      {a.error && a.state !== 'unconfirmed' && <p class={a.state === 'failed' ? 'small danger-text' : 'quiet small'}>{a.error}</p>}
      {a.emails && a.emails.queued > 0 && (
        <p class="small">Sent to {a.emails.sent} of {a.emails.queued}{a.emails.waiting > 0 ? `, ${a.emails.waiting} on the way` : ''}{a.emails.failed > 0 ? `, ${a.emails.failed} failed` : ''}{a.emails.skipped > 0 ? `, ${a.emails.skipped} not sent (unsubscribed, or the post came down)` : ''}.</p>
      )}
      {a.url && <p class="small"><a href={a.url} target="_blank" rel="noopener">See it on {networkName[a.account.network]}</a>{a.sent_at ? ` · ${when(a.sent_at)}` : ''}</p>}
      {a.notes.map((n) => <p class="quiet small">{n}</p>)}
      {!a.credentials_open && <Notice kind="error">This account's credentials don't open: remove it and add it again.</Notice>}

      {editing ? (
        <form onSubmit={(e) => { e.preventDefault(); save(text); }}>
          <label class="field">
            <span>What it says <span class="quiet">(the link is added)</span></span>
            <textarea rows={4} value={text} onInput={(e) => setText((e.target as HTMLTextAreaElement).value)} />
          </label>
          {count && (
            <p class={count.fits ? 'quiet small' : 'small danger-text'}>
              {count.length} of {count.max} {count.unit}{count.problems.length > 0 ? `: ${count.problems.join(' ')}` : ''}
            </p>
          )}
          {error && <Notice kind="error">{error}</Notice>}
          <div class="row end">
            <button class="ghost" type="button" onClick={() => { setEditing(false); setText(a.text ?? a.composed?.text ?? ''); }}>Cancel</button>
            <button class="primary" disabled={busy || !text.trim() || count?.fits === false}>Save</button>
          </div>
        </form>
      ) : (
        <>
          {words && a.state !== 'posted' && <pre class="announce-text">{words}</pre>}
          {a.state !== 'posted' && a.composed && (
            <p class="quiet small">
              {a.composed.is_default ? 'The default: title, excerpt, tags.' : `Written by ${a.text_by_label ?? 'you'}.`} {a.composed.length} of {a.composed.max} {a.composed.unit}.
            </p>
          )}
          {error && <Notice kind="error">{error}</Notice>}
          <div class="row wrap">
            {manual && a.state !== 'posted' && (
              <>
                <button class="primary small" disabled={busy || !words} onClick={copy}>{copied ? 'Copied' : 'Copy this'}</button>
                <a class="button ghost small" href={a.account.page ?? 'https://www.patreon.com/'} target="_blank" rel="noopener">Open Patreon</a>
                <button class="ghost small" disabled={busy || !live} title={!live ? 'Publish the post first.' : undefined} onClick={() => act('done')}>It's there</button>
              </>
            )}
            {canApprove && (!approved || a.approval_void) && (
              <button class={page.scheduled_by === 'agent' || agentText || a.approval_void ? 'primary small' : 'ghost small'}
                disabled={busy || !a.account.enabled || !a.credentials_open}
                title={!a.account.enabled ? 'The account is turned off.' : !a.credentials_open ? "The account's credentials don't open." : undefined}
                onClick={approve}>{a.approval_void ? 'Approve again' : "Announce when it's live"}</button>
            )}
            {canApprove && approved && <button class="ghost small" disabled={busy} onClick={() => act('unapprove')}>Take back approval</button>}
            {!manual && !canApprove && ['none', 'draft', 'waiting', 'failed', 'skipped', 'cancelled', 'scheduled'].includes(a.state) && (
              <button class={a.state === 'waiting' ? 'primary small' : 'ghost small'} disabled={busy || !live || !a.account.enabled || !a.credentials_open}
                title={!live ? 'Publish the post first.' : !a.account.enabled ? 'The account is turned off.' : undefined}
                onClick={() => act('send')}>{a.state === 'scheduled' ? 'Announce now' : a.state === 'failed' ? 'Try again' : 'Announce'}</button>
            )}
            {a.state === 'unconfirmed' && (
              <>
                <button class="primary small" disabled={busy} onClick={() => act('resend')}>Send again</button>
                <button class="ghost small" disabled={busy} onClick={() => act('done')}>It's there</button>
              </>
            )}
            {changeable && a.credentials_open && <button class="ghost small" disabled={busy} onClick={() => setEditing(true)}>Edit text</button>}
            {changeable && a.text && <button class="ghost small" disabled={busy} onClick={() => save(null)}>Use the default</button>}
            {['draft', 'waiting', 'scheduled', 'failed'].includes(a.state) && <button class="ghost small danger-text" disabled={busy} onClick={() => act('cancel')}>Don't announce</button>}
          </div>
        </>
      )}
    </div>
  );
}
