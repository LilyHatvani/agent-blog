using System.Text.Json;
using AgentBlog.Auth;
using AgentBlog.Database;
using AgentBlog.Posts;
using AgentBlog.Public;
using AgentKit.Channels;
using AgentKit.Social;

namespace AgentBlog.Announce;

/// <summary>One announcement as the owner and the worker see it.</summary>
public sealed class AnnouncementRow
{
    public Guid Id { get; set; }
    public Guid BlogId { get; set; }
    public Guid PostId { get; set; }
    public Guid AccountId { get; set; }
    public string State { get; set; } = "";
    public string? WhyWaiting { get; set; }
    public string? Text { get; set; }
    public string? TextBy { get; set; }
    public string? TextByLabel { get; set; }
    public DateTime? DueAt { get; set; }
    public int Attempts { get; set; }
    public bool ResendUnconfirmed { get; set; }
    public string? RemoteUrl { get; set; }
    public string? Error { get; set; }
    public string[] Notes { get; set; } = [];
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
    public DateTime? SentAt { get; set; }
    /// <summary>When the owner approved it ahead, before the post was live (docs/specs/announce.md § Approved ahead).</summary>
    public DateTime? ApprovedAt { get; set; }
    /// <summary>An agent revised the post after that approval, so it no longer holds.</summary>
    public bool ApprovalVoid { get; set; }
    /// <summary>The owner marked it read in the Inbox, and it hasn't changed since (docs/specs/announce.md § In the Inbox).</summary>
    public bool Read { get; set; }
}

/// <summary>What a post and its blog are when an announcement is built, read fresh each time. A class: Dapper can't pass a <c>text[]</c> to a constructor.</summary>
public sealed class PostFacts
{
    public Guid Id { get; set; }
    public Guid BlogId { get; set; }
    public string Slug { get; set; } = "";
    public string Status { get; set; } = "";
    public string Title { get; set; } = "";
    public string Excerpt { get; set; } = "";
    public string BodyMd { get; set; } = "";

    /// <summary>The picture its shared link shows (docs/specs/social.md): <c>auto</c> or <c>card</c>.</summary>
    public string ShareImage { get; set; } = Posts.PostService.ShareAuto;
    public DateTime? PublishedAt { get; set; }
    public string BlogSlug { get; set; } = "";
    public string BlogTitle { get; set; } = "";
    public string Theme { get; set; } = "";
    public bool Hidden { get; set; }
    public string[] Tags { get; set; } = [];
    /// <summary>Who set the post's schedule, while it is scheduled.</summary>
    public string? ScheduledBy { get; set; }
    public DateTime? PublishAt { get; set; }
    /// <summary>The revision these facts were read from: the words an announcement built from them carries.</summary>
    public Guid RevisionId { get; set; }
    public int RevisionNumber { get; set; }
}

/// <summary>An announcement's text as a network would send it, for the editor and the agent.</summary>
public sealed record Composed(string Text, int Length, int MaxLength, string Unit, IReadOnlyList<string> Problems, bool IsDefault);

/// <summary>
/// Announcing new posts (docs/specs/announce.md). One pass reads the event log and makes an announcement per account
/// for each post's first publication: scheduled after the blog's wait when the owner vouched for the post, waiting for
/// the owner's tap when an agent published it on its own or wrote its text. Another pass sends what is due, judging it
/// at that moment (the post still live, the account still there), through AgentKit.Social with the announcement row as
/// the ledger, so a retry never posts twice where the network can be asked. Every change writes an event.
/// </summary>
public sealed class Announcer(Db db, SocialAccounts accounts, SearchPing urls, Theme theme, TimeProvider clock, ILogger<Announcer> log)
{
    public const int DefaultDelayMinutes = 10;
    public const int MaxDelayMinutes = 24 * 60;
    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(10);

    public static readonly string[] OpenStates = ["draft", "waiting", "scheduled", "failed", "unconfirmed"];

    /// <summary>
    /// SQL: <c>{a}</c> is a row an approval alone made, whose approval was taken back (<c>approved_from</c> 'none'): it
    /// reads and announces as no row at all (the app role has no DELETE on announcement).
    /// </summary>
    // Never NULL (approved_from is NULL on every ordinary row): NOT EmptyDraft must be true for them, not unknown.
    private static string EmptyDraft(string a) =>
        $"({a}.state = 'draft' AND {a}.approved_at IS NULL AND {a}.approved_from IS NOT DISTINCT FROM 'none')";

    /// <summary>The approval columns cleared: the owner's own tap, a cancel, or an approval that wasn't what released it.</summary>
    private const string ClearApproval = "approved_at = NULL, approved_by = NULL, approved_revision = NULL, approved_from = NULL";

    private static readonly string SelectRow = $"""
        SELECT a.id, a.blog_id, a.post_id, a.account_id, CASE WHEN {EmptyDraft("a")} THEN 'none' ELSE a.state END AS state, a.why_waiting, a.text, a.text_by,
               CASE WHEN a.text_by IS NULL THEN NULL ELSE actor_label(a.text_by) END AS text_by_label, a.due_at, a.attempts,
               a.resend_unconfirmed, a.remote_url, a.error, a.notes, a.created_at, a.updated_at, a.sent_at,
               a.approved_at, (a.approved_at IS NOT NULL AND {ApprovalVoided("a")}) AS approval_void,
               {ReadSql("a")} AS read
        FROM announcement a
        """;

    /// <summary>
    /// SQL: an approval the owner gave ahead no longer holds, because someone other than the approver (an agent, a writer,
    /// an editor, a restore) saved a revision of the post after the one the owner saw (<c>{a}.approved_revision</c>), up to
    /// revision <paramref name="upTo"/> (the one about to be sent, or the current one when null): the owner approved words
    /// that have changed under them. Words anyone else writes for the account clear the approval when they are saved
    /// (<see cref="WriteAsync"/>). Judged by revision number, never by clock.
    /// </summary>
    private static string ApprovalVoided(string a, string? upTo = null) => $"""
        EXISTS (SELECT 1 FROM post_revision r WHERE r.post_id = {a}.post_id AND r.number > {a}.approved_revision
                {(upTo is null ? "" : $"AND r.number <= {upTo}")} AND r.actor IS DISTINCT FROM {a}.approved_by)
        """;

    // ------------------------------------------------------------------------------------------------ making them

    private sealed record Published(long Id, Guid BlogId, Guid PostId, string Actor, string? ScheduledBy, DateTime At);

    private sealed record Target(Guid AccountId, Guid? AnnouncementId, string? TextBy, string Network, bool AskedAhead, bool ApprovedAhead);

    /// <summary>
    /// Who vouched for a publication: the owner when an account published it (directly or by approving the request) or
    /// a schedule an account set; otherwise an agent on its own.
    /// </summary>
    public static bool OwnerVouched(string actor, string? scheduledBy) =>
        actor.StartsWith("account:", StringComparison.Ordinal)
        || (actor == Actors.System && scheduledBy is { } s && s.StartsWith("account:", StringComparison.Ordinal));

