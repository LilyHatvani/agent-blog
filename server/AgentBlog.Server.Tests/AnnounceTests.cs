using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using AgentBlog.Announce;
using AgentBlog.Posts;
using AgentKit.Social;
using Dapper;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace AgentBlog.Server.Tests;

/// <summary>The social networks as AgentKit.Social reaches them: every request recorded, answered as each network does.</summary>
internal sealed class SocialStub : HttpMessageHandler
{
    public sealed record Received(string Url, string Body)
    {
        public JsonNode Json => JsonNode.Parse(Body)!;
    }

    private readonly ConcurrentQueue<Received> _received = new();

    public IReadOnlyList<Received> At(string urlStart) => [.. _received.Where(r => r.Url.StartsWith(urlStart, StringComparison.Ordinal))];

    /// <summary>When it answers, that answer is used instead of the network's usual one.</summary>
    public Func<Received, HttpResponseMessage?>? Answer { get; set; }

    /// <summary>When it gives an exception, the request fails with it (a connection that broke before the answer).</summary>
    public Func<Received, Exception?>? Fail { get; set; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
        var r = new Received(request.RequestUri!.AbsoluteUri, body);
        _received.Enqueue(r);
        if (Fail?.Invoke(r) is { } e) throw e;
        if (Answer?.Invoke(r) is { } answer) return answer;
        return request.RequestUri.Host switch
        {
            "discord.com" when request.Method == HttpMethod.Post => Json("""{"id":"9001","channel_id":"77","guild_id":"55"}"""),
            "hooks.slack.com" => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("ok") },
            "api.telegram.org" => Json("""{"ok":true,"result":{"message_id":5,"chat":{"id":-1001234,"type":"channel","username":"blogchan"}}}"""),
            "graph.threads.net" => Threads(request),
            "graph.facebook.com" when request.Method == HttpMethod.Post => Json("""{"id":"104000000000001_900000000000001"}"""),
            "graph.facebook.com" => Json("""{"permalink_url":"https://www.facebook.com/104000000000001/posts/900000000000001"}"""),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        };
    }

    /// <summary>Threads as Meta documents it: a container, its status, the publish, the permalink, and the token renewal.</summary>
    private static HttpResponseMessage Threads(HttpRequestMessage request)
    {
        var path = request.RequestUri!.AbsolutePath;
        if (path == "/refresh_access_token") return Json("""{"access_token":"threads-renewed-token-0123456789","token_type":"bearer","expires_in":5184000}""");
        if (request.Method == HttpMethod.Post && path.EndsWith("/threads", StringComparison.Ordinal)) return Json("""{"id":"container-1"}""");
        if (request.Method == HttpMethod.Post && path.EndsWith("/threads_publish", StringComparison.Ordinal)) return Json("""{"id":"18000000000000001"}""");
        if (path.EndsWith("/container-1", StringComparison.Ordinal)) return Json("""{"status":"FINISHED","id":"container-1"}""");
        return Json("""{"id":"18000000000000001","permalink":"https://www.threads.com/@blog/post/AbCdEf"}""");
    }

    public static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
}

/// <summary>
/// M2 slice 7 (docs/specs/announce.md): a new post goes to the owner's accounts after the wait, judged when it is sent;
/// what an agent published on its own, or wrote, waits for the owner's tap; nothing posts twice.
/// </summary>
public sealed class AnnounceTests
{
    private const string MasterKey = "0000000000000000000000000000000000000000000000000000000000000001";
    private const string DiscordUrl = "https://discord.com/api/webhooks/123456/announce-secret-token";
    private const string SlackUrl = "https://hooks.slack.com/services/T0/B0/announce-slack-secret";

    private sealed class Announcing : IAsyncDisposable
    {
        public required PostTests.World W { get; init; }
        public required SocialStub Networks { get; init; }
        public required string Blog { get; init; }
        public required StubOutside Notified { get; init; }

        public static async Task<Announcing> StartAsync(bool secrets = true)
        {
            var networks = new SocialStub();
            var notified = new StubOutside();
            var w = await PostTests.World.StartAsync(b =>
            {
                if (secrets) b.UseSetting("Blog:Secrets:MasterKey", MasterKey);
                b.ConfigureTestServices(s =>
                {
                    s.AddHttpClient(SocialDefaults.ApiHttpClientName).ConfigurePrimaryHttpMessageHandler(() => networks);
                    s.AddHttpClient(SocialDefaults.MediaHttpClientName).ConfigurePrimaryHttpMessageHandler(() => networks);
                    s.AddHttpClient(SocialAccounts.ProbeHttpClientName).ConfigurePrimaryHttpMessageHandler(() => networks);
                    s.AddHttpClient(AgentBlog.Notify.Notifier.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => notified);
                });
            });
            var blog = (await w.Owner.GetJsonAsync("/api/me")).Json!["blogs"]![0]!["id"]!.GetValue<string>();
            return new Announcing { W = w, Networks = networks, Blog = blog, Notified = notified };
        }

        private Announcer Announcer => W.Host.App.Factory.Services.GetRequiredService<Announcer>();

        /// <summary>The worker's two passes at <paramref name="minutes"/> from now (the tests don't wait out the delay).</summary>
        public async Task<int> PassAsync(int minutes = 0)
        {
            await Announcer.CreatePassAsync(default);
            return (await Announcer.SendPassAsync(DateTimeOffset.UtcNow.AddMinutes(minutes), default)).Count;
        }

        public async Task<JsonResult> AddAsync(object body) => await W.Owner.PostJsonAsync($"/api/blogs/{Blog}/social-accounts", body, csrf: true);

        public async Task<string> AddOkAsync(object body)
        {
            var r = await AddAsync(body);
            Assert.True(r.Status == HttpStatusCode.Created, r.Json?.ToJsonString());
            return r.Json!["account"]!["id"]!.GetValue<string>();
        }

        /// <summary>A post the agent drafted and the owner published.</summary>
        public async Task<string> OwnerPublishesAsync(string title = "Launch notes", string body = "Body of the post.")
        {
            var draft = await W.DraftAsync(title, body);
            var id = draft["id"]!.GetValue<string>();
            Assert.Equal(HttpStatusCode.OK, (await W.OwnerPostAsync($"/api/posts/{id}/publish")).Status);
            return id;
        }

        public async Task<JsonNode> AnnouncementAsync(string post, string account) =>
            (await W.Owner.GetJsonAsync($"/api/posts/{post}/announcements")).Json!["announcements"]!.AsArray()
                .Single(a => a!["account"]!["id"]!.GetValue<string>() == account)!;

        public Task<JsonResult> ActAsync(string post, string account, string action) =>
            W.OwnerPostAsync($"/api/posts/{post}/announcements/{account}/{action}");

        public async Task<T> SqlAsync<T>(string sql, object? args = null)
        {
            await using var conn = new NpgsqlConnection(W.Host.App.OwnerConnectionString);
            return await conn.QuerySingleAsync<T>(sql, args);
        }

        public ValueTask DisposeAsync() => W.DisposeAsync();
    }

    [Fact]
    public async Task A_post_the_owner_published_goes_out_once_after_the_wait_with_its_card_and_a_plain_link()
    {
        await using var a = await Announcing.StartAsync();
        var discord = await a.AddOkAsync(new { network = "discord", url = DiscordUrl });
        var post = await a.OwnerPublishesAsync("Launch notes");

        Assert.Equal(0, await a.PassAsync()); // the wait (10 minutes) hasn't passed
        var waiting = await a.AnnouncementAsync(post, discord);
        Assert.Equal("scheduled", waiting["state"]!.GetValue<string>());
        Assert.Empty(a.Networks.At("https://discord.com/"));

        Assert.Equal(1, await a.PassAsync(minutes: 11));
        var sent = Assert.Single(a.Networks.At("https://discord.com/api/v10/webhooks/123456/"));
        var embed = sent.Json["embeds"]![0]!;
        Assert.Equal("Launch notes", embed["title"]!.GetValue<string>());
        // The post's own address: nothing added to it.
        Assert.Equal("https://blog.test/posts/launch-notes", embed["url"]!.GetValue<string>());
        Assert.StartsWith("https://blog.test/cards/posts/launch-notes.png?v=", embed["image"]!["url"]!.GetValue<string>());
        Assert.DoesNotContain("utm_", sent.Body);

        var posted = await a.AnnouncementAsync(post, discord);
        Assert.Equal("posted", posted["state"]!.GetValue<string>());
        Assert.Equal("https://discord.com/channels/55/77/9001", posted["url"]!.GetValue<string>());

        // Taken down and put back: a second publication isn't announced, not even to an account added in between.
        Assert.Equal(HttpStatusCode.OK, (await a.W.OwnerPostAsync($"/api/posts/{post}/unpublish")).Status);
        var slack = await a.AddOkAsync(new { network = "slack", url = SlackUrl });
        Assert.Equal(HttpStatusCode.OK, (await a.W.OwnerPostAsync($"/api/posts/{post}/publish")).Status);
        Assert.Equal(0, await a.PassAsync(minutes: 30));
        Assert.Single(a.Networks.At("https://discord.com/api/v10/webhooks/"));
        Assert.Equal("none", (await a.AnnouncementAsync(post, slack))["state"]!.GetValue<string>());
        Assert.Contains(await a.W.EventsAsync(), e => e.Kind == "announcement_posted");
    }

