# Announce

Status: **M2, slice 7, built** (2026-11-22). A new post is announced on the owner's accounts: Bluesky, Mastodon, a Discord,
Slack or Telegram channel, X. A short wait comes first, the decision to send is made at the moment of sending, and a
post an agent published on its own waits for the owner's tap. Code: `Announce/` here; the networks are agent-kit's
`AgentKit.Social` (one contract, six adapters, a ledger so nothing posts twice), credentials sealed with
`AgentKit.Secrets` as notification channels are.

## Accounts

The owner adds accounts under **Announce** in the app. Each is one place posts go:

| Network | What the owner pastes | What it posts |
| --- | --- | --- |
| Bluesky | handle and an **app password** (Settings, Privacy and security, App passwords) | a post with a link card (title, excerpt, the post's picture) |
| Mastodon | the instance address and an access token with `write:statuses` and `write:media` | a status; the instance builds the card. Its limits are read from the instance when it is added |
| Discord | a channel's webhook URL | a message with an embed: title, excerpt, picture, the blog's name, the time |
| Slack | an incoming webhook URL | a message; Slack previews the link |
| Telegram | a bot token (from @BotFather) and `@channel` or a chat id; the bot posts in the channel | a message with the link's preview |
| X | the four keys of an app with Read and write (OAuth 1.0a) | a post; X builds the card. **X charges per post with a link**: the screen says so |

- Credentials are sealed under `Blog__Secrets__MasterKey`, one row per value, associated data naming the account, and
  never returned. Without the master key the screen says what to set and nothing can be added.
- Each account has **Announce new posts** (on by default) and can be turned off or removed. Removing deletes its
  credentials and cancels what was waiting for it.
- An account hears about posts published **after it was added**. An older post is announced by hand from its page.

## When a post goes live

The **event log** is the source, as for notifications: a cursor (`notify_cursor` row `announce`) reads
`post_published`. Only a post's **first** publication announces it; publishing it again after taking it down doesn't.
For each account that announces new posts, one **announcement** row is made (one per post per account, ever):

- **The owner vouched for the post** (they published it, approved the request, or scheduled it themselves): the
  announcement is **scheduled**, due after the blog's wait (**Announce after**, 10 minutes by default, 0 to 24 hours),
  so a typo found in the first minutes can be fixed, or the announcement cancelled.
- **An agent published it on its own** (at Publish or Full, or a schedule an agent set): the announcement **waits** for
  the owner. The owner is told (`announcement_waiting`) and taps **Announce** on the post. Nothing goes out under the
  owner's accounts that the owner hasn't seen. The owner can see it earlier: see [Approved ahead](#approved-ahead).

### Approved ahead

The owner can approve an announcement **before its post is first live**, so a post an agent scheduled (or one carrying
words an agent wrote) doesn't call them back when it fires (owner, 2026-12-01: *"It's a bit weird that announcement waits
on scheduled articles on me"*). On the post's page, while it is a draft, in review or scheduled and was never live,
each account offers **Announce when it's live** (`POST /api/posts/{id}/announcements/{account}/approve` with
`{revision, text}`: the post's revision and the account's words the page showed). It is judged in one transaction
holding the post, and refused (409) when either moved since the page loaded, so a tap never approves words the owner
didn't see. It writes the announcement as a `draft` with `approved_at`, `approved_by` (the owner) and
`approved_revision` (that revision's number), made if there was none. When the post goes live, an announcement that
would wait for the owner (`agent_published`, `agent_text`) is **scheduled** after the blog's wait instead, with
`by_owner` set, so the account's sections don't hold it back: approving is the owner's own call for that account, as
**Send** is. Where the post would have gone out on its own anyway (the owner's own schedule, no agent words), the
approval is moot and cleared, so approving never makes a post stricter than not approving.

- **An approval holds for the words the owner saw.** A revision of the post by anyone but the approver after the one
  they saw (an agent, a writer, an editor, a restore) voids it, judged by revision number, never by clock. The post's
  page says so (`approval_void`) with **Approve again**. It is judged when the post goes live (still void: the
  announcement waits with `why_waiting` `changed_after_approval`) and again when the announcement is sent, against the
  very revision its words are built from, so an agent's edit in the wait after go-live stops it the same way. Words
  anyone else writes for the account (`write_announcement`) take the approval back when they are saved.
- The owner's own **Send**, **Announce now**, **Send again** and **Don't announce** clear the approval: a tap is a fresh
  look.
- **Take back approval** (`…/unapprove`) restores the row to what it was before (`approved_from`): a row the approval
  made reads and announces as no row (the app role has no DELETE on announcement), so an account kept to other
  sections stays out; a cancelled one is cancelled again; a draft keeps its words.
- Caveat, by design for now: an agent can unpublish a scheduled post and schedule it again for another time without a
  new revision, and the approval carries over (the words are the ones the owner approved; the time is not).
- Refused: a live post (Announce sends it now), a post that was live before (only the first publication is
  announced), a post in the trash, a turned-off account, Patreon (it waits for the owner whatever happens).
- The Inbox lists scheduled posts with announcements that would still wait for the owner (`ahead` on
  `GET /api/blogs/{id}/announce`), with how many.
- An agent can't approve: it is the owner's tap, given early.
- On the post's page, an account kept to sections the post isn't in (`in_scope` false) with nothing made for it is
  tucked under one button at the end (owner, 2026-12-01: *"these should be hidden from sections that have it not
  enabled"*); opening it still offers Send and approval.

### Sections

An account can be **kept to sections** ([taxonomy.md § Sections](taxonomy.md#sections)): `social_account.section_ids`,
the sections whose new posts it announces, ticked per account on the Announce screen (`PATCH …/social-accounts/{id}`
with `section_ids`, each a section of this blog, else refused). None ticked is every post, as before. Kept to sections,
it announces a post only when the post is in one of them: a post in no section, or only in other sections, goes to the
accounts kept to none. The rule lives in the Announcer and is applied twice: when the announcement is made, and again
when it is due ([Judged when sent](#judged-when-sent)), so a section changed in between counts. It **fails closed**: an
account kept to sections that are all unmarked announces nothing on its own (`scope_lost` on the account, said on the
screen with a one-tap way back to every post). The sections hold back only what goes out on its own: the owner's own
**Send** or **Send again** (`announcement.by_owner`), and words someone wrote for that account, go out regardless.

### Threads and Facebook

Both post through Meta's APIs (AgentKit.Social: `Threads`, `Facebook`), from the owner's own Meta app, as X uses the
owner's own X app.

- **Threads**: a long-lived user token (`threads_basic`, `threads_content_publish`; before Meta's App Review the app
  posts only for its Threads testers, so the owner adds their profile under App roles and accepts in Threads), and
  optionally a Threads user id (else the token's own profile). It posts the words with the post's link as the preview
  (`link_attachment`), 500 characters, an emoji counted as its UTF-8 bytes. The token lasts 60 days: the Announce worker
  looks hourly and renews each Threads token once it is a week old (`th_refresh_token`), sealing the new one in place of
  the old (`social_account_token_renewed`). A token Threads refuses to renew is said on the account
  ("The Threads token couldn't be renewed: …"), as a failing send is; the owner makes a new one and adds the account again.
- **Facebook Page**: the Page id and a Page access token (`pages_manage_posts`, `pages_read_engagement`), made from a
  long-lived user token so it has no expiry date. It posts the words and tags with the post's link, and Facebook builds
  the preview. Only a Page: Facebook has no API to post on a person's own profile.
- Neither has an idempotency key, so a send whose answer was lost is unconfirmed, as X's is.

### Patreon

Patreon's API reads posts but can't make one, so Patreon is a **manual** account: nothing to paste but, optionally, the
owner's Patreon page (an https address on patreon.com), one per blog. Its announcement on every new post is made as for
any account (sections included) but always **waits** (`why_waiting` `manual`), whoever published: the post's page shows
the words with the link under them, **Copy this**, **Open Patreon** and **It's there**. Nothing is ever sent:
**Announce** on it is refused with how, and **It's there** marks it posted (making the row if there was none), so the
Posts list shows Patreon beside the post. The owner is told it waits, as for any waiting announcement.

### In the Inbox

Owner, 2026-12-17: *"Inbox on blog is getting filled with Patreon announcements with no way to dismiss them or mark
them as read."* Every announcement that needs the owner (waiting, unconfirmed, failed) is listed in the Inbox under
**Announcements**, and each one now carries its own way out, so the owner need not open the post:

- **Mark read** (one) and **Mark all read** (every unread announcement listed): it stays listed, under **Read**, until
  it is settled, and stops counting. The mark is the server's (`announcement.read_at`, `read_by`;
  `POST /api/blogs/{id}/announce/read` with `{ "seen": [{ "id", "updated_at", "post_revision" }] }`), so it holds
  across a reload and on the owner's other devices, and the Inbox's count is the server's `unread` (every unread one,
  not only the 50 listed).
- **Read means read as it is now.** A mark sends back each announcement as the Inbox showed it (its `updated_at` and
  its post's `post_revision`), and only one still exactly so is marked (`read_seen_at`, `read_revision`): nothing is
  marked read unseen, even when a write read its clock before the owner looked and landed after. Once read, it is
  unread again when the row changes (it failed, someone rewrote its words, the owner's own included, it waits again)
  or the post gets a new revision (the words it would post come from the post).
- One event per mark (`announcements_read`, on the blog, with the ids), so marking all read is one line in History.
- **Dismiss** is the existing decision for that state, named for it: **Don't announce** on a waiting or failed one
  (`cancelled`, kept with its history; Send on the post's page still sends it), **It's there** on an unconfirmed one
  and on Patreon (posted by hand). It's there on Patreon needs the post live: on a post taken down it shows disabled,
  saying so (`post_live` on each row).
- When the Inbox can't reach the server, it keeps what it showed and its count, and before it has shown anything it
  leaves the app's count alone; it never reads a failed call as "no announcements". A 404 (an editor, who doesn't
  announce) is the server's answer: none. Each blog's Inbox and count are its own: switching blogs starts it empty,
  and an answer for one blog never lands on another's count.
- Taking the post down (unpublish, trash) doesn't make a read announcement unread: it changes neither the row nor the
  post's revision. Its card then shows It's there disabled, saying the post isn't live.
- An agent's edit request that changes the shared picture ([social.md](social.md)) says so on its Inbox card
  ("Link preview: before → after"), like the title and summary.
- Patreon makes one entry per new post per Patreon account, on its first publication, never per sync or renewal:
  Patreon has no sync here. What decides whether a post makes one is the account's **announce new posts** switch and
  its sections, on the Announce screen.

## What it says

- By default: the post's **title**, then its **excerpt**, then the link, then the post's **tags** as hashtags where the
  network has them. When that doesn't fit the network's count, the tags go, then the excerpt.
- The **link card** is the post's title, excerpt, and the picture shared links show (the post's own first picture, else
  its card, [social.md](social.md)). The link is the post's address, with nothing added to it: no tracking parameters.
- The owner can write the text per account on the post's page, with the network's own count shown as they type. A
  text that doesn't fit is refused, never cut.
- **An agent can write it too**, with `write_announcement` (any level: it sends nothing). Text an agent wrote always
  waits for the owner's tap, even on a post the owner published: words under the owner's name are the owner's to send.
  Without text, the tool shows each account's announcement and how its network counts the current text.

## Judged when sent

A worker (`Blog__Announce__IntervalSeconds`, 15 s) takes what is due and checks, at that moment:

- the post is **still live** (taken down, trashed or back to draft: *skipped*, with the reason);
- the account is **still there and on** (removed: *cancelled*; turned off: *skipped*);
- the post is **in one of the account's sections**, when it is kept to some and the announcement is going out on its own
  (not: *skipped*, "The post isn't in a section this account announces.");
- the credentials open (*failed*: set the account up again).

Then it posts through `SocialPublisher` with the announcement's id as the key, so a retry never posts twice where the
network can be asked. What comes back:

| Result | The announcement | The owner |
| --- | --- | --- |
| Posted | **posted**, with the post's address on the network | the address on the post's page |
| The network asked to wait, or couldn't be reached | tried again after its wait, or after 1 min, 5 min, 30 min, 2 h, 12 h; then **failed** | — |
| Credentials refused | **failed**; the account shows the error | told (`announcement_failed`) |
| The network refused the post | **failed**, with the network's words | told |
| The answer was lost where the network can't be asked (a Discord or Slack webhook, Telegram, X; Mastodon after 50 min) | **unconfirmed** | told (`announcement_unconfirmed`): the owner looks, then taps **Send again** or **It's there** |

A failed announcement can be sent again by the owner. Every change writes an event.

## Acceptance criteria

**User use cases:**
- [ ] As an owner, I add my Bluesky account from the app, and my next published post appears there with its card,
      after the wait, without my doing anything else.
- [ ] As an owner, when an agent publishes on its own, I'm told, I read what will be posted, change it if I want, and
      tap Announce.
- [ ] As an owner, I see on a post's page where it was announced, with a link to each, and what failed and why.
- [ ] As an agent, I write the announcement for each network, see its count, and know the owner sends it.
- [ ] As an owner, I keep my Discord to my Echo of Dreams section from the Announce screen, and a Personal post doesn't
      go there while my Bluesky (kept to none) still gets it.
- [ ] As an owner, I see on the Posts list which networks each post went out on.
- [ ] As an owner, I add Threads and my Facebook Page from the Announce screen, and my next published post appears on
      both with its link's preview, after the wait; a month later Threads still posts (its token renewed itself).
- [ ] As an owner, I add Patreon, and each new post waits on its page with the words to copy; after I post them on
      Patreon and tap It's there, the Posts list shows Patreon on it.
- [ ] As an owner, I mark a Patreon announcement read, or all of them, from the Inbox; the count drops and stays down
      after a reload and on my phone; I dismiss one (Don't announce) or tap It's there without opening the post.
- [ ] As an owner, when my agent schedules a post, I see it in the Inbox, open it, tap Announce when it's live on each
      account, and when the schedule fires the announcements go out after the wait without my coming back.
- [ ] As an owner, a post in my Personal section doesn't show my Discord kept to Echo of Dreams among its accounts,
      until I open the "kept to other sections" button.

Behaviour, invariants and edges are checked by `AnnounceTests` (15), each rule turned off once to see a test fail; the
use cases wait for the live pass.

**Behaviour:**
- [x] A post the owner published is announced once per account after the wait; a second publication isn't.
- [x] A post an agent published on its own, or a schedule an agent set, waits for the owner's tap; nothing is sent until then.
- [x] Text an agent wrote waits for the owner's tap on any post.
- [x] A post taken down before its announcement is due is skipped, and nothing is sent.
- [x] A removed account's announcements are cancelled and its credentials deleted.
- [x] A lost answer from a network that can't be asked is unconfirmed, and neither retried nor sent again without the owner.
- [x] A rate limit waits the network's time; refused credentials fail and say so on the account.
- [x] The default text drops tags, then the excerpt, to fit; the owner's text that doesn't fit is refused when saved.
- [ ] An announcement approved before an agent's schedule fires goes out after the wait without a tap; one not approved waits.
- [ ] An agent's revision of the post after the approval voids it (`approval_void`, then `changed_after_approval`);
      approving again holds; an agent's words for the account take the approval back.
- [ ] An agent's edit in the wait after go-live stops an announcement its approval released; on a post the owner
      scheduled, the approval is moot and an edit in the wait still goes out, as without one.
- [ ] A writer's edit after the approval voids it; a writer's session can't approve.
- [ ] An approval from a page whose revision or words are out of date is refused, and nothing is approved.
- [ ] Taking back an approval restores the row: one the approval made reads as none (an account kept to other sections
      stays out), a cancelled one stays cancelled; the owner's words set back to the default still announce.
- [ ] An approved account kept to other sections still goes out (the owner's own call).
- [ ] Approving is refused on a live post, a post that was live before, and Patreon.
- [ ] The Inbox's `ahead` names scheduled posts with announcements that would still wait, and drops them once approved or live.
- [ ] An account kept to a section announces only new posts in it; one kept to none announces every post; a foreign id is refused.
- [ ] A section set after an announcement was scheduled skips it when due; the owner's Send still goes out.
- [ ] An account kept to sections that are all unmarked announces nothing on its own and says so (`scope_lost`).
- [ ] The post list names only posted announcements, with each network and address.
- [ ] A new post goes to Threads (a text container with the link as `link_attachment`, published, its permalink) and to
      a Facebook Page (the feed, with the link, its permalink_url); a Page id is digits; a short token is refused.
- [ ] A Threads token is renewed once it is a week old and the next post uses the new one; one Threads refuses is said
      on the account.
- [ ] Patreon needs no credentials, takes only a patreon.com page, one per blog; its announcement always waits with
      the link in its words; Announce is refused; It's there marks it posted.

**Invariants:**
- [x] No agent path sends, schedules, cancels or marks an announcement, or adds or changes an account.
- [x] Credentials are never returned by any API and are sealed at rest.
- [x] An account never announces a post published before it was added, unless the owner sends it by hand.
- [x] The link has no tracking parameters.

**Edges:**
- [x] Without the master key the screen says what to set; nothing can be added; the rest of the blog works.
- [x] A blog with no public address (no `Blog__PublicUrl` and no hosting domain) fails an announcement with that reason.