    /// <summary>One pass over new <c>post_published</c> events. Returns how many announcements it made.</summary>
    public async Task<int> CreatePassAsync(CancellationToken ct)
    {
        var events = await db.OperationalAsync<List<Published>>(async tx =>
        {
            var from = await tx.One<long>("SELECT last_event_id FROM notify_cursor WHERE name = 'announce' FOR UPDATE");
            var page = (await tx.Query<(long Id, string Kind, bool Imported)>(
                "SELECT id, kind, imported FROM event WHERE id > @from ORDER BY id LIMIT 1000", new { from })).ToList();
            if (page.Count == 0) return [];
            // An imported publication was announced (or not) where it happened: never again here.
            var ids = page.Where(e => e.Kind == "post_published" && !e.Imported).Select(e => e.Id).ToArray();
            // Only a post's first publication: an earlier post_published for the same post means it was announced (or
            // could have been) then.
            var found = ids.Length == 0 ? [] : (await tx.Query<Published>("""
                SELECT e.id, e.blog_id, e.target_id AS post_id, e.actor, e.payload->>'scheduled_by' AS scheduled_by, e.at
                FROM event e
                WHERE e.id = ANY (@ids)
                  AND NOT EXISTS (SELECT 1 FROM event f WHERE f.target_type = 'post' AND f.target_id = e.target_id
                                  AND f.kind IN ('post_published', 'post_imported') AND f.id < e.id)
                ORDER BY e.id
                """, new { ids })).ToList();
            await tx.Exec("UPDATE notify_cursor SET last_event_id = @last WHERE name = 'announce'", new { last = page[^1].Id });
            return found;
        }, ct);

        var made = 0;
        foreach (var e in events)
            made += await db.WriteAsync(async tx =>
            {
                var vouched = OwnerVouched(e.Actor, e.ScheduledBy);
                var delay = await tx.One<int?>("SELECT (settings->>'announce_delay_minutes')::int FROM blog WHERE id = @BlogId", e) ?? DefaultDelayMinutes;
                var now = clock.GetUtcNow();
                var due = new DateTimeOffset(DateTime.SpecifyKind(e.At, DateTimeKind.Utc)).AddMinutes(Math.Clamp(delay, 0, MaxDelayMinutes));
                // Accounts that announce new posts, were there when it went live, and announce this post's section (an
                // account kept to sections takes only posts in one of them); a draft the owner or an agent wrote for any
                // account (auto or not, in its sections or not) turns into an announcement too.
                var targets = await tx.Query<Target>($"""
                    SELECT s.id AS account_id, a.id AS announcement_id, a.text_by, s.network,
                           a.approved_at IS NOT NULL AS asked_ahead,
                           (a.approved_at IS NOT NULL AND NOT {ApprovalVoided("a")}) AS approved_ahead
                    FROM social_account s
                    LEFT JOIN announcement a ON a.account_id = s.id AND a.post_id = @PostId
                    WHERE s.blog_id = @BlogId AND s.removed_at IS NULL AND s.enabled
                      AND ((s.auto AND s.created_at <= @At AND (a.id IS NULL OR {EmptyDraft("a")}) AND {InScope("s", "@PostId")})
                           OR (a.state = 'draft' AND NOT {EmptyDraft("a")}))
                    """, e);
                var count = 0;
                foreach (var t in targets)
                {
                    var (accountId, existing, network) = (t.AccountId, t.AnnouncementId, t.Network);
                    var agentText = t.TextBy is not null && !t.TextBy.StartsWith("account:", StringComparison.Ordinal);
                    // Patreon can't be posted to: its announcement always waits for the owner to copy it there. What would
                    // wait for the owner's tap goes out after the wait when the owner approved it ahead and nothing an
                    // agent did since voids that; a voided approval waits, saying so.
                    var (state, why) = network == "patreon" ? ("waiting", "manual")
                        : !vouched ? ("waiting", "agent_published") : agentText ? ("waiting", "agent_text") : ("scheduled", (string?)null);
                    if (state == "waiting" && why != "manual" && t.AskedAhead)
                        (state, why) = t.ApprovedAhead ? ("scheduled", null) : ("waiting", "changed_after_approval");
                    // Approved ahead is the owner's own call for this account, as their Send is: it goes out whatever the
                    // account's sections say when it is due.
                    var byOwner = t.ApprovedAhead && network != "patreon";
                    // The approval stays on the row only where it is what released the announcement: then the send judges
                    // it again (an agent's edit in the wait voids it). Where the post went out on its own anyway (the
                    // owner's schedule, no agent words), it is moot and cleared, so approving never makes a post stricter.
                    var keepApproval = state == "scheduled" && t.ApprovedAhead && network != "patreon"
                        && (!vouched || agentText);
                    var id = existing ?? Guid.CreateVersion7();
                    if (existing is null)
                        await tx.Exec("""
                            INSERT INTO announcement (id, blog_id, post_id, account_id, state, why_waiting, due_at, created_at, updated_at)
                            VALUES (@id, @BlogId, @PostId, @accountId, @state, @why, @due, @now, @now)
                            """, new { id, e.BlogId, e.PostId, accountId, state, why, due = state == "scheduled" ? due : (DateTimeOffset?)null, now });
                    else
                        await tx.Exec("""
                            UPDATE announcement SET state = @state, why_waiting = @why, due_at = @due, by_owner = by_owner OR @byOwner, updated_at = @now,
                                approved_from = NULL,
                                approved_at = CASE WHEN @keepApproval THEN approved_at END,
                                approved_by = CASE WHEN @keepApproval THEN approved_by END,
                                approved_revision = CASE WHEN @keepApproval THEN approved_revision END
                            WHERE id = @id
                            """, new { id, state, why, due = state == "scheduled" ? due : (DateTimeOffset?)null, byOwner, keepApproval, now });
                    await tx.Event(new EventRow(e.BlogId, "announcement", id, state == "waiting" ? "announcement_waiting" : "announcement_scheduled",
                        Actors.System, new { post = e.PostId, account = accountId, why, due = state == "scheduled" ? due : (DateTimeOffset?)null,
                            approved_ahead = t.AskedAhead ? t.ApprovedAhead : (bool?)null }), now);
                    count++;
                }
                return count;
            }, ct);
        return made;
    }

    // ------------------------------------------------------------------------------------------------ what it says

    public Task<PostFacts?> PostAsync(Guid blogId, Guid postId, CancellationToken ct) => db.ReadAsync(tx => tx.One<PostFacts>("""
        SELECT p.id, p.blog_id, p.slug, p.status, r.title, r.excerpt, r.body_md, r.share_image, p.published_at, b.slug AS blog_slug, b.title AS blog_title,
               coalesce(b.settings->>'theme', '') AS theme, b.hidden_at IS NOT NULL AS hidden,
               ARRAY(SELECT t.name FROM term t WHERE t.id = ANY (r.term_ids) AND t.kind = 'tag' ORDER BY lower(t.name)) AS tags,
               p.scheduled_by, p.publish_at, r.id AS revision_id, r.number AS revision_number
        FROM post p JOIN post_revision r ON r.id = p.current_revision_id JOIN blog b ON b.id = p.blog_id
        WHERE p.blog_id = @blogId AND p.id = @postId
        """, new { blogId, postId }), ct);