    [Fact]
    public async Task The_post_list_says_where_each_post_was_announced_and_only_what_was_posted()
    {
        await using var a = await Announcing.StartAsync();
        await a.AddOkAsync(new { network = "discord", url = DiscordUrl });
        var sent = await a.OwnerPublishesAsync("Sent post");
        Assert.Equal(1, await a.PassAsync(minutes: 11));
        var waiting = await a.OwnerPublishesAsync("Waiting post"); // its announcement is scheduled, not posted yet

        var list = (await a.W.Owner.GetJsonAsync($"/api/blogs/{a.Blog}/posts")).Json!;
        Assert.Equal(2, list["posts"]!.AsArray().Count);
        var announced = list["announced"]!.AsObject();
        var where = Assert.Single(announced[sent]!.AsArray())!;
        Assert.Equal("discord", where["network"]!.GetValue<string>());
        Assert.Equal("https://discord.com/channels/55/77/9001", where["url"]!.GetValue<string>());
        Assert.False(announced.ContainsKey(waiting));
    }

    /// <summary>A section made by the owner, returned with its term id.</summary>
    private static async Task<string> SectionAsync(Announcing a, string name)
    {
        var made = await a.W.Owner.PostJsonAsync($"/api/blogs/{a.Blog}/categories", new { name }, csrf: true);
        Assert.Equal(HttpStatusCode.Created, made.Status);
        var slug = made.Json!["category"]!["slug"]!.GetValue<string>();
        Assert.Equal(HttpStatusCode.OK, (await a.W.Owner.SendAsync(HttpMethod.Patch, $"/api/blogs/{a.Blog}/categories/{slug}", csrf: true,
            body: new { is_section = true })).Status);
        return made.Json!["category"]!["id"]!.GetValue<string>();
    }

    private static Task<JsonResult> KeepToAsync(Announcing a, string account, params string[] sections) =>
        a.W.Owner.SendAsync(HttpMethod.Patch, $"/api/blogs/{a.Blog}/social-accounts/{account}", csrf: true, body: new { section_ids = sections });

    /// <summary>A post in the given category that the owner published.</summary>
    private static async Task<string> OwnerPublishesInAsync(Announcing a, string title, string category)
    {
        var draft = (await a.W.OkAsync("create_draft", new { title, body_md = "Words.", categories = new[] { category } }))["post"]!;
        var id = draft["id"]!.GetValue<string>();
        Assert.Equal(HttpStatusCode.OK, (await a.W.OwnerPostAsync($"/api/posts/{id}/publish")).Status);
        return id;
    }

    [Fact]
    public async Task An_account_kept_to_a_section_announces_only_new_posts_in_it_and_one_kept_to_none_announces_every_post()
    {
        await using var a = await Announcing.StartAsync();
        var notes = await SectionAsync(a, "Field notes");
        var discord = await a.AddOkAsync(new { network = "discord", url = DiscordUrl });
        var slack = await a.AddOkAsync(new { network = "slack", url = SlackUrl });
        var kept = await KeepToAsync(a, discord, notes);
        Assert.Equal(HttpStatusCode.OK, kept.Status);
        Assert.Equal(notes, Assert.Single(kept.Json!["account"]!["section_ids"]!.AsArray())!.GetValue<string>());

        var loose = await a.OwnerPublishesAsync("No section");
        var inside = await OwnerPublishesInAsync(a, "In the section", "Field notes");
        await a.PassAsync();
        Assert.Equal("none", (await a.AnnouncementAsync(loose, discord))["state"]!.GetValue<string>());
        Assert.Equal("scheduled", (await a.AnnouncementAsync(loose, slack))["state"]!.GetValue<string>());
        Assert.Equal("scheduled", (await a.AnnouncementAsync(inside, discord))["state"]!.GetValue<string>());

        // Keeping an account to something that isn't a section of this blog is refused, and nothing changes.
        Assert.Equal(HttpStatusCode.BadRequest, (await KeepToAsync(a, slack, Guid.NewGuid().ToString())).Status);
    }

    [Fact]
    public async Task The_sections_are_judged_when_it_goes_out_and_the_owners_tap_still_sends()
    {
        await using var a = await Announcing.StartAsync();
        var notes = await SectionAsync(a, "Field notes");
        var discord = await a.AddOkAsync(new { network = "discord", url = DiscordUrl });
        var post = await a.OwnerPublishesAsync("No section");
        await a.PassAsync();
        Assert.Equal("scheduled", (await a.AnnouncementAsync(post, discord))["state"]!.GetValue<string>());

        // Kept to a section after it was scheduled: when it comes due, the post isn't in it, so it doesn't go out.
        Assert.Equal(HttpStatusCode.OK, (await KeepToAsync(a, discord, notes)).Status);
        await a.PassAsync(minutes: 11);
        Assert.Equal("skipped", (await a.AnnouncementAsync(post, discord))["state"]!.GetValue<string>());
        Assert.Empty(a.Networks.At("https://discord.com/api/v10/webhooks/"));

        // The owner's own tap is the owner's call: it goes out whatever the sections say.
        Assert.Equal(HttpStatusCode.OK, (await a.ActAsync(post, discord, "send")).Status);
        await a.PassAsync();
        Assert.Equal("posted", (await a.AnnouncementAsync(post, discord))["state"]!.GetValue<string>());
    }

    [Fact]
    public async Task An_account_whose_sections_are_all_unmarked_announces_nothing_on_its_own_and_says_so()
    {
        await using var a = await Announcing.StartAsync();
        var notes = await SectionAsync(a, "Field notes");
        var discord = await a.AddOkAsync(new { network = "discord", url = DiscordUrl });
        Assert.Equal(HttpStatusCode.OK, (await KeepToAsync(a, discord, notes)).Status);
        Assert.Equal(HttpStatusCode.OK, (await a.W.Owner.SendAsync(HttpMethod.Patch, $"/api/blogs/{a.Blog}/categories/field-notes", csrf: true,
            body: new { is_section = false })).Status);

        var account = (await a.W.Owner.GetJsonAsync($"/api/blogs/{a.Blog}/announce")).Json!["accounts"]!.AsArray()
            .Single(x => x!["id"]!.GetValue<string>() == discord)!;
        Assert.True(account["scope_lost"]!.GetValue<bool>());

        var inside = await OwnerPublishesInAsync(a, "Still in the category", "Field notes");
        var loose = await a.OwnerPublishesAsync("No section");
        await a.PassAsync(minutes: 11);
        Assert.Equal("none", (await a.AnnouncementAsync(inside, discord))["state"]!.GetValue<string>());
        Assert.Equal("none", (await a.AnnouncementAsync(loose, discord))["state"]!.GetValue<string>());
        Assert.Empty(a.Networks.At("https://discord.com/api/v10/webhooks/"));
    }

    private const string ThreadsToken = "threads-long-lived-token-0123456789";
    private const string PageToken = "facebook-page-token-0123456789";

    [Fact]
    public async Task A_new_post_goes_to_Threads_with_its_link_as_the_preview_and_to_a_Facebook_Page()
    {
        await using var a = await Announcing.StartAsync();
        var threads = await a.AddOkAsync(new { network = "threads", token = ThreadsToken });
        var facebook = await a.AddOkAsync(new { network = "facebook", account_id = "104000000000001", token = PageToken });
        // A Page id is digits; a token is required.
        Assert.Equal(HttpStatusCode.BadRequest, (await a.AddAsync(new { network = "facebook", account_id = "my-page", token = PageToken })).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await a.AddAsync(new { network = "threads", token = "short" })).Status);

        var post = await a.OwnerPublishesAsync("Launch notes");
        Assert.Equal(2, await a.PassAsync(minutes: 11));

        var container = Assert.Single(a.Networks.At("https://graph.threads.net/v1.0/me/threads"), r => r.Url == "https://graph.threads.net/v1.0/me/threads");
        Assert.Contains("link_attachment=https%3A%2F%2Fblog.test%2Fposts%2Flaunch-notes", container.Body);
        Assert.Contains("media_type=TEXT", container.Body);
        var sentThreads = await a.AnnouncementAsync(post, threads);
        Assert.Equal("posted", sentThreads["state"]!.GetValue<string>());
        Assert.Equal("https://www.threads.com/@blog/post/AbCdEf", sentThreads["url"]!.GetValue<string>());