    /// <summary>The post's public address, or null when this server doesn't know its own.</summary>
    public string? LinkOf(PostFacts p) => urls.UrlOf(p.BlogSlug) is { } blog ? $"{blog}posts/{Uri.EscapeDataString(p.Slug)}" : null;

    /// <summary>
    /// The post as <paramref name="channel"/> would send it: <paramref name="text"/> when someone wrote it, else the
    /// default (title, excerpt, tags), dropping the tags and then the excerpt until it fits.
    /// </summary>
    public async Task<(SocialPost Post, Composed Composed)> BuildAsync(ISocialChannel channel, PostFacts p, string? text, Guid announcementId, CancellationToken ct)
    {
        var url = LinkOf(p);
        var link = url is null ? null : new Uri(url);
        var published = p.PublishedAt ?? clock.GetUtcNow().UtcDateTime;
        var excerpt = p.Excerpt.Length > 0 ? p.Excerpt : Markdown.ToPlainText(p.BodyMd, 200);
        LinkCard? card = null;
        if (link is not null && urls.UrlOf(p.BlogSlug) is { } blogUrl)
        {
            var image = await Social.PostImageAsync(db, p.BlogId, p.BlogTitle, Social.CardTheme(theme, p.Theme), blogUrl, p.Slug,
                p.Title, p.BodyMd, published, p.ShareImage, ct);
            card = new LinkCard
            {
                Title = p.Title,
                Description = excerpt,
                ImageUrl = new Uri(image.Url),
                ImageAlt = image.Alt.Length > 0 ? image.Alt : p.Title,
                Footer = p.BlogTitle,
                PublishedAt = new DateTimeOffset(DateTime.SpecifyKind(published, DateTimeKind.Utc)),
            };
        }
        var key = $"announcement:{announcementId:D}";
        SocialPost Make(string words, IReadOnlyList<string> tags) =>
            new() { Text = words, Link = link, Card = card, Tags = tags, IdempotencyKey = key };

        if (text is not null)
        {
            var own = Make(text, []);
            return (own, From(channel.Compose(own), false));
        }
        if (channel.Network == "email")
        {
            // The email's heading is the title already: its default words are the excerpt, else the post's opening.
            var email = Make(excerpt.Length > 0 ? excerpt : p.Title, []);
            return (email, From(channel.Compose(email), true));
        }
        var withExcerpt = p.Excerpt.Length > 0 ? $"{p.Title}\n\n{p.Excerpt}" : p.Title;
        SocialPost? last = null;
        foreach (var candidate in new[] { Make(withExcerpt, p.Tags), Make(withExcerpt, []), Make(p.Title, []) })
        {
            last = candidate;
            var c = channel.Compose(candidate);
            if (c.Fits) return (candidate, From(c, true));
        }
        return (last!, From(channel.Compose(last!), true));
    }

    private static Composed From(SocialComposition c, bool isDefault) => new(c.Text, c.Length, c.MaxLength, c.Unit, c.Problems, isDefault);

    // ------------------------------------------------------------------------------------------------ sending them

    /// <summary>One pass over what is due at <paramref name="now"/>. Returns the ids it took.</summary>
    public async Task<IReadOnlyList<Guid>> SendPassAsync(DateTimeOffset now, CancellationToken ct)
    {
        // A lease, so two replicas (or a slow send) don't take the same row; a crashed send comes round again after it,
        // and the ledger then resumes its attempt rather than starting a new one.
        var due = await db.OperationalAsync(async tx => (await tx.Query<Guid>("""
            UPDATE announcement SET lease_until = @until
            WHERE id IN (SELECT id FROM announcement
                         WHERE state = 'scheduled' AND due_at <= @now AND (lease_until IS NULL OR lease_until < @now)
                         ORDER BY due_at LIMIT 20 FOR UPDATE SKIP LOCKED)
            RETURNING id
            """, new { now, until = now + Lease })).ToList(), ct);
        foreach (var id in due)
        {
            try { await SendOneAsync(id, ct); }
            catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                log.LogWarning(e, "Announcement {Id} failed to send; it comes round again after its lease.", id);
            }
        }
        return due;
    }

    /// <summary>
    /// SQL: the account <paramref name="s"/> announces post <paramref name="post"/> by its sections: it isn't kept to any,
    /// or the post's current revision is in one of its sections that is still a section. Kept to sections that are all
    /// gone, it announces nothing on its own (it fails closed: these are public accounts, and X charges per post).
    /// </summary>
    private static string InScope(string s, string post) => $"""
        (cardinality({s}.section_ids) = 0 OR EXISTS (
            SELECT 1 FROM post p JOIN post_revision r ON r.id = p.current_revision_id
            JOIN term t ON t.blog_id = p.blog_id AND t.id = ANY (r.term_ids)
            WHERE p.id = {post} AND t.id = ANY ({s}.section_ids) AND t.kind = 'category' AND t.section IS NOT NULL))
        """;

    private sealed record Sending(Guid Id, Guid BlogId, Guid PostId, Guid AccountId, string State, string? Text, int Attempts, bool ResendUnconfirmed,
        bool AccountRemoved, bool AccountEnabled, string? TextBy, bool ByOwner, bool InScope, int? ApprovedRevision);

    private async Task SendOneAsync(Guid id, CancellationToken ct)
    {
        var a = await db.ReadAsync(tx => tx.One<Sending>($"""
            SELECT a.id, a.blog_id, a.post_id, a.account_id, a.state, a.text, a.attempts, a.resend_unconfirmed,
                   s.removed_at IS NOT NULL AS account_removed, s.enabled AS account_enabled, a.text_by, a.by_owner,
                   {InScope("s", "a.post_id")} AS in_scope, a.approved_revision
            FROM announcement a JOIN social_account s ON s.id = a.account_id WHERE a.id = @id
            """, new { id }), ct);
        if (a is null || a.State != "scheduled") return;

        // Judged now, not when it was made.
        if (a.AccountRemoved) { await EndAsync(a, "cancelled", "The account was removed.", ct); return; }
        if (!a.AccountEnabled) { await EndAsync(a, "skipped", "The account is turned off.", ct); return; }
        // An announcement going out on its own (not one the owner tapped Send on, not words someone wrote for this account)
        // follows the account's sections as they stand now: a section changed since it was scheduled counts.
        if (!a.ByOwner && a.TextBy is null && !a.InScope)
        {
            await EndAsync(a, "skipped", "The post isn't in a section this account announces.", ct);
            return;
        }
        var post = await PostAsync(a.BlogId, a.PostId, ct);
        if (post is null || post.Status != "live") { await EndAsync(a, "skipped", "The post isn't live any more.", ct); return; }
        if (post.Hidden) { await EndAsync(a, "skipped", "The blog is hidden.", ct); return; }
        // Released by an approval given ahead: it holds only for the words the owner saw. Judged against the very revision
        // these words are built from, so an edit by anyone else in the wait (the agent fixing a typo after go-live) stops it.
        if (a.ApprovedRevision is not null && await db.ReadAsync(tx => tx.One<bool>(
                $"SELECT {ApprovalVoided("a", "@upTo")} FROM announcement a WHERE a.id = @id", new { id, upTo = post.RevisionNumber }), ct))
        {
            var now = clock.GetUtcNow();
            await db.WriteAsync(async tx =>
            {
                var changed = await tx.Exec($"""
                    UPDATE announcement SET state = 'waiting', why_waiting = 'changed_after_approval', due_at = NULL, lease_until = NULL,
                        {ClearApproval}, updated_at = @now
                    WHERE id = @id AND state = 'scheduled'
                    """, new { id, now });
                if (changed == 1)
                    await tx.Event(new EventRow(a.BlogId, "announcement", id, "announcement_waiting", Actors.System,
                        new { post = a.PostId, account = a.AccountId, why = "changed_after_approval" }), now);
                return 0;
            }, ct);
            return;
        }
        if (LinkOf(post) is null)
        {
            await EndAsync(a, "failed", "This server doesn't know its public address: set Blog__PublicUrl (or a hosting domain).", ct);
            return;
        }
        var account = await accounts.GetAsync(a.BlogId, a.AccountId, ct);
        var channel = account is null ? null : await accounts.ChannelAsync(account, ct);
        if (channel is null)
        {
            await EndAsync(a, "failed", "The account's credentials don't open: remove it and add it again.", ct, accountError: true);
            return;
        }

        var (socialPost, composed) = await BuildAsync(channel, post, a.Text, a.Id, ct);
        if (composed.Problems.Count > 0)
        {
            await EndAsync(a, "failed", Cut(string.Join(" ", composed.Problems)), ct);
            return;
        }
        SocialPostResult result;
        try
        {
            result = await new SocialPublisher(new AnnouncementLedger(db)).PostAsync(channel, socialPost, a.ResendUnconfirmed, ct);
        }
        catch (InvalidOperationException e)
        {
            // The ledger holds an attempt for another channel id: the account's network identity changed under it.
            await EndAsync(a, "failed", Cut(e.Message), ct);
            return;
        }
        await RecordAsync(a, result, ct);
    }

    private Task RecordAsync(Sending a, SocialPostResult result, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        return db.WriteAsync(async tx =>
        {
            if (result.Posted)
            {
                await tx.Exec("""
                    UPDATE announcement SET state = 'posted', remote_url = @url, error = NULL, notes = @notes, sent_at = @now, updated_at = @now,
                        lease_until = NULL, resend_unconfirmed = false
                    WHERE id = @Id
                    """, new { a.Id, url = result.PostUrl?.AbsoluteUri, notes = result.Notes.Select(Cut).ToArray(), now });
                await tx.Exec("UPDATE social_account SET last_error = NULL, failing_since = NULL WHERE id = @AccountId", a);
                await tx.Event(new EventRow(a.BlogId, "announcement", a.Id, "announcement_posted", Actors.System,
                    new { post = a.PostId, account = a.AccountId, url = result.PostUrl?.AbsoluteUri }), now);
                return 0;
            }
            var f = result.Failure!;
            var message = Cut(f.Message);
            switch (f.Kind)
            {
                case SocialFailureKind.RateLimited or SocialFailureKind.Transient:
                    var attempts = a.Attempts + 1;
                    if (Retries.Next(attempts, f.RetryAfter) is { } wait)
                    {
                        await tx.Exec("""
                            UPDATE announcement SET attempts = @attempts, due_at = @due, error = @message, updated_at = @now, lease_until = NULL
                            WHERE id = @Id
                            """, new { a.Id, attempts, due = now + wait, message, now });
                        await tx.Event(new EventRow(a.BlogId, "announcement", a.Id, "announcement_retrying", Actors.System,
                            new { attempts, after_seconds = (int)wait.TotalSeconds, reason = message }), now);
                        return 0;
                    }
                    await Fail(tx, a, "failed", $"Gave up after {attempts} tries: {message}", now, accountError: false);
                    return 0;
                case SocialFailureKind.Unconfirmed:
                    await Fail(tx, a, "unconfirmed", message, now, accountError: false);
                    return 0;
                default:
                    await Fail(tx, a, "failed", message, now, accountError: f.Kind == SocialFailureKind.Auth);
                    return 0;
            }
        }, ct);
    }

    private Task EndAsync(Sending a, string state, string reason, CancellationToken ct, bool accountError = false)
    {
        var now = clock.GetUtcNow();
        return db.WriteAsync(async tx => { await Fail(tx, a, state, reason, now, accountError); return 0; }, ct);
    }

    private static async Task Fail(Tx tx, Sending a, string state, string reason, DateTimeOffset now, bool accountError)
    {
        await tx.Exec("""
            UPDATE announcement SET state = @state, error = @reason, updated_at = @now, lease_until = NULL, resend_unconfirmed = false WHERE id = @Id
            """, new { a.Id, state, reason, now });
        if (accountError)
            await tx.Exec("UPDATE social_account SET last_error = @reason, failing_since = coalesce(failing_since, @now) WHERE id = @AccountId",
                new { a.AccountId, reason, now });
        var kind = state switch
        {
            "unconfirmed" => "announcement_unconfirmed",
            "skipped" => "announcement_skipped",
            "cancelled" => "announcement_cancelled",
            _ => "announcement_failed",
        };
        await tx.Event(new EventRow(a.BlogId, "announcement", a.Id, kind, Actors.System, new { post = a.PostId, account = a.AccountId, reason }), now);
    }

    private static string Cut(string s) => s.Length <= 500 ? s : XmlText.Cut(s, 499) + "…";

    // ------------------------------------------------------------------------------------------------ reading them

    public Task<IReadOnlyList<AnnouncementRow>> ForPostAsync(Guid blogId, Guid postId, CancellationToken ct) => db.ReadAsync(async tx =>
        (IReadOnlyList<AnnouncementRow>)[.. await tx.Query<AnnouncementRow>($"{SelectRow} WHERE a.blog_id = @blogId AND a.post_id = @postId",
            new { blogId, postId })], ct);

    /// <summary>Where each of these posts has been announced: one row per posted announcement, its network and address there.</summary>
    public Task<IReadOnlyList<PostedRow>> PostedForAsync(Guid blogId, IReadOnlyCollection<Guid> postIds, CancellationToken ct) =>
        postIds.Count == 0 ? Task.FromResult<IReadOnlyList<PostedRow>>([]) : db.ReadAsync(async tx =>
        (IReadOnlyList<PostedRow>)[.. await tx.Query<PostedRow>("""
            SELECT a.post_id, s.network, a.remote_url FROM announcement a
            JOIN social_account s ON s.blog_id = a.blog_id AND s.id = a.account_id
            WHERE a.blog_id = @blogId AND a.post_id = ANY(@ids) AND a.state = 'posted'
            ORDER BY a.sent_at NULLS LAST, s.network
            """, new { blogId, ids = postIds.ToArray() })], ct);

    public sealed record PostedRow(Guid PostId, string Network, string? RemoteUrl);

    /// <summary>The accounts that announce this post by their sections as they stand: kept to none, or to one it is in.</summary>
    public Task<IReadOnlySet<Guid>> InScopeAccountsAsync(Guid blogId, Guid postId, CancellationToken ct) => db.ReadAsync(async tx =>
        (IReadOnlySet<Guid>)(await tx.Query<Guid>($"""
            SELECT s.id FROM social_account s WHERE s.blog_id = @blogId AND s.removed_at IS NULL AND {InScope("s", "@postId")}
            """, new { blogId, postId })).ToHashSet(), ct);

    /// <summary>A scheduled post whose announcements would wait for the owner when it goes live, unless approved ahead.</summary>
    public sealed record AheadRow(Guid PostId, string Title, DateTime PublishAt, int Accounts);

    /// <summary>
    /// Scheduled posts (never live before) with announcements that would wait for the owner's tap when the post goes live:
    /// an account that would announce it on its own when an agent set the schedule, or words an agent wrote, with no
    /// approval given ahead that still holds. Patreon is left out: it waits for the owner whatever happens.
    /// </summary>
    public Task<IReadOnlyList<AheadRow>> AheadAsync(Guid blogId, CancellationToken ct) => db.ReadAsync(async tx =>
        (IReadOnlyList<AheadRow>)[.. await tx.Query<AheadRow>($"""
            SELECT p.id AS post_id, r.title, p.publish_at, count(*)::int AS accounts
            FROM post p
            JOIN post_revision r ON r.id = p.current_revision_id
            JOIN social_account s ON s.blog_id = p.blog_id AND s.removed_at IS NULL AND s.enabled AND s.network <> 'patreon'
            LEFT JOIN announcement a ON a.post_id = p.id AND a.account_id = s.id
            WHERE p.blog_id = @blogId AND p.status = 'scheduled' AND p.published_at IS NULL
              AND NOT EXISTS (SELECT 1 FROM event f WHERE f.target_type = 'post' AND f.target_id = p.id AND f.kind IN ('post_published', 'post_imported'))
              AND (
                    ((a.id IS NULL OR {EmptyDraft("a")}) AND s.auto AND p.scheduled_by NOT LIKE 'account:%' AND {InScope("s", "p.id")})
                 OR (a.state = 'draft' AND NOT {EmptyDraft("a")} AND (p.scheduled_by NOT LIKE 'account:%' OR a.text_by NOT LIKE 'account:%')
                     AND (a.approved_at IS NULL OR {ApprovalVoided("a")})))
            GROUP BY p.id, r.title, p.publish_at
            ORDER BY p.publish_at
            LIMIT 50
            """, new { blogId })], ct);

    public Task<IReadOnlyList<AnnouncementRow>> WaitingAsync(Guid blogId, CancellationToken ct) => db.ReadAsync(async tx =>
        (IReadOnlyList<AnnouncementRow>)[.. await tx.Query<AnnouncementRow>(
            $"{SelectRow} WHERE a.blog_id = @blogId AND a.state IN {NeedsOwner} ORDER BY {ReadSql("a")}, a.updated_at DESC LIMIT 50",
            new { blogId })], ct);

    /// <summary>The states that need the owner: the Inbox's announcements.</summary>
    private const string NeedsOwner = "('waiting', 'unconfirmed', 'failed')";

    /// <summary>
    /// Read: marked read, and nothing changed since: the row is at the version the owner saw (a failure, new words,
    /// waiting again change it) and the post at the revision it was then (the words it would post come from the post).
    /// </summary>
    private static string ReadSql(string a) => $"""
        coalesce({a}.read_seen_at = {a}.updated_at
                 AND {a}.read_revision = (SELECT rp.current_revision_id FROM post rp WHERE rp.id = {a}.post_id), false)
        """;

    /// <summary>How many announcements need the owner and aren't read: the Inbox's count, every one (the list stops at 50).</summary>
    public Task<int> UnreadAsync(Guid blogId, CancellationToken ct) => db.ReadAsync(tx => tx.One<int>(
        $"SELECT count(*)::int FROM announcement a WHERE a.blog_id = @blogId AND a.state IN {NeedsOwner} AND NOT {ReadSql("a")}", new { blogId }), ct);

    /// <summary>What the owner saw of one announcement in the Inbox: its version (updated_at) and its post's revision.</summary>
    public sealed record Seen(Guid Id, DateTime UpdatedAt, Guid Revision);

    /// <summary>
    /// The owner marks announcements in the Inbox read, each only if it is still exactly as they saw it (the row's
    /// updated_at and the post's revision the Inbox showed): one that changed since, even by a write that read its clock
    /// before the owner looked and landed after, stays unread, so nothing is marked read unseen. Only this blog's, only
    /// ones that need the owner, only ones not read already. One event for the lot. Returns the ids it marked.
    /// </summary>
    public Task<int> MarkReadAsync(Actor owner, IReadOnlyList<Seen> seen, CancellationToken ct) => db.WriteAsync(async tx =>
    {
        if (!owner.IsOwner || seen.Count == 0) return 0;
        var now = clock.GetUtcNow();
        var marked = (await tx.Query<Guid>($"""
            UPDATE announcement a SET read_at = @now, read_by = @Value, read_seen_at = a.updated_at, read_revision = p.current_revision_id
            FROM post p, unnest(@ids::uuid[], @versions::timestamptz[], @revisions::uuid[]) AS m(id, version, revision)
            WHERE a.id = m.id AND p.id = a.post_id AND a.blog_id = @BlogId AND a.state IN {NeedsOwner} AND NOT {ReadSql("a")}
              AND a.updated_at = m.version AND p.current_revision_id = m.revision
            RETURNING a.id
            """, new
        {
            owner.BlogId, owner.Value, now,
            ids = seen.Select(x => x.Id).ToArray(),
            versions = seen.Select(x => DateTime.SpecifyKind(x.UpdatedAt, DateTimeKind.Utc)).ToArray(),
            revisions = seen.Select(x => x.Revision).ToArray(),
        })).ToArray();
        if (marked.Length > 0)
            await tx.Event(new EventRow(owner.BlogId, "blog", owner.BlogId, "announcements_read", owner.Value,
                new { announcements = marked }), now);
        return marked.Length;
    }, ct);

    // ------------------------------------------------------------------------------------------------ the owner's and the agent's hands

    /// <summary>
    /// Sets the text of a post's announcement to <paramref name="text"/> (null: back to the default), writing the row as a
    /// draft when there is none yet. Text an agent writes makes a scheduled announcement wait for the owner's tap.
    /// Refused, with the network's reasons, when it doesn't fit; refused when the announcement is past changing; a
    /// writer (or their agent) on someone else's post is refused, and nothing changes.
    /// </summary>
    public async Task<(AnnouncementRow? Row, Composed? Composed, string? Error)> WriteAsync(Actor actor, Guid postId, Guid accountId, string? text, CancellationToken ct)
    {
        text = text?.Trim();
        if (text is { Length: 0 }) text = null;
        if (text is { Length: > 5000 }) return (null, null, "An announcement is at most 5000 characters before the network's own limit.");
        if (!actor.IsOwner && text is null) return (null, null, "Write the text: only the owner sets an announcement back to the default.");
        var post = await PostAsync(actor.BlogId, postId, ct);
        if (post is null || post.Status == "trash") return (null, null, "No such post.");
        var account = await accounts.GetAsync(actor.BlogId, accountId, ct);
        if (account is null) return (null, null, "No such account.");
        var channel = await accounts.ChannelAsync(account, ct);
        if (channel is null) return (null, null, "The account's credentials don't open: the owner sets it up again.");
        var existing = (await ForPostAsync(actor.BlogId, postId, ct)).FirstOrDefault(r => r.AccountId == accountId);
        if (existing is { State: "posted" or "skipped" or "cancelled" or "unconfirmed" })
            return (null, null, $"That announcement is {existing.State}: its text can't change now.");
        var id = existing?.Id ?? Guid.CreateVersion7();
        var (_, composed) = await BuildAsync(channel, post, text, id, ct);
        if (text is not null && !composed.Fits()) return (null, composed, string.Join(" ", composed.Problems));

        var now = clock.GetUtcNow();
        var refusal = await db.WriteAsync<string?>(async tx =>
        {
            // A writer, and a writer's agent, write announcements only on the writer's own posts
            // (docs/specs/members.md), the same rule as every other post change.
            if (actor.Role == Roles.Writer && actor.AccountId is { } personId && !await tx.One<bool>(PostService.IsOwnPostSql, new { postId, personId }))
                return actor.IsPerson
                    ? "A writer changes only their own posts; this one is someone else's."
                    : "You're a writer's agent: you change only your writer's posts (theirs or ones you started), and this one is someone else's.";
            if (existing is null)
                await tx.Exec("""
                    INSERT INTO announcement (id, blog_id, post_id, account_id, state, text, text_by, created_at, updated_at)
                    VALUES (@id, @BlogId, @postId, @accountId, 'draft', @text, @by, @now, @now)
                    ON CONFLICT (post_id, account_id) DO NOTHING
                    """, new { id, actor.BlogId, postId, accountId, text, by = text is null ? null : actor.Value, now });
            else
                // An agent's words on a scheduled announcement stop it: the owner taps to send them. On one the owner
                // approved ahead, anyone else's words take the approval back: the owner approved other words. Once words
                // are written the row carries them, so taking an approval back later leaves it a real draft.
                await tx.Exec("""
                    UPDATE announcement SET text = @text, text_by = @by, updated_at = @now, approved_from = NULL,
                        approved_at = CASE WHEN @agent THEN NULL ELSE approved_at END,
                        approved_by = CASE WHEN @agent THEN NULL ELSE approved_by END,
                        approved_revision = CASE WHEN @agent THEN NULL ELSE approved_revision END,
                        state = CASE WHEN @agent AND state = 'scheduled' THEN 'waiting' ELSE state END,
                        why_waiting = CASE WHEN @agent AND state = 'scheduled' THEN 'agent_text' ELSE why_waiting END,
                        due_at = CASE WHEN @agent AND state = 'scheduled' THEN NULL ELSE due_at END
                    WHERE id = @id AND state IN ('draft', 'waiting', 'scheduled', 'failed')
                    """, new { id, text, by = text is null ? null : actor.Value, agent = !actor.IsOwner, now });
            await tx.Event(new EventRow(actor.BlogId, "announcement", id, "announcement_written", actor.Value,
                new { post = postId, account = accountId, @default = text is null }), now);
            return null;
        }, ct);
        if (refusal is not null) return (null, composed, refusal);
        var row = (await ForPostAsync(actor.BlogId, postId, ct)).First(r => r.AccountId == accountId);
        return (row, composed, null);
    }

    /// <summary>
    /// The owner's buttons (docs/specs/announce.md): <c>send</c> (now, from any state but posted or unconfirmed; a post
    /// that isn't announced yet gets its row), <c>resend</c> (an unconfirmed one, after looking), <c>done</c> (an
    /// unconfirmed one that is there after all), <c>cancel</c>; and before the post is first live, <c>approve</c> (it goes
    /// out after the wait when the post goes live, whoever publishes it) and <c>unapprove</c>. Returns why not, or null.
    /// </summary>
    public async Task<string?> ActAsync(Actor owner, Guid postId, Guid accountId, string action, CancellationToken ct)
    {
        if (!owner.IsOwner) return "Only the owner sends announcements.";
        var post = await PostAsync(owner.BlogId, postId, ct);
        if (post is null) return "No such post.";
        var account = await accounts.GetAsync(owner.BlogId, accountId, ct);
        if (account is null) return "No such account.";
        var now = clock.GetUtcNow();
        return await db.WriteAsync<string?>(async tx =>
        {
            var found = await tx.One<RowState>(
                "SELECT id, state, text, approved_at, approved_from FROM announcement WHERE post_id = @postId AND account_id = @accountId FOR UPDATE",
                new { postId, accountId });
            var row = found is null ? ((Guid Id, string State)?)null : (found.Id, found.State);
            string kind;
            if (account.Network == "patreon" && action is "send" or "resend") return PatreonChannel.NotSent;
            switch (action)
            {
                case "unapprove":
                    if (found is not { State: "draft", ApprovedAt: not null }) return "There is no approval to take back.";
                    // Back to what it was before the approval: a row the approval made reads and announces as no row again
                    // (EmptyDraft), so an account kept to other sections or not announcing new posts stays out; a cancelled
                    // one is cancelled again; a draft keeps its words.
                    await tx.Exec($"""
                        UPDATE announcement SET state = CASE WHEN approved_from = 'cancelled' THEN 'cancelled' ELSE 'draft' END,
                            approved_from = CASE WHEN approved_from = 'none' THEN 'none' END,
                            approved_at = NULL, approved_by = NULL, approved_revision = NULL, updated_at = @now
                        WHERE id = @Id
                        """, new { found.Id, now });
                    kind = "announcement_approval_withdrawn";
                    break;
                case "send":
                    if (post.Status != "live") return "The post isn't live: publish it first.";
                    if (!account.Enabled) return "The account is turned off.";
                    if (row is { State: "posted" }) return "It's posted already.";
                    if (row is { State: "unconfirmed" }) return "Look on the network first, then Send again or It's there.";
                    if (row is null)
                    {
                        row = (Guid.CreateVersion7(), "none");
                        await tx.Exec("""
                            INSERT INTO announcement (id, blog_id, post_id, account_id, state, due_at, by_owner, created_at, updated_at)
                            VALUES (@id, @BlogId, @postId, @accountId, 'scheduled', @now, true, @now, @now)
                            """, new { id = row.Value.Id, owner.BlogId, postId, accountId, now });
                    }
                    else
                        await tx.Exec($"""
                            UPDATE announcement SET state = 'scheduled', due_at = @now, attempts = 0, error = NULL, why_waiting = NULL,
                                by_owner = true, lease_until = NULL, updated_at = @now, {ClearApproval}
                            WHERE id = @Id
                            """, new { row.Value.Id, now });
                    kind = "announcement_sent_by_owner";
                    break;
                case "resend":
                    if (row is not { State: "unconfirmed" }) return "Only an unconfirmed announcement is sent again.";
                    if (post.Status != "live") return "The post isn't live: publish it first.";
                    await tx.Exec($"""
                        UPDATE announcement SET state = 'scheduled', due_at = @now, resend_unconfirmed = true, attempts = 0, error = NULL,
                            by_owner = true, lease_until = NULL, updated_at = @now, {ClearApproval}
                        WHERE id = @Id
                        """, new { row.Value.Id, now });
                    kind = "announcement_resent";
                    break;
                case "done" when account.Network == "patreon":
                    // The owner posted it on Patreon by hand: any announcement short of posted becomes posted, made if none.
                    if (row is { State: "posted" }) return "It's marked as posted already.";
                    if (post.Status != "live") return "The post isn't live: publish it first.";
                    if (row is null)
                    {
                        row = (Guid.CreateVersion7(), "none");
                        await tx.Exec("""
                            INSERT INTO announcement (id, blog_id, post_id, account_id, state, by_owner, created_at, updated_at)
                            VALUES (@id, @BlogId, @postId, @accountId, 'waiting', true, @now, @now)
                            """, new { id = row.Value.Id, owner.BlogId, postId, accountId, now });
                    }
                    await tx.Exec("""
                        UPDATE announcement SET state = 'posted', why_waiting = NULL, error = NULL, sent_at = coalesce(sent_at, @now), by_owner = true,
                            notes = array_append(notes, 'Posted on Patreon by the owner.'), lease_until = NULL, updated_at = @now
                        WHERE id = @Id
                        """, new { row.Value.Id, now });
                    kind = "announcement_marked_posted";
                    break;
                case "done":
                    if (row is not { State: "unconfirmed" }) return "Only an unconfirmed announcement is marked as there.";
                    await tx.Exec("""
                        UPDATE announcement SET state = 'posted', attempt_state = 'posted', error = NULL, sent_at = coalesce(sent_at, @now),
                            notes = array_append(notes, 'Marked as posted by the owner.'), updated_at = @now
                        WHERE id = @Id
                        """, new { row.Value.Id, now });
                    kind = "announcement_marked_posted";
                    break;
                case "cancel":
                    if (row is not { State: "draft" or "waiting" or "scheduled" or "failed" }) return "There is nothing waiting to cancel.";
                    await tx.Exec($"UPDATE announcement SET state = 'cancelled', lease_until = NULL, updated_at = @now, {ClearApproval} WHERE id = @Id",
                        new { row.Value.Id, now });
                    kind = "announcement_cancelled";
                    break;
                default:
                    return "send, resend, done, cancel or unapprove.";
            }
            await tx.Event(new EventRow(owner.BlogId, "announcement", row!.Value.Id, kind, owner.Value, new { post = postId, account = accountId }), now);
            return null;
        }, ct);
    }

    private sealed record RowState(Guid Id, string State, string? Text, DateTime? ApprovedAt, string? ApprovedFrom);

    private sealed record PostLock(string Status, DateTime? PublishedAt, Guid RevisionId, int RevisionNumber);

    /// <summary>
    /// The owner's "Announce when it's live" (docs/specs/announce.md § Approved ahead), before the post's first
    /// publication: what will be posted on this account is approved as the owner saw it, the post at revision
    /// <paramref name="seenRevision"/> and this account's words <paramref name="seenText"/> (null: the default). Judged in
    /// one transaction holding the post: refused when either moved since the page showed them, so a tap never approves
    /// words the owner didn't see. Again on an approved one approves the post as it is now. Returns why not, or null.
    /// </summary>
    public async Task<string?> ApproveAsync(Actor owner, Guid postId, Guid accountId, Guid seenRevision, string? seenText, CancellationToken ct)
    {
        if (!owner.IsOwner) return "Only the owner approves announcements.";
        var account = await accounts.GetAsync(owner.BlogId, accountId, ct);
        if (account is null) return "No such account.";
        if (account.Network == "patreon") return "Patreon waits for you either way: once the post is live, copy the words there and tap It's there.";
        var now = clock.GetUtcNow();
        return await db.WriteAsync<string?>(async tx =>
        {
            var post = await tx.One<PostLock>("""
                SELECT p.status, p.published_at, r.id AS revision_id, r.number AS revision_number
                FROM post p JOIN post_revision r ON r.id = p.current_revision_id
                WHERE p.blog_id = @BlogId AND p.id = @postId
                FOR UPDATE OF p
                """, new { owner.BlogId, postId });
            if (post is null) return "No such post.";
            if (post.Status == "live") return "The post is live: Announce sends it now.";
            if (post.Status == "trash") return "The post is in the trash.";
            // Only a post's first publication is announced (CreatePassAsync): an approval on a post that was live before
            // would never be used.
            if (post.PublishedAt is not null || await tx.One<bool>("""
                    SELECT EXISTS (SELECT 1 FROM event WHERE target_type = 'post' AND target_id = @postId AND kind IN ('post_published', 'post_imported'))
                    """, new { postId }))
                return "This post was live before, and a post is announced only the first time it goes live: once it's live again, Announce sends it.";
            if (!account.Enabled) return "The account is turned off.";
            if (post.RevisionId != seenRevision) return "The post changed since you opened it: read it again, then approve.";
            var found = await tx.One<RowState>(
                "SELECT id, state, text, approved_at, approved_from FROM announcement WHERE post_id = @postId AND account_id = @accountId FOR UPDATE",
                new { postId, accountId });
            if (found?.Text != seenText) return "The words for this account changed since you opened the post: read them again, then approve.";
            if (found is { State: not ("draft" or "cancelled") }) return $"That announcement is {found.State}.";
            // What it was before the approval, restored if the approval is taken back (unapprove).
            var from = found is null ? "none" : found.State == "cancelled" ? "cancelled" : found.ApprovedFrom ?? "draft";
            var id = found?.Id ?? Guid.CreateVersion7();
            var wrote = found is null
                ? await tx.Exec("""
                    INSERT INTO announcement (id, blog_id, post_id, account_id, state, approved_at, approved_by, approved_revision, approved_from, created_at, updated_at)
                    VALUES (@id, @BlogId, @postId, @accountId, 'draft', @now, @by, @revision, 'none', @now, @now)
                    ON CONFLICT (post_id, account_id) DO NOTHING
                    """, new { id, owner.BlogId, postId, accountId, now, by = owner.Value, revision = post.RevisionNumber })
                : await tx.Exec("""
                    UPDATE announcement SET state = 'draft', approved_at = @now, approved_by = @by, approved_revision = @revision,
                        approved_from = @from, updated_at = @now
                    WHERE id = @id
                    """, new { id, now, by = owner.Value, revision = post.RevisionNumber, from });
            if (wrote != 1) return "The words for this account changed since you opened the post: read them again, then approve.";
            await tx.Event(new EventRow(owner.BlogId, "announcement", id, "announcement_approved", owner.Value,
                new { post = postId, account = accountId, revision = post.RevisionNumber }), now);
            return null;
        }, ct);
    }

    /// <summary>The blog's wait before an announcement goes, in minutes.</summary>
    public Task<int> DelayAsync(Guid blogId, CancellationToken ct) => db.ReadAsync(async tx =>
        await tx.One<int?>("SELECT (settings->>'announce_delay_minutes')::int FROM blog WHERE id = @blogId", new { blogId }) ?? DefaultDelayMinutes, ct);

    public async Task<string?> SetDelayAsync(Actor owner, int minutes, CancellationToken ct)
    {
        if (minutes is < 0 or > MaxDelayMinutes) return $"The wait is 0 to {MaxDelayMinutes} minutes.";
        var now = clock.GetUtcNow();
        await db.WriteAsync(async tx =>
        {
            await tx.Exec("UPDATE blog SET settings = settings || jsonb_build_object('announce_delay_minutes', @minutes) WHERE id = @BlogId",
                new { owner.BlogId, minutes });
            await tx.Event(new EventRow(owner.BlogId, "blog", owner.BlogId, "blog_settings_changed", owner.Value, new { announce_delay_minutes = minutes }), now);
            return 0;
        }, ct);
        return null;
    }

    /// <summary>The background loop: every <c>Blog__Announce__IntervalSeconds</c> (15; 0 turns it off, as the tests do).</summary>
    public sealed class Worker(Announcer announcer, SocialAccounts accounts, IConfiguration config, TimeProvider clock, ILogger<Worker> log) : BackgroundService
    {
        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            var seconds = config.GetValue("Blog:Announce:IntervalSeconds", 15);
            if (seconds <= 0) return;
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(seconds), clock);
            // Tokens that expire (Threads) are looked at hourly; each is renewed once a week (SocialAccounts.ThreadsRenewEvery).
            var renewAt = clock.GetUtcNow();
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    await announcer.CreatePassAsync(stoppingToken);
                    await announcer.SendPassAsync(clock.GetUtcNow(), stoppingToken);
                    if (clock.GetUtcNow() >= renewAt)
                    {
                        renewAt = clock.GetUtcNow().AddHours(1);
                        await accounts.RenewThreadsTokensAsync(stoppingToken);
                    }
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    log.LogWarning(e, "The announce pass failed; it runs again in {Seconds} s.", seconds);
                }
            }
        }
    }
}