        var feed = Assert.Single(a.Networks.At("https://graph.facebook.com/v27.0/104000000000001/feed"));
        Assert.Contains("link=https%3A%2F%2Fblog.test%2Fposts%2Flaunch-notes", feed.Body);
        Assert.Equal("https://www.facebook.com/104000000000001/posts/900000000000001",
            (await a.AnnouncementAsync(post, facebook))["url"]!.GetValue<string>());
    }

    [Fact]
    public async Task The_Threads_token_is_renewed_weekly_and_one_Threads_refuses_is_said_on_the_account()
    {
        await using var a = await Announcing.StartAsync();
        var threads = await a.AddOkAsync(new { network = "threads", token = ThreadsToken });
        var accounts = a.W.Host.App.Factory.Services.GetRequiredService<SocialAccounts>();

        // A fresh token isn't renewed yet.
        Assert.Equal(0, await accounts.RenewThreadsTokensAsync(default));
        Assert.Empty(a.Networks.At("https://graph.threads.net/refresh_access_token"));

        // A week on, it is, and the next post goes with the new token.
        await AgeThreadsTokenAsync(a, threads);
        Assert.Equal(1, await accounts.RenewThreadsTokensAsync(default));
        Assert.Contains(ThreadsToken, Assert.Single(a.Networks.At("https://graph.threads.net/refresh_access_token")).Url);
        await a.OwnerPublishesAsync("After the renewal");
        await a.PassAsync(minutes: 11);
        Assert.Contains("access_token=threads-renewed-token-0123456789", Assert.Single(a.Networks.At("https://graph.threads.net/v1.0/me/threads"), r => r.Url == "https://graph.threads.net/v1.0/me/threads").Body);
        Assert.Equal(0, await accounts.RenewThreadsTokensAsync(default)); // renewed just now

        // A token Threads refuses: the account says so, and nothing else changes.
        await AgeThreadsTokenAsync(a, threads);
        a.Networks.Answer = r => r.Url.StartsWith("https://graph.threads.net/refresh_access_token", StringComparison.Ordinal)
            ? SocialStub.Json("""{"error":{"message":"Session has expired","type":"OAuthException","code":190,"error_subcode":463}}""", HttpStatusCode.BadRequest)
            : null;
        Assert.Equal(0, await accounts.RenewThreadsTokensAsync(default));
        var account = (await a.W.Owner.GetJsonAsync($"/api/blogs/{a.Blog}/announce")).Json!["accounts"]!.AsArray()
            .Single(x => x!["id"]!.GetValue<string>() == threads)!;
        Assert.StartsWith("The Threads token couldn't be renewed", account["last_error"]!.GetValue<string>());
    }

    private static async Task AgeThreadsTokenAsync(Announcing a, string account)
    {
        await using var conn = new NpgsqlConnection(a.W.Host.App.OwnerConnectionString);
        await conn.ExecuteAsync(
            "UPDATE social_account SET settings = jsonb_set(settings, '{token_refreshed_at}', to_jsonb((now() - interval '8 days')::text)) WHERE id = @id",
            new { id = Guid.Parse(account) });
    }

    [Fact]
    public async Task Patreon_waits_on_each_post_with_its_words_to_copy_and_is_posted_when_the_owner_says_so()
    {
        await using var a = await Announcing.StartAsync();
        // No credentials; a page that isn't Patreon's is refused; one Patreon account per blog.
        Assert.Equal(HttpStatusCode.BadRequest, (await a.AddAsync(new { network = "patreon", url = "https://example.com/me" })).Status);
        var patreon = await a.AddOkAsync(new { network = "patreon", url = "https://www.patreon.com/someone" });
        Assert.Equal(HttpStatusCode.BadRequest, (await a.AddAsync(new { network = "patreon" })).Status);
        var listed = (await a.W.Owner.GetJsonAsync($"/api/blogs/{a.Blog}/announce")).Json!["accounts"]!.AsArray()
            .Single(x => x!["id"]!.GetValue<string>() == patreon)!;
        Assert.Equal("https://www.patreon.com/someone", listed["page"]!.GetValue<string>());

        // The owner published it: Patreon still waits, never scheduled, nothing sent anywhere; the words end with the link.
        var post = await a.OwnerPublishesAsync("Launch notes");
        await a.PassAsync(minutes: 30);
        var waiting = await a.AnnouncementAsync(post, patreon);
        Assert.Equal("waiting", waiting["state"]!.GetValue<string>());
        Assert.Equal("manual", waiting["why_waiting"]!.GetValue<string>());
        var words = waiting["composed"]!["text"]!.GetValue<string>();
        Assert.StartsWith("Launch notes", words);
        Assert.EndsWith("https://blog.test/posts/launch-notes", words);
        Assert.Contains(await a.W.EventsAsync(), e => e.Kind == "announcement_waiting");

        // Announce can't send it, and says how; It's there marks it posted, and the post list shows Patreon.
        Assert.Equal(HttpStatusCode.Conflict, (await a.ActAsync(post, patreon, "send")).Status);
        Assert.Equal(HttpStatusCode.OK, (await a.ActAsync(post, patreon, "done")).Status);
        Assert.Equal("posted", (await a.AnnouncementAsync(post, patreon))["state"]!.GetValue<string>());
        var where = Assert.Single((await a.W.Owner.GetJsonAsync($"/api/blogs/{a.Blog}/posts")).Json!["announced"]![post]!.AsArray())!;
        Assert.Equal("patreon", where["network"]!.GetValue<string>());
        Assert.Equal(HttpStatusCode.Conflict, (await a.ActAsync(post, patreon, "done")).Status); // posted already
    }

    [Fact]
    public async Task The_inbox_marks_announcements_read_one_or_all_on_the_server_and_a_change_makes_one_new_again()
    {
        await using var a = await Announcing.StartAsync();
        var patreon = await a.AddOkAsync(new { network = "patreon", url = "https://www.patreon.com/someone" });
        var first = await a.OwnerPublishesAsync("First notes");
        var second = await a.OwnerPublishesAsync("Second notes");
        var third = await a.OwnerPublishesAsync("Third notes");
        await a.PassAsync(minutes: 30);
        async Task<JsonObject> InboxAsync() => (await a.W.Owner.GetJsonAsync($"/api/blogs/{a.Blog}/announce")).Json!;
        JsonNode Row(JsonObject inbox, string post) => inbox["attention"]!.AsArray().Single(x => x!["post"]!.GetValue<string>() == post)!;
        JsonNode[] Unread(JsonObject inbox) => [.. inbox["attention"]!.AsArray().Where(x => !x!["read"]!.GetValue<bool>()).Select(x => x!)];
        // Each as the Inbox showed it: its version and its post's revision.
        Task<JsonResult> MarkAsync(JsonNode[] shown) => a.W.Owner.PostJsonAsync($"/api/blogs/{a.Blog}/announce/read",
            new { seen = shown.Select(w => new { id = w["id"]!.GetValue<string>(), updated_at = w["updated_at"]!.GetValue<string>(), post_revision = w["post_revision"]!.GetValue<string>() }).ToArray() },
            csrf: true);

        // One entry per new post, none read yet.
        var inbox = await InboxAsync();
        Assert.Equal(3, inbox["attention"]!.AsArray().Count);
        Assert.Equal(3, inbox["unread"]!.GetValue<int>());

        // Mark one read: it stays listed (still waiting), after the unread ones, and stops counting.
        var marked = await MarkAsync([Row(inbox, second)]);
        Assert.Equal(HttpStatusCode.OK, marked.Status);
        Assert.Equal(1, marked.Json!["marked"]!.GetValue<int>());
        inbox = await InboxAsync();
        Assert.Equal(2, inbox["unread"]!.GetValue<int>());
        Assert.True(Row(inbox, second)["read"]!.GetValue<bool>());
        Assert.False(Row(inbox, first)["read"]!.GetValue<bool>());
        Assert.Equal(second, inbox["attention"]!.AsArray().Last()!["post"]!.GetValue<string>());
        Assert.Equal("waiting", Row(inbox, second)["state"]!.GetValue<string>());

        // A second device (another session of the same owner) sees the same.
        var phone = a.W.Host.Browser();
        await phone.SignInAsync("discord", PostTests.Owner);
        Assert.Equal(2, (await phone.GetJsonAsync($"/api/blogs/{a.Blog}/announce")).Json!["unread"]!.GetValue<int>());

        // A stale view marks nothing unseen: the words of one change after the Inbox was read; Mark all read (what it
        // showed) marks the other and leaves the changed one unread.
        var seen = await InboxAsync();
        await Task.Delay(20);
        Assert.Equal(HttpStatusCode.OK, (await a.W.Owner.SendAsync(HttpMethod.Put, $"/api/posts/{third}/announcements/{patreon}", csrf: true,
            body: new { text = "New words for Patreon https://blog.test/posts/third-notes" })).Status);
        Assert.Equal(1, (await MarkAsync(Unread(seen))).Json!["marked"]!.GetValue<int>());
        inbox = await InboxAsync();
        Assert.Equal(1, inbox["unread"]!.GetValue<int>());
        Assert.False(Row(inbox, third)["read"]!.GetValue<bool>());
        // Read now, from a fresh view; one event per mark that marked something.
        Assert.Equal(1, (await MarkAsync(Unread(inbox))).Json!["marked"]!.GetValue<int>());
        Assert.Equal(0, (await InboxAsync())["unread"]!.GetValue<int>());
        Assert.Equal(3, (await a.W.EventsAsync()).Count(e => e.Kind == "announcements_read"));
        Assert.Equal(0, (await MarkAsync([Row(await InboxAsync(), third)])).Json!["marked"]!.GetValue<int>());
        Assert.Equal(3, (await a.W.EventsAsync()).Count(e => e.Kind == "announcements_read"));

        // Something changes on a read one: its words are rewritten (the row), or the post gets another's revision (the
        // words it would post come from the post). Either makes it new again, the owner's own revision too.
        Assert.Equal(HttpStatusCode.OK, (await a.W.Owner.SendAsync(HttpMethod.Put, $"/api/posts/{third}/announcements/{patreon}", csrf: true,
            body: new { text = "Newer words https://blog.test/posts/third-notes" })).Status);
        Assert.False(Row(await InboxAsync(), third)["read"]!.GetValue<bool>());
        Assert.True(Row(await InboxAsync(), second)["read"]!.GetValue<bool>());
        await a.W.SetLevelAsync("publish");
        var read = await a.W.OkAsync("read_post", new { post = second });
        await Task.Delay(20);
        await a.W.OkAsync("edit_post", new { post = second, base_revision = read["revision"]!.GetValue<string>(), body_md = "The agent's new body." });
        inbox = await InboxAsync();
        Assert.False(Row(inbox, second)["read"]!.GetValue<bool>());
        Assert.Equal(2, inbox["unread"]!.GetValue<int>());

        // It's there on Patreon needs the post live: a post taken down says so on its row.
        Assert.True(Row(inbox, first)["post_live"]!.GetValue<bool>());
        Assert.Equal(HttpStatusCode.OK, (await a.W.OwnerPostAsync($"/api/posts/{first}/unpublish")).Status);
        Assert.False(Row(await InboxAsync(), first)["post_live"]!.GetValue<bool>());

        var seenThird = Row(await InboxAsync(), third);
        // Dismissed (Don't announce) and It's there settle them: out of the Inbox, kept with their history.
        Assert.Equal(HttpStatusCode.OK, (await a.ActAsync(third, patreon, "cancel")).Status);
        Assert.Equal(HttpStatusCode.OK, (await a.ActAsync(second, patreon, "done")).Status);
        inbox = await InboxAsync();
        Assert.Equal(first, Assert.Single(inbox["attention"]!.AsArray())!["post"]!.GetValue<string>());
        Assert.Equal("cancelled", (await a.AnnouncementAsync(third, patreon))["state"]!.GetValue<string>());

        // Only the owner marks; an id that isn't waiting is passed over; a body without ids or as_of is refused.
        Assert.Equal(HttpStatusCode.Unauthorized, (await a.W.Host.Browser().PostJsonAsync($"/api/blogs/{a.Blog}/announce/read", new { }, csrf: true)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await a.W.Owner.PostJsonAsync($"/api/blogs/{Guid.NewGuid()}/announce/read",
            new { seen = new[] { new { id = Guid.NewGuid(), updated_at = DateTimeOffset.UtcNow, post_revision = Guid.NewGuid() } } }, csrf: true)).Status);
        Assert.Equal(0, (await MarkAsync([seenThird])).Json!["marked"]!.GetValue<int>());
        Assert.Equal(HttpStatusCode.BadRequest, (await a.W.Owner.PostJsonAsync($"/api/blogs/{a.Blog}/announce/read", new { }, csrf: true)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await a.W.Owner.PostJsonAsync($"/api/blogs/{a.Blog}/announce/read",
            new { seen = new[] { new { id = seenThird["id"]!.GetValue<string>() } } }, csrf: true)).Status);
    }

    [Fact]
    public async Task A_post_an_agent_published_on_its_own_waits_for_the_owners_tap()
    {
        await using var a = await Announcing.StartAsync();
        var slack = await a.AddOkAsync(new { network = "slack", url = SlackUrl });
        await a.W.SetLevelAsync("publish");
        var draft = await a.W.DraftAsync("By myself", "Body.");
        var post = draft["id"]!.GetValue<string>();
        Assert.Equal("done", (await a.W.OkAsync("publish_post", new { post }))["status"]!.GetValue<string>());

        Assert.Equal(0, await a.PassAsync(minutes: 60));
        var row = await a.AnnouncementAsync(post, slack);
        Assert.Equal("waiting", row["state"]!.GetValue<string>());
        Assert.Equal("agent_published", row["why_waiting"]!.GetValue<string>());
        Assert.Empty(a.Networks.At("https://hooks.slack.com/"));
        Assert.Contains(await a.W.EventsAsync(), e => e.Kind == "announcement_waiting");

        // The agent has no way to send it: writing text keeps it waiting.
        Assert.Equal("waiting", (await a.W.OkAsync("write_announcement", new { post, text = "Out now." }))["announcements"]![0]!["state"]!.GetValue<string>());
        Assert.Equal(0, await a.PassAsync(minutes: 60));

        Assert.Equal(HttpStatusCode.OK, (await a.ActAsync(post, slack, "send")).Status);
        Assert.Equal(1, await a.PassAsync());
        var sent = Assert.Single(a.Networks.At("https://hooks.slack.com/"));
        Assert.StartsWith("Out now.", sent.Json["text"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_schedule_an_agent_set_waits_too_and_one_the_owner_set_does_not()
    {
        Assert.True(Announcer.OwnerVouched("account:" + Guid.NewGuid(), null));
        Assert.True(Announcer.OwnerVouched("system", "account:" + Guid.NewGuid()));
        Assert.False(Announcer.OwnerVouched("system", "connection:" + Guid.NewGuid()));
        Assert.False(Announcer.OwnerVouched("connection:" + Guid.NewGuid(), null));
        Assert.False(Announcer.OwnerVouched("system", null));

        await using var a = await Announcing.StartAsync();
        var slack = await a.AddOkAsync(new { network = "slack", url = SlackUrl });
        await a.W.SetLevelAsync("publish");
        var draft = await a.W.DraftAsync("Later", "Body.");
        var post = draft["id"]!.GetValue<string>();
        var at = DateTimeOffset.UtcNow.AddMinutes(5);
        Assert.Equal("done", (await a.W.OkAsync("schedule_post", new { post, at = at.ToString("O") }))["status"]!.GetValue<string>());
        await a.W.Host.App.Factory.Services.GetRequiredService<Scheduler>().RunOnceAsync(at.AddMinutes(1), default);
        await a.PassAsync(minutes: 60);
        Assert.Equal("waiting", (await a.AnnouncementAsync(post, slack))["state"]!.GetValue<string>());
    }

    /// <summary>A post an agent drafted and scheduled on its own, five minutes out; its id, its time and the revision it was read at.</summary>
    private static async Task<(string Post, DateTimeOffset At, string Revision)> AgentSchedulesAsync(Announcing a, string title)
    {
        await a.W.SetLevelAsync("publish");
        var draft = await a.W.DraftAsync(title, "Body.");
        var post = draft["id"]!.GetValue<string>();
        var at = DateTimeOffset.UtcNow.AddMinutes(5);
        Assert.Equal("done", (await a.W.OkAsync("schedule_post", new { post, at = at.ToString("O") }))["status"]!.GetValue<string>());
        return (post, at, draft["revision"]!.GetValue<string>());
    }

    /// <summary>The scheduler at one minute past <paramref name="at"/>: the post goes live, stamped then (so the wait runs from there).</summary>
    private static Task FireAsync(Announcing a, DateTimeOffset at) =>
        a.W.Host.App.Factory.Services.GetRequiredService<Scheduler>().RunOnceAsync(at.AddMinutes(1), default);

    private static async Task<JsonArray> AheadAsync(Announcing a) =>
        (await a.W.Owner.GetJsonAsync($"/api/blogs/{a.Blog}/announce")).Json!["ahead"]!.AsArray();

    /// <summary>"Announce when it's live", as the post's page sends it: the revision and the words the page just showed.</summary>
    private static async Task<JsonResult> ApproveAsync(Announcing a, string post, string account)
    {
        var page = (await a.W.Owner.GetJsonAsync($"/api/posts/{post}/announcements")).Json!;
        var row = page["announcements"]!.AsArray().Single(x => x!["account"]!["id"]!.GetValue<string>() == account)!;
        return await a.W.Owner.PostJsonAsync($"/api/posts/{post}/announcements/{account}/approve",
            new { revision = page["revision"]!.GetValue<string>(), text = row["text"]?.GetValue<string>() }, csrf: true);
    }

    [Fact]
    public async Task An_announcement_approved_before_an_agents_schedule_fires_goes_out_after_the_wait_without_a_tap()
    {
        await using var a = await Announcing.StartAsync();
        var slack = await a.AddOkAsync(new { network = "slack", url = SlackUrl });
        var discord = await a.AddOkAsync(new { network = "discord", url = DiscordUrl });
        var (post, at, _) = await AgentSchedulesAsync(a, "Approved ahead");

        // The Inbox names the post while its announcements would wait for the owner.
        var listed = Assert.Single(await AheadAsync(a))!;
        Assert.Equal(post, listed["post"]!.GetValue<string>());
        Assert.Equal(2, listed["accounts"]!.GetValue<int>());
        Assert.Equal("agent", (await a.W.Owner.GetJsonAsync($"/api/posts/{post}/announcements")).Json!["scheduled_by"]!.GetValue<string>());

        Assert.Equal(HttpStatusCode.OK, (await ApproveAsync(a, post, slack)).Status);
        var approved = await a.AnnouncementAsync(post, slack);
        Assert.Equal("draft", approved["state"]!.GetValue<string>());
        Assert.NotNull(approved["approved_at"]);
        Assert.Equal(1, Assert.Single(await AheadAsync(a))!["accounts"]!.GetValue<int>()); // Discord still would wait

        await FireAsync(a, at);
        Assert.Equal(0, await a.PassAsync()); // the blog's wait comes first, as for a post the owner published
        Assert.Equal("scheduled", (await a.AnnouncementAsync(post, slack))["state"]!.GetValue<string>());
        var unapproved = await a.AnnouncementAsync(post, discord);
        Assert.Equal("waiting", unapproved["state"]!.GetValue<string>());
        Assert.Equal("agent_published", unapproved["why_waiting"]!.GetValue<string>());

        Assert.Equal(1, await a.PassAsync(minutes: 30));
        Assert.Single(a.Networks.At("https://hooks.slack.com/"));
        Assert.Empty(a.Networks.At("https://discord.com/"));
        Assert.Empty(await AheadAsync(a)); // live now: nothing left to approve ahead
        Assert.Contains(await a.W.EventsAsync(), e => e.Kind == "announcement_approved" && e.Actor.StartsWith("account:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_approval_holds_when_the_agent_publishes_straight_away_instead_of_on_a_schedule()
    {
        await using var a = await Announcing.StartAsync();
        var slack = await a.AddOkAsync(new { network = "slack", url = SlackUrl });
        await a.W.SetLevelAsync("publish");
        var post = (await a.W.DraftAsync("Straight out", "Body."))["id"]!.GetValue<string>();
        Assert.Equal(HttpStatusCode.OK, (await ApproveAsync(a, post, slack)).Status);
        Assert.Equal("done", (await a.W.OkAsync("publish_post", new { post }))["status"]!.GetValue<string>());
        Assert.Equal(1, await a.PassAsync(minutes: 11));
        Assert.Equal("posted", (await a.AnnouncementAsync(post, slack))["state"]!.GetValue<string>());
    }

    [Fact]
    public async Task An_agents_revision_before_go_live_voids_the_approval_and_its_words_take_it_back()
    {
        await using var a = await Announcing.StartAsync();
        var slack = await a.AddOkAsync(new { network = "slack", url = SlackUrl });
        var discord = await a.AddOkAsync(new { network = "discord", url = DiscordUrl });
        var (post, at, revision) = await AgentSchedulesAsync(a, "Changed later");
        Assert.Equal(HttpStatusCode.OK, (await ApproveAsync(a, post, slack)).Status);
        Assert.Equal(HttpStatusCode.OK, (await ApproveAsync(a, post, discord)).Status);

        // The agent's words for Discord take that approval back: the owner approved other words.
        await a.W.OkAsync("write_announcement", new { post, text = "Agent words.", account = discord });
        Assert.Null((await a.AnnouncementAsync(post, discord))["approved_at"]);

        // The agent revises the post: Slack's approval is void, said on the page and in the Inbox.
        Assert.Equal("done", (await a.W.OkAsync("edit_post", new { post, base_revision = revision, title = "Changed under you" }))["status"]!.GetValue<string>());
        Assert.True((await a.AnnouncementAsync(post, slack))["approval_void"]!.GetValue<bool>());
        Assert.Equal(2, Assert.Single(await AheadAsync(a))!["accounts"]!.GetValue<int>());

        await FireAsync(a, at);
        Assert.Equal(0, await a.PassAsync(minutes: 60));
        var voided = await a.AnnouncementAsync(post, slack);
        Assert.Equal("waiting", voided["state"]!.GetValue<string>());
        Assert.Equal("changed_after_approval", voided["why_waiting"]!.GetValue<string>());
        // Discord's approval was taken back by the agent's words, so it waits for the plain reason, as an unapproved one
        // does: on a post an agent scheduled, "an agent published it" comes before "an agent wrote the words".
        var retracted = await a.AnnouncementAsync(post, discord);
        Assert.Equal("waiting", retracted["state"]!.GetValue<string>());
        Assert.Equal("agent_published", retracted["why_waiting"]!.GetValue<string>());
        Assert.Empty(a.Networks.At("https://hooks.slack.com/"));
        Assert.Empty(a.Networks.At("https://discord.com/"));
    }

    [Fact]
    public async Task An_agents_edit_in_the_wait_after_go_live_stops_an_announcement_its_approval_released()
    {
        await using var a = await Announcing.StartAsync();
        var slack = await a.AddOkAsync(new { network = "slack", url = SlackUrl });
        var (post, at, revision) = await AgentSchedulesAsync(a, "Fixed after");
        Assert.Equal(HttpStatusCode.OK, (await ApproveAsync(a, post, slack)).Status);
        await FireAsync(a, at);
        await a.PassAsync();
        Assert.Equal("scheduled", (await a.AnnouncementAsync(post, slack))["state"]!.GetValue<string>());

        // Live, inside the wait: the agent changes the title. The approval was for the old words, so it doesn't go out.
        Assert.Equal("done", (await a.W.OkAsync("edit_post", new { post, base_revision = revision, title = "Not what you saw" }))["status"]!.GetValue<string>());
        Assert.Equal(1, await a.PassAsync(minutes: 30)); // taken when due, and judged: it does not go out
        var row = await a.AnnouncementAsync(post, slack);
        Assert.Equal("waiting", row["state"]!.GetValue<string>());
        Assert.Equal("changed_after_approval", row["why_waiting"]!.GetValue<string>());
        Assert.Empty(a.Networks.At("https://hooks.slack.com/"));

        // The owner's own tap sends it as it is now.
        Assert.Equal(HttpStatusCode.OK, (await a.ActAsync(post, slack, "send")).Status);
        await a.PassAsync();
        Assert.Equal("posted", (await a.AnnouncementAsync(post, slack))["state"]!.GetValue<string>());
    }

    [Fact]
    public async Task On_a_post_the_owner_scheduled_an_approval_changes_nothing_and_an_agents_edit_in_the_wait_still_goes_out()
    {
        await using var a = await Announcing.StartAsync();
        var slack = await a.AddOkAsync(new { network = "slack", url = SlackUrl });
        await a.W.SetLevelAsync("publish");
        var draft = await a.W.DraftAsync("Owner's schedule", "Body.");
        var post = draft["id"]!.GetValue<string>();
        var at = DateTimeOffset.UtcNow.AddMinutes(5);
        Assert.Equal(HttpStatusCode.OK, (await a.W.Owner.PostJsonAsync($"/api/posts/{post}/schedule", new { at }, csrf: true)).Status);
        Assert.Equal(HttpStatusCode.OK, (await ApproveAsync(a, post, slack)).Status);
        await FireAsync(a, at);
        await a.PassAsync();
        // The owner vouched for it by scheduling it: the approval is moot and cleared, so approving never makes it stricter.
        var row = await a.AnnouncementAsync(post, slack);
        Assert.Equal("scheduled", row["state"]!.GetValue<string>());
        Assert.Null(row["approved_at"]);
        await a.W.OkAsync("edit_post", new { post, base_revision = draft["revision"]!.GetValue<string>(), excerpt = "A fix in the wait." });
        Assert.Equal(1, await a.PassAsync(minutes: 30));
        Assert.Single(a.Networks.At("https://hooks.slack.com/"));
    }

    [Fact]
    public async Task A_writers_edit_after_the_approval_voids_it_and_a_writer_cannot_approve()
    {
        await using var a = await Announcing.StartAsync();
        var slack = await a.AddOkAsync(new { network = "slack", url = SlackUrl });
        var invite = await a.W.Owner.PostJsonAsync($"/api/blogs/{a.Blog}/invitations", new { role = "writer" }, csrf: true);
        var link = invite.Json!["link"]!.GetValue<string>();
        var writer = a.W.Host.Browser();
        var begin = await writer.PostJsonAsync("/api/auth/invite", new { token = link[(link.LastIndexOf('/') + 1)..], provider = "discord" });
        Assert.Equal("/admin?joined=1", (await writer.CompleteAtProviderAsync(new Uri(begin.Json!["url"]!.GetValue<string>()),
            new StubAccount("400000000000000009", "Wren", null))).Location);
        var made = (await writer.PostJsonAsync($"/api/blogs/{a.Blog}/posts", new { title = "Wren's post", body_md = "Words." }, csrf: true)).Json!["post"]!;
        var post = made["id"]!.GetValue<string>();

        Assert.Equal(HttpStatusCode.OK, (await ApproveAsync(a, post, slack)).Status);
        // Only the owner approves: the writer's session doesn't reach the route at all.
        var page = (await a.W.Owner.GetJsonAsync($"/api/posts/{post}/announcements")).Json!;
        var theirs = await writer.PostJsonAsync($"/api/posts/{post}/announcements/{slack}/approve",
            new { revision = page["revision"]!.GetValue<string>(), text = (string?)null }, csrf: true);
        Assert.Equal(HttpStatusCode.NotFound, theirs.Status);

        // The writer rewrites the title after the owner approved: a person, but not the approver.
        Assert.Equal(HttpStatusCode.OK, (await writer.SendAsync(HttpMethod.Patch, $"/api/posts/{post}", csrf: true,
            body: new { base_revision = made["revision"]!.GetValue<string>(), title = "Wren changed it" })).Status);
        Assert.True((await a.AnnouncementAsync(post, slack))["approval_void"]!.GetValue<bool>());

        // The owner's agent publishes it on its own: the approval doesn't hold, so it waits.
        await a.W.SetLevelAsync("publish");
        Assert.Equal("done", (await a.W.OkAsync("publish_post", new { post }))["status"]!.GetValue<string>());
        await a.PassAsync(minutes: 30);
        var row = await a.AnnouncementAsync(post, slack);
        Assert.Equal("waiting", row["state"]!.GetValue<string>());
        Assert.Equal("changed_after_approval", row["why_waiting"]!.GetValue<string>());
        Assert.Empty(a.Networks.At("https://hooks.slack.com/"));
        Assert.DoesNotContain(await a.W.EventsAsync(), e => e.Kind == "announcement_approved" && !e.Actor.StartsWith("account:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_approval_from_a_page_that_is_out_of_date_is_refused()
    {
        await using var a = await Announcing.StartAsync();
        var slack = await a.AddOkAsync(new { network = "slack", url = SlackUrl });
        var (post, _, revision) = await AgentSchedulesAsync(a, "Moving target");
        var page = (await a.W.Owner.GetJsonAsync($"/api/posts/{post}/announcements")).Json!;
        var seen = page["revision"]!.GetValue<string>();

        // The agent saves a revision after the page loaded: the tap is refused, and nothing is approved.
        await a.W.OkAsync("edit_post", new { post, base_revision = revision, title = "After you looked" });
        var stale = await a.W.Owner.PostJsonAsync($"/api/posts/{post}/announcements/{slack}/approve", new { revision = seen, text = (string?)null }, csrf: true);
        Assert.Equal(HttpStatusCode.Conflict, stale.Status);
        Assert.Null((await a.AnnouncementAsync(post, slack))["approved_at"]);

        // Words the agent writes after the page loaded: refused too.
        page = (await a.W.Owner.GetJsonAsync($"/api/posts/{post}/announcements")).Json!;
        await a.W.OkAsync("write_announcement", new { post, text = "Words you haven't read.", account = slack });
        var unread = await a.W.Owner.PostJsonAsync($"/api/posts/{post}/announcements/{slack}/approve",
            new { revision = page["revision"]!.GetValue<string>(), text = (string?)null }, csrf: true);
        Assert.Equal(HttpStatusCode.Conflict, unread.Status);
        Assert.Null((await a.AnnouncementAsync(post, slack))["approved_at"]);
    }

    [Fact]
    public async Task Approving_again_after_a_voiding_revision_holds_and_taking_it_back_leaves_the_post_as_if_never_approved()
    {
        await using var a = await Announcing.StartAsync();
        var notes = await SectionAsync(a, "Field notes");
        var slack = await a.AddOkAsync(new { network = "slack", url = SlackUrl });
        var discord = await a.AddOkAsync(new { network = "discord", url = DiscordUrl });
        Assert.Equal(HttpStatusCode.OK, (await KeepToAsync(a, discord, notes)).Status); // the post is in no section
        var (post, at, revision) = await AgentSchedulesAsync(a, "Seen twice");

        // Out of the post's sections, Discord says so; the owner may still approve it for this post, their own call.
        Assert.False((await a.AnnouncementAsync(post, discord))["in_scope"]!.GetValue<bool>());
        Assert.True((await a.AnnouncementAsync(post, slack))["in_scope"]!.GetValue<bool>());
        Assert.Equal(1, Assert.Single(await AheadAsync(a))!["accounts"]!.GetValue<int>()); // Discord isn't counted

        Assert.Equal(HttpStatusCode.OK, (await ApproveAsync(a, post, slack)).Status);
        await a.W.OkAsync("edit_post", new { post, base_revision = revision, title = "Edited" });
        Assert.True((await a.AnnouncementAsync(post, slack))["approval_void"]!.GetValue<bool>());
        Assert.Equal(HttpStatusCode.OK, (await ApproveAsync(a, post, slack)).Status); // seen as it is now
        Assert.False((await a.AnnouncementAsync(post, slack))["approval_void"]!.GetValue<bool>());

        // Approved and then taken back: the row the approval made reads as none, so the out-of-scope account stays out.
        Assert.Equal(HttpStatusCode.OK, (await ApproveAsync(a, post, discord)).Status);
        Assert.Equal(HttpStatusCode.OK, (await a.ActAsync(post, discord, "unapprove")).Status);
        Assert.Equal("none", (await a.AnnouncementAsync(post, discord))["state"]!.GetValue<string>());
        Assert.Equal(HttpStatusCode.Conflict, (await a.ActAsync(post, discord, "unapprove")).Status);

        await FireAsync(a, at);
        Assert.Equal(1, await a.PassAsync(minutes: 30));
        Assert.Single(a.Networks.At("https://hooks.slack.com/"));
        Assert.Equal("none", (await a.AnnouncementAsync(post, discord))["state"]!.GetValue<string>());
    }

    [Fact]
    public async Task Cancelled_then_approved_then_taken_back_stays_cancelled()
    {
        await using var a = await Announcing.StartAsync();
        var slack = await a.AddOkAsync(new { network = "slack", url = SlackUrl });
        var post = (await a.W.DraftAsync("Not this one", "Body."))["id"]!.GetValue<string>();
        await a.W.OkAsync("write_announcement", new { post, text = "Agent draft.", account = slack });
        Assert.Equal(HttpStatusCode.OK, (await a.ActAsync(post, slack, "cancel")).Status);
        Assert.Equal(HttpStatusCode.OK, (await ApproveAsync(a, post, slack)).Status);
        Assert.Equal(HttpStatusCode.OK, (await a.ActAsync(post, slack, "unapprove")).Status);
        Assert.Equal("cancelled", (await a.AnnouncementAsync(post, slack))["state"]!.GetValue<string>());

        Assert.Equal(HttpStatusCode.OK, (await a.W.OwnerPostAsync($"/api/posts/{post}/publish")).Status);
        await a.PassAsync(minutes: 30);
        Assert.Equal("cancelled", (await a.AnnouncementAsync(post, slack))["state"]!.GetValue<string>());
        Assert.Empty(a.Networks.At("https://hooks.slack.com/"));
    }

    [Fact]
    public async Task The_owners_words_set_back_to_the_default_still_announce_on_an_account_that_doesnt_announce_new_posts()
    {
        await using var a = await Announcing.StartAsync();
        var slack = await a.AddOkAsync(new { network = "slack", url = SlackUrl });
        Assert.Equal(HttpStatusCode.OK, (await a.W.Owner.SendAsync(HttpMethod.Patch, $"/api/blogs/{a.Blog}/social-accounts/{slack}", csrf: true,
            body: new { auto = false })).Status);
        var post = (await a.W.DraftAsync("Chosen by hand", "Body."))["id"]!.GetValue<string>();
        Assert.Equal(HttpStatusCode.OK, (await a.W.Owner.SendAsync(HttpMethod.Put, $"/api/posts/{post}/announcements/{slack}", csrf: true,
            body: new { text = "Mine." })).Status);
        Assert.Equal(HttpStatusCode.OK, (await a.W.Owner.SendAsync(HttpMethod.Put, $"/api/posts/{post}/announcements/{slack}", csrf: true,
            body: new { text = (string?)null })).Status);
        Assert.Equal(HttpStatusCode.OK, (await a.W.OwnerPostAsync($"/api/posts/{post}/publish")).Status);
        Assert.Equal(1, await a.PassAsync(minutes: 11));
        Assert.Equal("posted", (await a.AnnouncementAsync(post, slack))["state"]!.GetValue<string>());
    }

    [Fact]
    public async Task An_account_kept_to_other_sections_goes_out_when_the_owner_approved_it_for_this_post()
    {
        await using var a = await Announcing.StartAsync();
        var notes = await SectionAsync(a, "Field notes");
        var discord = await a.AddOkAsync(new { network = "discord", url = DiscordUrl });
        Assert.Equal(HttpStatusCode.OK, (await KeepToAsync(a, discord, notes)).Status);
        var (post, at, _) = await AgentSchedulesAsync(a, "Outside the section");
        Assert.Equal(HttpStatusCode.OK, (await ApproveAsync(a, post, discord)).Status);
        await FireAsync(a, at);
        Assert.Equal(1, await a.PassAsync(minutes: 30));
        Assert.Equal("posted", (await a.AnnouncementAsync(post, discord))["state"]!.GetValue<string>());
    }

    [Fact]
    public async Task Approving_ahead_is_refused_on_a_live_post_a_post_that_was_live_before_and_Patreon()
    {
        await using var a = await Announcing.StartAsync();
        var slack = await a.AddOkAsync(new { network = "slack", url = SlackUrl });
        var patreon = await a.AddOkAsync(new { network = "patreon", url = "https://www.patreon.com/someone" });

        var live = await a.OwnerPublishesAsync("Live already");
        Assert.Equal(HttpStatusCode.Conflict, (await ApproveAsync(a, live, slack)).Status);

        // Taken down: it was announced (or could have been) the first time, so an approval would never be used.
        Assert.Equal(HttpStatusCode.OK, (await a.W.OwnerPostAsync($"/api/posts/{live}/unpublish")).Status);
        var again = await ApproveAsync(a, live, slack);
        Assert.Equal(HttpStatusCode.Conflict, again.Status);
        Assert.Contains("live before", again.Json!["detail"]!.GetValue<string>());

        var draft = (await a.W.DraftAsync("Not yet", "Body."))["id"]!.GetValue<string>();
        Assert.Equal(HttpStatusCode.Conflict, (await ApproveAsync(a, draft, patreon)).Status);
        Assert.Equal(HttpStatusCode.OK, (await ApproveAsync(a, draft, slack)).Status);
        Assert.Contains(await a.W.EventsAsync(), e => e.Kind == "announcement_approved");
    }

    [Fact]
    public async Task Words_an_agent_wrote_wait_for_the_owner_even_on_a_post_the_owner_published()
    {
        await using var a = await Announcing.StartAsync();
        var discord = await a.AddOkAsync(new { network = "discord", url = DiscordUrl });
        var slack = await a.AddOkAsync(new { network = "slack", url = SlackUrl });

        // Before it is live: a draft for one account.
        var draft = await a.W.DraftAsync("Written ahead", "Body.");
        var post = draft["id"]!.GetValue<string>();
        var wrote = await a.W.OkAsync("write_announcement", new { post, text = "My words for Slack.", account = slack });
        Assert.Equal("draft", wrote["announcements"]![0]!["state"]!.GetValue<string>());
        Assert.Equal(HttpStatusCode.OK, (await a.W.OwnerPostAsync($"/api/posts/{post}/publish")).Status);

        await a.PassAsync(minutes: 11);
        // The account without agent words went out; the one with them waits.
        Assert.Single(a.Networks.At("https://discord.com/api/v10/webhooks/"));
        Assert.Empty(a.Networks.At("https://hooks.slack.com/"));
        var row = await a.AnnouncementAsync(post, slack);
        Assert.Equal("waiting", row["state"]!.GetValue<string>());
        Assert.Equal("agent_text", row["why_waiting"]!.GetValue<string>());

        // And on a scheduled one: an agent's words stop it.
        var second = await a.OwnerPublishesAsync("Second");
        await a.PassAsync();
        Assert.Equal("scheduled", (await a.AnnouncementAsync(second, discord))["state"]!.GetValue<string>());
        await a.W.OkAsync("write_announcement", new { post = second, text = "Agent says hi.", account = discord });
        Assert.Equal("waiting", (await a.AnnouncementAsync(second, discord))["state"]!.GetValue<string>());
        await a.PassAsync(minutes: 60); // the second post's Slack announcement goes; its Discord one doesn't
        Assert.Single(a.Networks.At("https://discord.com/api/v10/webhooks/"));
        Assert.Equal("waiting", (await a.AnnouncementAsync(second, discord))["state"]!.GetValue<string>());

        // An agent can't set it back to the default to slip past the tap.
        Assert.True((await a.W.ToolAsync("write_announcement", new { post = second, text = "", account = discord })).Refused);

        Assert.Equal(HttpStatusCode.OK, (await a.ActAsync(post, slack, "send")).Status);
        await a.PassAsync();
        Assert.Contains(a.Networks.At("https://hooks.slack.com/"), r => r.Json["text"]!.GetValue<string>().StartsWith("My words for Slack.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_writers_agent_writes_announcements_only_on_its_writers_posts_and_a_refusal_stops_nothing()
    {
        await using var a = await Announcing.StartAsync();
        var discord = await a.AddOkAsync(new { network = "discord", url = DiscordUrl });
        var post = await a.OwnerPublishesAsync();
        await a.PassAsync();
        Assert.Equal("scheduled", (await a.AnnouncementAsync(post, discord))["state"]!.GetValue<string>());

        // A writer joins and connects their own agent.
        var invite = await a.W.Owner.PostJsonAsync($"/api/blogs/{a.Blog}/invitations", new { role = "writer" }, csrf: true);
        var link = invite.Json!["link"]!.GetValue<string>();
        var writer = a.W.Host.Browser();
        var begin = await writer.PostJsonAsync("/api/auth/invite", new { token = link[(link.LastIndexOf('/') + 1)..], provider = "discord" });
        Assert.Equal("/admin?joined=1", (await writer.CompleteAtProviderAsync(new Uri(begin.Json!["url"]!.GetValue<string>()),
            new StubAccount("400000000000000009", "Wren", null))).Location);
        var agent = await ConnectionTests.ConnectAsync(writer, "Wren's Claude");

        async Task<(bool Refused, JsonObject Body)> WriteAsync(string target, string text)
        {
            var result = await ConnectionTests.RpcResultAsync(await ConnectionTests.McpAsync(a.W.Host, agent.AccessToken, "tools/call",
                new { name = "write_announcement", arguments = new { post = target, text, account = discord } }));
            return (result["isError"]?.GetValue<bool>() == true, JsonNode.Parse(result["content"]![0]!["text"]!.GetValue<string>())!.AsObject());
        }

        // On the owner's post: refused, and the scheduled announcement is not stopped or changed.
        var (refused, body) = await WriteAsync(post, "Hijack.");
        Assert.True(refused, body.ToJsonString());
        Assert.Contains("someone else's", body["message"]!.GetValue<string>());
        var untouched = await a.AnnouncementAsync(post, discord);
        Assert.Equal("scheduled", untouched["state"]!.GetValue<string>());
        Assert.Null(untouched["text"]);

        // On their own post: allowed, and their words wait for the owner as any agent's do.
        var own = (await ConnectionTests.CallToolAsync(a.W.Host, agent.AccessToken, "create_draft", new { title = "Wren's own", body_md = "Words." }))["post"]!;
        var (ok, wrote) = await WriteAsync(own["id"]!.GetValue<string>(), "My words.");
        Assert.False(ok, wrote.ToJsonString());
        Assert.Equal("draft", wrote["announcements"]![0]!["state"]!.GetValue<string>());
        Assert.Equal($"connection:{agent.Id}", wrote["announcements"]![0]!["text_by"]!.GetValue<string>());
    }

    [Fact]
    public async Task The_owner_is_told_what_waits_for_them_unless_it_stopped_waiting_first()
    {
        await using var a = await Announcing.StartAsync();
        var slack = await a.AddOkAsync(new { network = "slack", url = SlackUrl, label = "Team Slack" });
        var notify = await a.W.Owner.PostJsonAsync($"/api/blogs/{a.Blog}/channels",
            new { kind = "discord", label = "Me", url = "https://discord.com/api/webhooks/42/notify-token", events = new[] { "announcement_waiting" } }, csrf: true);
        Assert.Equal(HttpStatusCode.OK, notify.Status);
        var notifier = a.W.Host.App.Factory.Services.GetRequiredService<AgentBlog.Notify.Notifier>();
        await notifier.RunOnceAsync(default); // what the setup itself said

        await a.W.SetLevelAsync("publish");
        var first = (await a.W.DraftAsync("Agent post", "Body."))["id"]!.GetValue<string>();
        await a.W.OkAsync("publish_post", new { post = first });
        await a.PassAsync();
        await notifier.RunOnceAsync(default);
        var told = Assert.Single(a.Notified.At("https://discord.com/api/webhooks/42/"));
        Assert.Equal("“Agent post” waits to be announced on Team Slack", told.Json["embeds"]![0]!["title"]!.GetValue<string>());

        // Sent before the notifier came round: judged when it is sent, so it isn't.
        var second = (await a.W.DraftAsync("Second agent post", "Body."))["id"]!.GetValue<string>();
        await a.W.OkAsync("publish_post", new { post = second });
        await a.PassAsync();
        Assert.Equal(HttpStatusCode.OK, (await a.ActAsync(second, slack, "send")).Status);
        await notifier.RunOnceAsync(default);
        Assert.Single(a.Notified.At("https://discord.com/api/webhooks/42/"));
    }

    [Fact]
    public async Task A_post_taken_down_before_it_is_due_is_skipped_and_nothing_is_sent()
    {
        await using var a = await Announcing.StartAsync();
        var discord = await a.AddOkAsync(new { network = "discord", url = DiscordUrl });
        var post = await a.OwnerPublishesAsync();
        await a.PassAsync();
        Assert.Equal(HttpStatusCode.OK, (await a.W.OwnerPostAsync($"/api/posts/{post}/unpublish")).Status);

        await a.PassAsync(minutes: 11);
        var row = await a.AnnouncementAsync(post, discord);
        Assert.Equal("skipped", row["state"]!.GetValue<string>());
        Assert.Equal("The post isn't live any more.", row["error"]!.GetValue<string>());
        Assert.Empty(a.Networks.At("https://discord.com/"));
    }

    [Fact]
    public async Task A_removed_account_is_cancelled_and_forgotten_and_a_new_one_hears_only_newer_posts()
    {
        await using var a = await Announcing.StartAsync();
        var discord = await a.AddOkAsync(new { network = "discord", url = DiscordUrl });
        var post = await a.OwnerPublishesAsync();
        // After the post went live, before the worker read it: still too late for this post.
        var slack = await a.AddOkAsync(new { network = "slack", url = SlackUrl });
        await a.PassAsync();
        Assert.Equal(HttpStatusCode.NoContent,
            (await a.W.Owner.SendAsync(HttpMethod.Delete, $"/api/blogs/{a.Blog}/social-accounts/{discord}", csrf: true)).Status);
        Assert.Equal(0L, await a.SqlAsync<long>("SELECT count(*) FROM social_secret WHERE account_id = @id", new { id = Guid.Parse(discord) }));
        Assert.Equal("cancelled", await a.SqlAsync<string>("SELECT state FROM announcement WHERE account_id = @id", new { id = Guid.Parse(discord) }));

        await a.PassAsync(minutes: 30);
        Assert.Empty(a.Networks.At("https://discord.com/"));
        Assert.Equal("none", (await a.AnnouncementAsync(post, slack))["state"]!.GetValue<string>());
        Assert.Empty(a.Networks.At("https://hooks.slack.com/"));

        // The owner can still send an older post by hand.
        Assert.Equal(HttpStatusCode.OK, (await a.ActAsync(post, slack, "send")).Status);
        await a.PassAsync();
        Assert.Single(a.Networks.At("https://hooks.slack.com/"));
    }

    [Fact]
    public async Task An_account_removed_while_its_announcement_is_on_the_way_is_judged_at_the_send()
    {
        await using var a = await Announcing.StartAsync();
        var discord = await a.AddOkAsync(new { network = "discord", url = DiscordUrl });
        var post = await a.OwnerPublishesAsync();
        await a.PassAsync();
        // The race the removal's own cancel can't close: the row is already scheduled when the account goes.
        await a.SqlAsync<int>("UPDATE social_account SET removed_at = now() WHERE id = @id RETURNING 1", new { id = Guid.Parse(discord) });
        await a.PassAsync(minutes: 11);
        Assert.Equal("cancelled", await a.SqlAsync<string>("SELECT state FROM announcement WHERE account_id = @id", new { id = Guid.Parse(discord) }));
        Assert.Empty(a.Networks.At("https://discord.com/"));
    }

    [Fact]
    public async Task A_lost_answer_is_unconfirmed_until_the_owner_looks_and_never_resent_on_its_own()
    {
        await using var a = await Announcing.StartAsync();
        var slack = await a.AddOkAsync(new { network = "slack", url = SlackUrl });
        var post = await a.OwnerPublishesAsync();
        a.Networks.Fail = r => r.Url.StartsWith("https://hooks.slack.com/", StringComparison.Ordinal) ? new HttpRequestException("reset") : null;
        await a.PassAsync(minutes: 11);
        a.Networks.Fail = null;
        Assert.Single(a.Networks.At("https://hooks.slack.com/"));
        // The connection broke after sending: it may be up, so it is tried again on the schedule…
        Assert.Equal("scheduled", (await a.AnnouncementAsync(post, slack))["state"]!.GetValue<string>());
        await a.PassAsync(minutes: 20);
        // …and that resumed try can't ask a webhook, so it stops as unconfirmed without sending.
        var row = await a.AnnouncementAsync(post, slack);
        Assert.Equal("unconfirmed", row["state"]!.GetValue<string>());
        Assert.Single(a.Networks.At("https://hooks.slack.com/"));
        Assert.Equal(0, await a.PassAsync(minutes: 60));
        Assert.Contains(await a.W.EventsAsync(), e => e.Kind == "announcement_unconfirmed");

        Assert.Equal(HttpStatusCode.Conflict, (await a.ActAsync(post, slack, "send")).Status);
        Assert.Equal(HttpStatusCode.OK, (await a.ActAsync(post, slack, "resend")).Status);
        await a.PassAsync();
        Assert.Equal(2, a.Networks.At("https://hooks.slack.com/").Count);
        Assert.Equal("posted", (await a.AnnouncementAsync(post, slack))["state"]!.GetValue<string>());
    }

    [Fact]
    public async Task It_s_there_marks_an_unconfirmed_one_posted_without_sending()
    {
        await using var a = await Announcing.StartAsync();
        var slack = await a.AddOkAsync(new { network = "slack", url = SlackUrl });
        var post = await a.OwnerPublishesAsync();
        a.Networks.Fail = _ => new HttpRequestException("reset");
        await a.PassAsync(minutes: 11);
        a.Networks.Fail = null;
        await a.PassAsync(minutes: 20);
        Assert.Equal(HttpStatusCode.OK, (await a.ActAsync(post, slack, "done")).Status);
        Assert.Equal("posted", (await a.AnnouncementAsync(post, slack))["state"]!.GetValue<string>());
        Assert.Equal(0, await a.PassAsync(minutes: 60));
        Assert.Single(a.Networks.At("https://hooks.slack.com/"));
    }

    [Fact]
    public async Task A_rate_limit_waits_and_refused_credentials_fail_on_the_account()
    {
        await using var a = await Announcing.StartAsync();
        var discord = await a.AddOkAsync(new { network = "discord", url = DiscordUrl });
        var post = await a.OwnerPublishesAsync();
        a.Networks.Answer = _ => SocialStub.Json("""{"message":"You are being rate limited.","retry_after":3600,"global":false}""", HttpStatusCode.TooManyRequests);
        await a.PassAsync(minutes: 11);
        var row = await a.AnnouncementAsync(post, discord);
        Assert.Equal("scheduled", row["state"]!.GetValue<string>());
        // Discord's hour, not the schedule's first minute.
        Assert.True(DateTime.Parse(row["due_at"]!.GetValue<string>()).ToUniversalTime() > DateTime.UtcNow.AddMinutes(50));
        Assert.Single(a.Networks.At("https://discord.com/"));

        a.Networks.Answer = _ => SocialStub.Json("""{"message":"Unknown Webhook","code":10015}""", HttpStatusCode.NotFound);
        await a.PassAsync(minutes: 120);
        row = await a.AnnouncementAsync(post, discord);
        Assert.Equal("failed", row["state"]!.GetValue<string>());
        Assert.Contains("Unknown Webhook", row["error"]!.GetValue<string>());
        Assert.Contains("Unknown Webhook", row["account"]!["last_error"]!.GetValue<string>());
        Assert.Contains(await a.W.EventsAsync(), e => e.Kind == "announcement_failed");
    }

    [Fact]
    public async Task The_default_text_shortens_to_fit_and_the_owners_own_text_is_refused_when_it_does_not()
    {
        await using var a = await Announcing.StartAsync();
        var bluesky = await a.AddOkAsync(new { network = "bluesky", handle = "blog.bsky.social", password = "abcd-efgh-ijkl-mnop" });
        var draft = await a.W.DraftAsync("A title", "Body.");
        var post = draft["id"]!.GetValue<string>();
        var excerpt = new string('x', 290);
        Assert.Equal("done", (await a.W.OkAsync("edit_post", new { post, base_revision = draft["revision"]!.GetValue<string>(), excerpt }))["status"]!.GetValue<string>());

        var composed = (await a.AnnouncementAsync(post, bluesky))["composed"]!;
        Assert.True(composed["fits"]!.GetValue<bool>());
        Assert.DoesNotContain("xxxx", composed["text"]!.GetValue<string>()); // the excerpt went
        Assert.StartsWith("A title", composed["text"]!.GetValue<string>());

        var tooLong = await a.W.Owner.SendAsync(HttpMethod.Put, $"/api/posts/{post}/announcements/{bluesky}", csrf: true, body: new { text = new string('y', 400) });
        Assert.Equal(HttpStatusCode.BadRequest, tooLong.Status);
        Assert.Contains("300", tooLong.Json!["detail"]!.GetValue<string>());
    }

    [Fact]
    public async Task Credentials_are_sealed_never_returned_and_an_account_password_is_refused()
    {
        await using var a = await Announcing.StartAsync();
        Assert.Equal(HttpStatusCode.BadRequest, (await a.AddAsync(new { network = "bluesky", handle = "me.bsky.social", password = "my-real-password" })).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await a.AddAsync(new { network = "discord", url = "https://evil.example/api/webhooks/1/t" })).Status);
        await a.AddOkAsync(new { network = "discord", url = DiscordUrl });
        await a.AddOkAsync(new { network = "telegram", token = "123456:AAH-telegram-secret_part", chat = "@blogchan" });

        var screen = (await a.W.Owner.GetJsonAsync($"/api/blogs/{a.Blog}/announce")).Json!.ToJsonString();
        Assert.DoesNotContain("announce-secret-token", screen);
        Assert.DoesNotContain("telegram-secret", screen);
        Assert.Contains("@blogchan", screen);
        await using var conn = new NpgsqlConnection(a.W.Host.App.OwnerConnectionString);
        foreach (var stored in await conn.QueryAsync<byte[]>("SELECT ciphertext FROM social_secret"))
        {
            Assert.DoesNotContain("announce-secret-token", Encoding.UTF8.GetString(stored));
            Assert.DoesNotContain("telegram-secret", Encoding.UTF8.GetString(stored));
        }
    }

    [Fact]
    public async Task Without_a_master_key_the_screen_says_what_to_set_and_the_blog_runs()
    {
        await using var a = await Announcing.StartAsync(secrets: false);
        var screen = (await a.W.Owner.GetJsonAsync($"/api/blogs/{a.Blog}/announce")).Json!;
        Assert.False(screen["available"]!.GetValue<bool>());
        Assert.Contains("Blog__Secrets__MasterKey", screen["reason"]!.GetValue<string>());
        Assert.Equal(HttpStatusCode.Conflict, (await a.AddAsync(new { network = "slack", url = SlackUrl })).Status);
        await a.OwnerPublishesAsync();
        Assert.Equal(0, await a.PassAsync(minutes: 30));
    }

    [Fact]
    public async Task A_blog_with_no_public_address_fails_with_that_reason()
    {
        await using var a = await Announcing.StartAsync();
        var discord = await a.AddOkAsync(new { network = "discord", url = DiscordUrl });
        var post = await a.OwnerPublishesAsync();
        await a.PassAsync();
        // The server forgets its address (a self-hoster who never set it): read live, as the worker reads it.
        var config = a.W.Host.App.Factory.Services.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>();
        config["Blog:PublicUrl"] = "";
        await a.PassAsync(minutes: 11);
        config["Blog:PublicUrl"] = SignInHost.PublicUrl;
        var row = await a.AnnouncementAsync(post, discord);
        Assert.Equal("failed", row["state"]!.GetValue<string>());
        Assert.Contains("Blog__PublicUrl", row["error"]!.GetValue<string>());
        Assert.Empty(a.Networks.At("https://discord.com/"));
    }
}