public static class ComposedExtensions
{
    public static bool Fits(this Composed c) => c.Problems.Count == 0;
}

/// <summary>
/// AgentKit.Social's ledger on the announcement row (docs/specs/announce.md): the attempt the publisher stores before
/// sending, so a retry after a lost answer resumes it. The key is <c>announcement:&lt;id&gt;</c>.
/// </summary>
public sealed class AnnouncementLedger(Db db) : ISocialPostLedger
{
    private sealed record Stored(string? AttemptToken, DateTime? AttemptStartedAt, string? AttemptState, string? AttemptChannel, string? RemoteId, string? RemoteUrl);

    private static Guid IdOf(string key) =>
        key.StartsWith("announcement:", StringComparison.Ordinal) && Guid.TryParse(key["announcement:".Length..], out var id)
            ? id : throw new ArgumentException($"Not an announcement key: {key}.", nameof(key));

    public Task<SocialAttemptRecord> BeginAsync(SocialAttemptRecord attempt, CancellationToken cancellationToken) => db.OperationalAsync(async tx =>
    {
        var id = IdOf(attempt.IdempotencyKey);
        // Atomic: only a row with no attempt or a failed one takes the new attempt; otherwise the earlier one stands.
        var stored = await tx.One<Stored>("""
            UPDATE announcement SET attempt_token = @Token, attempt_started_at = @StartedAt, attempt_state = 'pending', attempt_channel = @ChannelId,
                remote_id = NULL
            WHERE id = @id AND (attempt_state IS NULL OR attempt_state = 'failed')
            RETURNING attempt_token, attempt_started_at, attempt_state, attempt_channel, remote_id, remote_url
            """, new { id, attempt.Token, attempt.StartedAt, attempt.ChannelId })
            ?? await tx.One<Stored>(
                "SELECT attempt_token, attempt_started_at, attempt_state, attempt_channel, remote_id, remote_url FROM announcement WHERE id = @id", new { id })
            ?? throw new InvalidOperationException($"No announcement {id}.");
        return new SocialAttemptRecord
        {
            IdempotencyKey = attempt.IdempotencyKey,
            ChannelId = stored.AttemptChannel ?? attempt.ChannelId,
            Token = stored.AttemptToken!,
            StartedAt = new DateTimeOffset(DateTime.SpecifyKind(stored.AttemptStartedAt!.Value, DateTimeKind.Utc)),
            State = stored.AttemptState switch { "posted" => SocialAttemptState.Posted, "failed" => SocialAttemptState.Failed, _ => SocialAttemptState.Pending },
            PostId = stored.RemoteId,
            PostUrl = stored.RemoteUrl is { } u ? new Uri(u) : null,
        };
    }, cancellationToken);

    public Task<bool> SaveAsync(SocialAttemptRecord record, CancellationToken cancellationToken) => db.OperationalAsync(async tx =>
        await tx.Exec("""
            UPDATE announcement SET attempt_state = @state, remote_id = coalesce(@PostId, remote_id), remote_url = coalesce(@url, remote_url)
            WHERE id = @id AND attempt_token = @Token AND attempt_state = 'pending'
            """, new
        {
            id = IdOf(record.IdempotencyKey),
            state = record.State switch { SocialAttemptState.Posted => "posted", SocialAttemptState.Failed => "failed", _ => "pending" },
            record.PostId,
            url = record.PostUrl?.AbsoluteUri,
            record.Token,
        }) == 1, cancellationToken);
}
