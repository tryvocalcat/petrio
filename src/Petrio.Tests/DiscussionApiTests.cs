using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Dapper;
using Petrio.Data;
using Petrio.Federation;
using Petrio.Services;

namespace Petrio.Tests;

public sealed class DiscussionApiTests : IDisposable
{
    private readonly TestApp _app = new();

    public void Dispose() => _app.Dispose();

    private static object Comment(string content = "Hello <script>alert(1)</script>") =>
        new { content, @public = true, request = Guid.NewGuid().ToString() };

    [Fact]
    public async Task GivenPosts_WhenSortingByRecentComments_UsesVisibleRepliesAndKeepsUncommentedPostsLast()
    {
        var reader = _app.Browser();
        using (var connection = _app.Database.Open())
        {
            connection.Execute("""
                INSERT INTO threads (id, url, title, published, legacy)
                VALUES ('older', 'https://blog.example/older', 'Older', '2020-01-01T00:00:00Z', 'https://blog.example/n/older'),
                       ('newer', 'https://blog.example/newer', 'Newer', '2027-01-01T00:00:00Z', 'https://blog.example/n/newer'),
                       ('empty', 'https://blog.example/empty', 'Empty', '2028-01-01T00:00:00Z', 'https://blog.example/n/empty');
                INSERT INTO comments (id, thread, actor, name, content, published, status, parentid)
                VALUES ('root', @post, 'actor', 'Reader', 'Root', '2026-01-01T00:00:00Z', 'visible', NULL),
                       ('reply', @post, 'actor', 'Reader', 'Reply', '2026-12-01T02:00:00+02:00', 'visible', 'root'),
                       ('other', 'older', 'actor', 'Reader', 'Comment', '2026-11-30T23:30:00Z', 'visible', NULL),
                       ('pending', 'newer', 'actor', 'Reader', 'Pending', '2030-01-01T00:00:00Z', 'pending', NULL),
                       ('deleted', 'empty', 'actor', 'Reader', 'Deleted', '2031-01-01T00:00:00Z', 'deleted', NULL);
                """, new { post = TestApp.PostId });
        }

        var recent = await (await reader.SendAsync(HttpMethod.Get, "/api/posts?recentComments=true"))
            .Content.ReadFromJsonAsync<JsonArray>();
        var defaultOrder = await (await reader.SendAsync(HttpMethod.Get, "/api/posts"))
            .Content.ReadFromJsonAsync<JsonArray>();

        Assert.Equal(new[] { TestApp.PostId, "older", "empty", "newer" },
            recent!.Select(post => post!["id"]!.GetValue<string>()));
        Assert.Equal(new[] { "empty", "newer", TestApp.PostId, "older" },
            defaultOrder!.Select(post => post!["id"]!.GetValue<string>()));
    }

    [Fact]
    public async Task GivenPublicComment_WhenOpeningPermalink_RedirectsAndPreservesActivityPubIdentity()
    {
        var author = _app.Browser();
        author.SignIn();
        var created = await author.PostAsync($"/api/thread/{TestApp.PostId}/comments", Comment());
        var id = (await created.Content.ReadFromJsonAsync<JsonObject>())!["id"]!.GetValue<string>();
        var permalink = await author.SendAsync(HttpMethod.Get, $"/comments/{id}");
        var note = _app.Get<IActivityPubDocuments>().Note(id)!;
        var location = await author.GetJsonAsync($"/api/thread/{TestApp.PostId}/comments/{id}/location");
        await author.SendAsync(HttpMethod.Delete, $"/api/comments/{id}");
        var removed = await author.SendAsync(HttpMethod.Get, $"/comments/{id}");
        var removedLocation = await author.SendAsync(HttpMethod.Get, $"/api/thread/{TestApp.PostId}/comments/{id}/location");

        Assert.Equal(HttpStatusCode.Redirect, permalink.StatusCode);
        Assert.Equal($"{TestApp.PostUrl}#comment-{id}", permalink.Headers.Location!.ToString());
        Assert.Equal($"{TestApp.Origin}/ap/notes/{id}", note["id"]!.GetValue<string>());
        Assert.Equal($"{TestApp.Origin}/comments/{id}", note["url"]!.GetValue<string>());
        Assert.Equal(0, location["offset"]!.GetValue<int>());
        Assert.Equal(HttpStatusCode.NotFound, removed.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, removedLocation.StatusCode);
    }

    [Fact]
    public async Task GivenPendingComment_WhenOpeningPermalink_DoesNotRevealItEvenToAuthor()
    {
        using var app = new TestApp(moderated: true);
        var author = app.Browser();
        author.SignIn();
        var created = await author.PostAsync($"/api/thread/{TestApp.PostId}/comments", Comment());
        var id = (await created.Content.ReadFromJsonAsync<JsonObject>())!["id"]!.GetValue<string>();
        var permalink = await author.SendAsync(HttpMethod.Get, $"/comments/{id}");
        var location = await author.SendAsync(HttpMethod.Get, $"/api/thread/{TestApp.PostId}/comments/{id}/location");
        Assert.Equal(HttpStatusCode.NotFound, permalink.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, location.StatusCode);
    }

    [Fact]
    public async Task GivenLaterReply_WhenLocating_ReturnsCorrectPagesIncludingRemovedParent()
    {
        var reader = _app.Browser();
        var user = reader.SignIn();
        using (var connection = _app.Database.Open())
        {
            for (var i = 0; i < 52; i++)
            {
                connection.Execute("""
                    INSERT INTO comments(id, thread, owner, actor, name, content, published, status)
                    VALUES (@id, @thread, @owner, 'actor', 'Reader', 'Comment', @published, @status)
                    """, new
                {
                    id = $"root-{i:D2}", thread = TestApp.PostId, owner = user.Id,
                    published = $"2026-01-01T00:{i:D2}:00Z", status = i == 51 ? "deleted" : "visible",
                });
            }
            for (var i = 0; i < 52; i++)
            {
                connection.Execute("""
                    INSERT INTO comments(id, thread, owner, actor, name, content, published, status, parentid)
                    VALUES (@id, @thread, @owner, 'actor', 'Reader', 'Reply', @published, 'visible', 'root-51')
                    """, new { id = $"reply-{i:D2}", thread = TestApp.PostId, owner = user.Id, published = $"2026-01-01T00:{i:D2}:00Z" });
            }
        }

        var location = await reader.GetJsonAsync($"/api/thread/{TestApp.PostId}/comments/reply-51/location");
        var parents = await reader.GetJsonAsync($"/api/thread/{TestApp.PostId}?offset={location["offset"]}");
        var replies = await reader.GetJsonAsync($"/api/thread/{TestApp.PostId}?parentId=root-51&offset={location["replyOffset"]}");
        var wrongThread = await reader.SendAsync(HttpMethod.Get, "/api/thread/ffffffffffffffffffffffffffffffff/comments/reply-51/location");
        Assert.Equal(50, location["offset"]!.GetValue<int>());
        Assert.Equal(50, location["replyOffset"]!.GetValue<int>());
        Assert.Equal("root-51", location["parentId"]!.GetValue<string>());
        Assert.Contains(parents["comments"]!.AsArray(), item => item!["id"]!.GetValue<string>() == "root-51" && item["removed"]!.GetValue<bool>());
        Assert.Contains(replies["comments"]!.AsArray(), item => item!["id"]!.GetValue<string>() == "reply-51");
        Assert.Equal(HttpStatusCode.NotFound, wrongThread.StatusCode);
    }

    [Fact]
    public async Task GivenComment_WhenReplyingAndRemovingParent_KeepsReplyUnderPlaceholder()
    {
        var author = _app.Browser();
        author.SignIn();
        var reader = _app.Browser();
        reader.SignIn("456");
        var path = $"/api/thread/{TestApp.PostId}/comments";
        var root = await author.PostAsync(path, Comment("Root"));
        var rootId = (await root.Content.ReadFromJsonAsync<JsonObject>())!["id"]!.GetValue<string>();
        var request = Guid.NewGuid().ToString();
        var reply = await reader.PostAsync(path, new { content = "Reply", @public = true, request, parentId = rootId });
        var replyId = (await reply.Content.ReadFromJsonAsync<JsonObject>())!["id"]!.GetValue<string>();
        var repeated = await reader.PostAsync(path, new { content = "Reply", @public = true, request, parentId = rootId });
        var conflict = await reader.PostAsync(path, new { content = "Reply", @public = true, request });
        var nested = await reader.PostAsync(path, new { content = "Nested", @public = true, request = Guid.NewGuid().ToString(), parentId = replyId });
        var note = _app.Get<IActivityPubDocuments>().Note(replyId)!;
        var before = await reader.GetJsonAsync($"/api/thread/{TestApp.PostId}");
        var children = await reader.GetJsonAsync($"/api/thread/{TestApp.PostId}?parentId={rootId}");
        await author.SendAsync(HttpMethod.Delete, $"/api/comments/{rootId}");
        var after = await reader.GetJsonAsync($"/api/thread/{TestApp.PostId}");
        var stillVisible = await reader.GetJsonAsync($"/api/thread/{TestApp.PostId}?parentId={rootId}");

        Assert.Equal(HttpStatusCode.Created, reply.StatusCode);
        Assert.Equal(HttpStatusCode.OK, repeated.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, nested.StatusCode);
        Assert.Equal($"{TestApp.Origin}/ap/notes/{rootId}", note["inReplyTo"]!.GetValue<string>());
        Assert.Single(before["comments"]!.AsArray());
        Assert.Equal(1, before["comments"]![0]!["replyCount"]!.GetValue<int>());
        Assert.Equal(replyId, children["comments"]![0]!["id"]!.GetValue<string>());
        Assert.True(after["comments"]![0]!["removed"]!.GetValue<bool>());
        Assert.Equal("", after["comments"]![0]!["content"]!.GetValue<string>());
        Assert.Single(stillVisible["comments"]!.AsArray());
    }

    [Fact]
    public async Task GivenPendingParent_WhenReplying_DoesNotExposeOrAcceptIt()
    {
        using var app = new TestApp(moderated: true);
        var author = app.Browser();
        author.SignIn();
        var root = await author.PostAsync($"/api/thread/{TestApp.PostId}/comments", Comment("Pending"));
        var id = (await root.Content.ReadFromJsonAsync<JsonObject>())!["id"]!.GetValue<string>();
        var other = app.Browser();
        other.SignIn("other");
        var replies = await other.SendAsync(HttpMethod.Get, $"/api/thread/{TestApp.PostId}?parentId={id}");
        var attempt = await other.PostAsync($"/api/thread/{TestApp.PostId}/comments",
            new { content = "Reply", @public = true, request = Guid.NewGuid().ToString(), parentId = id });
        Assert.Equal(HttpStatusCode.NotFound, replies.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, attempt.StatusCode);
    }

    [Fact]
    public async Task GivenManyReplies_WhenListing_PaginatesWithinParent()
    {
        var author = _app.Browser();
        var user = author.SignIn();
        var root = await author.PostAsync($"/api/thread/{TestApp.PostId}/comments", Comment("Root"));
        var id = (await root.Content.ReadFromJsonAsync<JsonObject>())!["id"]!.GetValue<string>();
        using (var connection = _app.Database.Open())
        {
            for (var i = 0; i < 51; i++)
            {
                connection.Execute("""
                    INSERT INTO comments(id, thread, owner, actor, name, content, published, status, parentid)
                    VALUES (@id, @thread, @owner, 'actor', 'Reader', 'Reply', @published, 'visible', @parent)
                    """, new { id = $"reply-{i:D2}", thread = TestApp.PostId, owner = user.Id, published = $"2026-01-01T00:{i:D2}:00Z", parent = id });
            }
        }
        var first = await author.GetJsonAsync($"/api/thread/{TestApp.PostId}?parentId={id}");
        var second = await author.GetJsonAsync($"/api/thread/{TestApp.PostId}?parentId={id}&offset=50");
        Assert.Equal(50, first["comments"]!.AsArray().Count);
        Assert.Equal(50, first["next"]!.GetValue<int>());
        Assert.Single(second["comments"]!.AsArray());
        Assert.Null(second["next"]);
    }

    [Fact]
    public async Task GivenMastodonReader_WhenReplying_TargetsParentAndMentionsBlog()
    {
        var owner = _app.Browser();
        owner.SignIn();
        var root = await owner.PostAsync($"/api/thread/{TestApp.PostId}/comments", Comment("Root"));
        var id = (await root.Content.ReadFromJsonAsync<JsonObject>())!["id"]!.GetValue<string>();
        var parentUrl = $"{TestApp.Origin}/ap/notes/{id}";
        var reader = _app.Browser();
        var user = reader.SignIn("42", "reader@mastodon.example", "mastodon:https://mastodon.example");
        _app.Database.SetTemporary("mastodon-token", user.Id, "token", TimeSpan.FromHours(1));
        _app.Remote.OnJson(HttpMethod.Get, "https://mastodon.example/api/v2/search", (request, _) =>
        {
            var isParent = Uri.UnescapeDataString(request.RequestUri!.Query).Contains(parentUrl, StringComparison.Ordinal);
            return new { statuses = new[] { new { id = isParent ? "901" : "900",
                uri = isParent ? parentUrl : $"{TestApp.Blog}/socialweb/notes/{TestApp.PostId}",
                account = new { acct = isParent ? "parent@comments.example" : "blog@blog.example" } } } };
        });
        _app.Remote.OnJson(HttpMethod.Post, "https://mastodon.example/api/v1/statuses", (_, body) =>
        {
            Assert.Contains("in_reply_to_id=901", body);
            Assert.Contains("%40parent%40comments.example", body);
            Assert.Contains("%40blog%40blog.example", body);
            return new { id = "902", uri = "https://mastodon.example/notes/902" };
        });
        var response = await reader.PostAsync($"/api/thread/{TestApp.PostId}/comments",
            new { content = "A reply", @public = true, request = Guid.NewGuid().ToString(), parentId = id });
        var replies = await reader.GetJsonAsync($"/api/thread/{TestApp.PostId}?parentId={id}");
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Single(replies["comments"]!.AsArray());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GivenMastodonComment_WhenVisible_AnnouncesOnceToDiscussionFollowers(bool moderated)
    {
        using var app = new TestApp(moderated: moderated);
        var author = app.Browser();
        var user = author.SignIn("42", "reader@mastodon.example", "mastodon:https://mastodon.example", "https://mastodon.example/@reader");
        app.Database.SetTemporary("mastodon-token", user.Id, "token", TimeSpan.FromHours(1));
        SetupMastodon(app);
        app.Remote.OnJson(HttpMethod.Get, "https://mastodon.example/users/reader", (_, _) =>
            new JsonObject { ["id"] = "https://mastodon.example/users/reader", ["inbox"] = "https://mastodon.example/inbox" });
        app.Remote.On(HttpMethod.Post, "https://follower.example/inbox", (_, _) => new HttpResponseMessage(HttpStatusCode.Accepted));
        app.Remote.On(HttpMethod.Post, "https://mastodon.example/inbox", (_, _) => new HttpResponseMessage(HttpStatusCode.Accepted));
        using (var connection = app.Database.Open())
        {
            connection.Execute("""
                INSERT INTO followers VALUES ('blog', 'https://follower.example/actor',
                  'https://follower.example/follow', 'https://follower.example/inbox')
                """);
        }

        var body = new { content = "Hello", @public = true, request = Guid.NewGuid().ToString() };
        var response = await author.PostAsync($"/api/thread/{TestApp.PostId}/comments", body);
        var id = (await response.Content.ReadFromJsonAsync<JsonObject>())!["id"]!.GetValue<string>();
        await author.PostAsync($"/api/thread/{TestApp.PostId}/comments", body);
        Assert.Equal(moderated ? 0 : 1, app.Count("SELECT COUNT(*) FROM jobs WHERE kind='announce'"));

        if (moderated)
        {
            app.Get<IModerationService>().Approve(id);
        }

        Assert.Equal(1, app.Count("SELECT COUNT(*) FROM jobs WHERE kind='announce'"));
        await app.Get<IFederationService>().DrainAsync(CancellationToken.None);
        var delivery = Assert.Single(app.Remote.Requests, entry => entry.Request.Method == HttpMethod.Post &&
            entry.Request.RequestUri!.AbsoluteUri == "https://follower.example/inbox");
        var activity = JsonNode.Parse(delivery.Body!)!;
        Assert.Equal("Announce", activity["type"]!.GetValue<string>());
        Assert.Equal($"{TestApp.Origin}/ap/users/blog", activity["actor"]!.GetValue<string>());
        Assert.Equal("https://mastodon.example/users/reader/statuses/9002", activity["object"]!.GetValue<string>());
        Assert.Equal(0, app.Count("SELECT COUNT(*) FROM jobs WHERE kind='announce'"));
    }

    [Fact]
    public async Task GivenReaderComments_WhenListing_RequiresLoginAndReturnsOnlyOwnUndeletedPages()
    {
        using var app = new TestApp(moderated: true);
        var author = app.Browser();
        var user = author.SignIn();
        var other = app.Browser();
        var otherUser = other.SignIn("456");
        using (var connection = app.Database.Open())
        {
            connection.Execute("""
                INSERT INTO threads(id, url, title, published, legacy)
                VALUES ('second', 'https://blog.example/second', 'Second article', '2026-01-01', 'https://blog.example/notes/second')
                """);
            for (var i = 0; i < 51; i++)
            {
                connection.Execute("""
                    INSERT INTO comments(id, thread, owner, actor, name, content, published, status)
                    VALUES (@id, @thread, @owner, 'actor', 'Reader', @content, @published, @status)
                    """, new
                {
                    id = $"mine-{i:D2}", thread = i == 0 ? "second" : TestApp.PostId, owner = user.Id,
                    content = $"<p>Comment {i}</p>", published = DateTimeOffset.UtcNow.AddMinutes(i).ToString("O"),
                    status = i == 1 ? "pending" : "visible",
                });
            }
            connection.Execute("""
                INSERT INTO comments(id, thread, owner, actor, name, content, published, status)
                VALUES ('other', @thread, @owner, 'actor', 'Other', '<p>Private</p>', '2026-01-01', 'pending'),
                       ('deleted', @thread, @mine, 'actor', 'Reader', '', '2026-01-01', 'deleted')
                """, new { thread = TestApp.PostId, owner = otherUser.Id, mine = user.Id });
        }

        var guest = await app.Browser().SendAsync(HttpMethod.Get, "/api/me/comments");
        var first = await author.GetJsonAsync("/api/me/comments");
        var last = await author.GetJsonAsync("/api/me/comments?offset=50");
        var wrongOwner = await other.SendAsync(HttpMethod.Delete, "/api/comments/mine-00");
        var badCsrf = await author.SendAsync(HttpMethod.Delete, "/api/comments/mine-00", csrf: "wrong");
        var deleted = await author.SendAsync(HttpMethod.Delete, "/api/comments/mine-00");
        var after = await author.GetJsonAsync("/api/me/comments?offset=50");
        var invalidPage = await author.SendAsync(HttpMethod.Get, "/api/me/comments?offset=-1");
        var page = await author.SendAsync(HttpMethod.Get, "/account");

        Assert.Equal(HttpStatusCode.Unauthorized, guest.StatusCode);
        Assert.Equal(50, first["comments"]!.AsArray().Count);
        Assert.Equal(50, first["next"]!.GetValue<int>());
        Assert.Contains(first["comments"]!.AsArray(), item => item!["pending"]!.GetValue<bool>());
        Assert.Single(last["comments"]!.AsArray());
        Assert.Equal("Second article", last["comments"]![0]!["threadTitle"]!.GetValue<string>());
        Assert.Null(last["next"]);
        Assert.Equal(HttpStatusCode.NotFound, wrongOwner.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, badCsrf.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        Assert.Empty(after["comments"]!.AsArray());
        Assert.Equal(HttpStatusCode.BadRequest, invalidPage.StatusCode);
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.Contains("My comments", await page.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task GivenImportedMastodonReply_WhenDeleting_VerifiesAccountAndDeletesOriginalBeforeLocalCopy()
    {
        using var app = new TestApp();
        var author = app.Browser();
        var user = author.SignIn("42", "reader@mastodon.example", "mastodon:https://mastodon.example");
        const string actor = "https://mastodon.example/users/reader";
        const string remote = "https://mastodon.example/users/reader/statuses/900";
        using (var connection = app.Database.Open())
        {
            connection.Execute("UPDATE users SET remoteactor=@actor WHERE id=@Id", new { actor, user.Id });
            connection.Execute("""
                INSERT INTO comments(id, thread, actor, name, content, published, status, remote)
                VALUES ('imported', @thread, @actor, 'Reader', '<p>Reply</p>', '2026-01-01', 'pending', @remote)
                """, new { thread = TestApp.PostId, actor, remote });
        }
        app.Database.SetTemporary("mastodon-token", user.Id, "token", TimeSpan.FromHours(1));
        var accountId = "other";
        app.Remote.OnJson(HttpMethod.Get, "https://mastodon.example/api/v2/search", (_, _) =>
            new { statuses = new[] { new { id = "900", uri = remote, account = new { id = accountId } } } });
        app.Remote.On(HttpMethod.Delete, "https://mastodon.example/api/v1/statuses/900", (request, _) =>
        {
            Assert.Equal("Bearer token", request.Headers.Authorization!.ToString());
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        var other = app.Browser();
        other.SignIn("43", "other@mastodon.example", "mastodon:https://mastodon.example");

        var listed = await author.GetJsonAsync("/api/me/comments");
        var forbidden = await other.SendAsync(HttpMethod.Delete, "/api/comments/imported");
        var unverified = await author.SendAsync(HttpMethod.Delete, "/api/comments/imported");
        accountId = "42";
        var deleted = await author.SendAsync(HttpMethod.Delete, "/api/comments/imported");
        var after = await author.GetJsonAsync("/api/me/comments");

        Assert.Single(listed["comments"]!.AsArray());
        Assert.True(listed["comments"]![0]!["pending"]!.GetValue<bool>());
        Assert.Equal(HttpStatusCode.NotFound, forbidden.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, unverified.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        Assert.Empty(after["comments"]!.AsArray());
        Assert.Single(app.Remote.Requests, entry => entry.Request.Method == HttpMethod.Delete);
    }

    [Fact]
    public async Task GivenVisibleComment_WhenLikedAndUnliked_ReportsIdempotentStateAndEnforcesCsrf()
    {
        var author = _app.Browser();
        author.SignIn();
        var created = await author.PostAsync($"/api/thread/{TestApp.PostId}/comments", Comment());
        var id = (await created.Content.ReadFromJsonAsync<JsonObject>())!["id"]!.GetValue<string>();
        var reader = _app.Browser();
        reader.SignIn("456");
        var path = $"/api/comments/{id}/like";
        var denied = await reader.SendAsync(HttpMethod.Post, path, new { liked = true }, csrf: "wrong");
        var first = await reader.PostAsync(path, new { liked = true });
        var repeated = await reader.PostAsync(path, new { liked = true });
        var view = await reader.GetJsonAsync($"/api/thread/{TestApp.PostId}");
        var liked = view["comments"]![0]!;
        var unlike = await reader.PostAsync(path, new { liked = false });
        var repeatedUnlike = await reader.PostAsync(path, new { liked = false });

        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, repeated.StatusCode);
        Assert.Equal(1, liked["likes"]!.GetValue<long>());
        Assert.True(liked["liked"]!.GetValue<bool>());
        Assert.Equal(0, (await unlike.Content.ReadFromJsonAsync<JsonObject>())!["likes"]!.GetValue<long>());
        Assert.Equal(HttpStatusCode.OK, repeatedUnlike.StatusCode);
        Assert.Equal(0, _app.Count("SELECT COUNT(*) FROM comment_likes"));
        Assert.Equal(2, _app.Count("SELECT COUNT(*) FROM jobs WHERE kind IN ('like', 'unlike')"));

        await author.SendAsync(HttpMethod.Delete, $"/api/comments/{id}");
        Assert.Equal(HttpStatusCode.NotFound, (await reader.PostAsync(path, new { liked = true })).StatusCode);
    }

    [Fact]
    public async Task GivenPendingComment_WhenLiked_ReturnsNotFound()
    {
        using var app = new TestApp(moderated: true);
        var author = app.Browser();
        author.SignIn();
        var created = await author.PostAsync($"/api/thread/{TestApp.PostId}/comments", Comment());
        var id = (await created.Content.ReadFromJsonAsync<JsonObject>())!["id"]!.GetValue<string>();
        Assert.Equal(HttpStatusCode.NotFound, (await author.PostAsync($"/api/comments/{id}/like", new { liked = true })).StatusCode);
        Assert.Equal(0, app.Count("SELECT COUNT(*) FROM comment_likes"));
    }

    [Fact]
    public async Task GivenMastodonReader_WhenLikingComment_UsesNativeFavouriteAndKeepsFailureUnrecorded()
    {
        var author = _app.Browser();
        author.SignIn();
        var created = await author.PostAsync($"/api/thread/{TestApp.PostId}/comments", Comment());
        var id = (await created.Content.ReadFromJsonAsync<JsonObject>())!["id"]!.GetValue<string>();
        var note = $"{TestApp.Origin}/ap/notes/{id}";
        var reader = _app.Browser();
        var user = reader.SignIn("42", "reader@mastodon.example", "mastodon:https://mastodon.example", "https://mastodon.example/users/reader");
        _app.Database.SetTemporary("mastodon-token", user.Id, "token", TimeSpan.FromHours(1));
        _app.Remote.OnJson(HttpMethod.Get, "https://mastodon.example/api/v2/search", (_, _) =>
            new { statuses = new[] { new { id = "900", uri = note } } });
        _app.Remote.OnJson(HttpMethod.Post, "https://mastodon.example/api/v1/statuses/900/favourite", (request, _) =>
        {
            Assert.Equal("Bearer token", request.Headers.Authorization!.ToString());
            return new { id = "900" };
        });
        _app.Remote.OnJson(HttpMethod.Post, "https://mastodon.example/api/v1/statuses/900/unfavourite", (_, _) => new { id = "900" });
        var path = $"/api/comments/{id}/like";

        var liked = await reader.PostAsync(path, new { liked = true });
        await reader.PostAsync(path, new { liked = true });
        var view = await reader.GetJsonAsync($"/api/thread/{TestApp.PostId}");
        var unliked = await reader.PostAsync(path, new { liked = false });
        _app.Remote.On(HttpMethod.Post, "https://mastodon.example/api/v1/statuses/900/favourite",
            (_, _) => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        var failed = await reader.PostAsync(path, new { liked = true });

        Assert.Equal(HttpStatusCode.OK, liked.StatusCode);
        Assert.True(view["comments"]![0]!["liked"]!.GetValue<bool>());
        Assert.Equal(HttpStatusCode.OK, unliked.StatusCode);
        Assert.Equal(HttpStatusCode.BadGateway, failed.StatusCode);
        Assert.Equal(0, _app.Count("SELECT COUNT(*) FROM comment_likes"));
        Assert.Equal(0, _app.Count("SELECT COUNT(*) FROM jobs WHERE kind IN ('like', 'unlike')"));
        Assert.Equal(2, _app.Remote.Requests.Count(entry => entry.Request.Method == HttpMethod.Post &&
            entry.Request.RequestUri!.AbsolutePath.EndsWith("/favourite")));
    }

    [Fact]
    public async Task WhenVisitingRoot_LandingPage_IsServedWithoutReaderSession()
    {
        var browser = _app.Browser();

        var page = await browser.SendAsync(HttpMethod.Get, "/");
        var stylesheet = await browser.SendAsync(HttpMethod.Get, "/assets/landing.css");
        var unknown = await browser.SendAsync(HttpMethod.Get, "/api/thread/not-a-post");

        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.Equal("text/html", page.Content.Headers.ContentType!.MediaType);
        Assert.False(page.Headers.Contains("Set-Cookie"));
        Assert.Contains("<title>Petrio |", await page.Content.ReadAsStringAsync());
        Assert.Equal("text/css", stylesheet.Content.Headers.ContentType!.MediaType);
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
    }

    [Fact]
    public async Task GivenSignedInReader_WhenCommenting_StoresEscapedIdempotentCommentAndQueuesFederation()
    {
        var browser = _app.Browser();
        browser.SignIn();
        var requestId = Guid.NewGuid().ToString();
        var body = new { content = "Hello <script>alert(1)</script>", @public = true, request = requestId };
        var path = $"/api/thread/{TestApp.PostId}/comments";

        var first = await browser.PostAsync(path, body);
        var repeated = await browser.PostAsync(path, body);
        var conflicting = await browser.PostAsync(path, new { content = "changed", @public = true, request = requestId });
        var thread = await browser.GetJsonAsync($"/api/thread/{TestApp.PostId}");

        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.StartsWith($"{TestApp.Origin}/ap/notes/", first.Headers.Location!.ToString());
        Assert.Equal(HttpStatusCode.OK, repeated.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, conflicting.StatusCode);
        var comments = thread["comments"]!.AsArray();
        Assert.Single(comments);
        Assert.Contains("&lt;script&gt;", comments[0]!["content"]!.GetValue<string>());
        Assert.Equal(2, _app.Count("SELECT COUNT(*) FROM jobs"));
        var note = _app.Get<IActivityPubDocuments>().Note(comments[0]!["id"]!.GetValue<string>())!;
        Assert.Equal($"{TestApp.Blog}/socialweb/notes/{TestApp.PostId}", note["inReplyTo"]!.GetValue<string>());
    }

    [Fact]
    public async Task GivenMastodonReader_WhenCommentingAndLiking_UsesMastodonApiWithoutLocalFederationJobs()
    {
        var browser = _app.Browser();
        var user = browser.SignIn(
            subject: "42",
            handle: "reader@mastodon.example",
            provider: "mastodon:https://mastodon.example",
            profile: "https://mastodon.example/@reader");
        _app.Database.SetTemporary("mastodon-token", user.Id, "mastodon-token", TimeSpan.FromHours(1));
        _app.Remote.OnJson(HttpMethod.Get, "https://mastodon.example/api/v2/search", (_, _) => new
        {
            statuses = new[] { new { id = "9001", uri = $"{TestApp.Blog}/socialweb/notes/{TestApp.PostId}", url = TestApp.PostUrl, account = new { acct = "blog@blog.example" } } },
        });
        _app.Remote.On(HttpMethod.Post, "https://mastodon.example/api/v1/statuses", (request, body) =>
        {
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            Assert.Equal("mastodon-token", request.Headers.Authorization?.Parameter);
            Assert.Contains("in_reply_to_id=9001", body);
            Assert.Contains("visibility=public", body);
            Assert.Contains("status=%40blog%40blog.example+Hello+from+Mastodon", body);
            return FakeHttp.Json(new { id = "9002", url = "https://mastodon.example/@reader/9002" });
        });
        _app.Remote.OnJson(HttpMethod.Post, "https://mastodon.example/api/v1/statuses/9001/favourite", (_, _) => new { id = "9001" });
        _app.Remote.OnJson(HttpMethod.Post, "https://mastodon.example/api/v1/statuses/9001/unfavourite", (_, _) => new { id = "9001" });

        var comment = await browser.PostAsync($"/api/thread/{TestApp.PostId}/comments", new
        {
            content = "Hello from Mastodon",
            @public = true,
            request = Guid.NewGuid().ToString(),
        });
        await browser.PostAsync($"/api/thread/{TestApp.PostId}/like", new { liked = true });
        var liked = await browser.GetJsonAsync($"/api/thread/{TestApp.PostId}");
        await browser.PostAsync($"/api/thread/{TestApp.PostId}/like", new { liked = false });

        Assert.Equal(HttpStatusCode.Created, comment.StatusCode);
        Assert.Equal(0, _app.Count("SELECT COUNT(*) FROM jobs"));
        Assert.Equal(0, _app.Count("SELECT COUNT(*) FROM likes"));
        Assert.Equal(1, liked["likes"]!.GetValue<long>());
        Assert.True(liked["liked"]!.GetValue<bool>());
        using var connection = _app.Database.Open();
        var saved = connection.QuerySingle<CommentRow>("SELECT * FROM comments");
        Assert.Equal("https://mastodon.example/@reader", saved.Actor);
        Assert.Equal("https://mastodon.example/@reader/9002", saved.Remote);
    }

    [Fact]
    public async Task GivenMastodonComment_WhenApprovedAndRemoved_ModeratesOnlyBlogCopy()
    {
        using var app = new TestApp(moderated: true, settings: new() { ["Petrio:Admins:0"] = "admin@example.com" });
        var (author, id) = await PostMastodonCommentAsync(app);
        var admin = app.Browser();
        admin.SignIn("admin", "admin@example.com");
        var before = await app.Browser().GetJsonAsync($"/api/thread/{TestApp.PostId}");
        var pending = await author.GetJsonAsync($"/api/thread/{TestApp.PostId}");

        var approved = await admin.PostAsync($"/api/admin/comments/{id}/approve");
        var published = await app.Browser().GetJsonAsync($"/api/thread/{TestApp.PostId}");
        Assert.Equal(HttpStatusCode.NoContent, approved.StatusCode);
        Assert.Empty(before["comments"]!.AsArray());
        Assert.True(pending["comments"]![0]!["pending"]!.GetValue<bool>());
        Assert.Single(published["comments"]!.AsArray());
        Assert.Equal(0, app.Count("SELECT COUNT(*) FROM jobs WHERE kind='comment'"));
        Assert.Equal(1, app.Count("SELECT COUNT(*) FROM jobs WHERE kind='announce'"));
        Assert.Null(app.Get<IActivityPubDocuments>().Note(id));

        var removed = await admin.PostAsync($"/api/admin/comments/{id}/remove");
        Assert.Equal(HttpStatusCode.NoContent, removed.StatusCode);
        Assert.Equal(0, app.Count("SELECT COUNT(*) FROM jobs WHERE kind='delete'"));
        Assert.DoesNotContain(app.Remote.Requests, request => request.Request.Method == HttpMethod.Delete);
        var after = await app.Browser().GetJsonAsync($"/api/thread/{TestApp.PostId}");
        Assert.Empty(after["comments"]!.AsArray());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GivenMastodonComment_WhenAuthorDeletes_DeletesRemoteBeforeLocal(bool moderated)
    {
        using var app = new TestApp(moderated: moderated);
        var (author, id) = await PostMastodonCommentAsync(app);
        app.Remote.On(HttpMethod.Delete, "https://mastodon.example/api/v1/statuses/9002", (request, _) =>
        {
            Assert.Equal("Bearer token", request.Headers.Authorization!.ToString());
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        var deleted = await author.SendAsync(HttpMethod.Delete, $"/api/comments/{id}");

        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        Assert.Equal(1, app.Count("SELECT COUNT(*) FROM comments WHERE status='deleted'"));
        Assert.Equal(0, app.Count("SELECT COUNT(*) FROM jobs WHERE kind='delete'"));
        Assert.Single(app.Remote.Requests, request => request.Request.Method == HttpMethod.Delete);
    }

    [Fact]
    public async Task GivenMastodonFailure_WhenAuthorDeletes_KeepsCommentForRetry()
    {
        using var app = new TestApp(moderated: true);
        var (author, id) = await PostMastodonCommentAsync(app);
        app.Remote.On(HttpMethod.Delete, "https://mastodon.example/api/v1/statuses/9002", (_, _) =>
            new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));

        var deleted = await author.SendAsync(HttpMethod.Delete, $"/api/comments/{id}");

        Assert.Equal(HttpStatusCode.BadGateway, deleted.StatusCode);
        Assert.Equal(1, app.Count("SELECT COUNT(*) FROM comments WHERE status='pending'"));
    }

    [Fact]
    public async Task GivenMastodonAuthor_WhenBlockedAndUnblocked_UsesRealActorAndRestoresAccess()
    {
        using var app = new TestApp(moderated: true, settings: new() { ["Petrio:Admins:0"] = "admin@example.com" });
        var (author, id) = await PostMastodonCommentAsync(app);
        var admin = app.Browser();
        admin.SignIn("admin", "admin@example.com");

        var blocked = await admin.PostAsync($"/api/admin/comments/{id}/block");
        var denied = await author.SendAsync(HttpMethod.Get, "/api/session");
        var actor = "https://mastodon.example/users/reader";
        var unblocked = await admin.SendAsync(HttpMethod.Delete, $"/api/admin/blocked?actor={Uri.EscapeDataString(actor)}");
        var restored = await author.SendAsync(HttpMethod.Get, "/api/session");

        Assert.Equal(HttpStatusCode.NoContent, blocked.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, unblocked.StatusCode);
        Assert.Equal(HttpStatusCode.OK, restored.StatusCode);
        Assert.Equal(0, app.Count("SELECT COUNT(*) FROM jobs WHERE kind='delete'"));
    }

    [Fact]
    public async Task GivenImportedComment_WhenAuthorIsBlocked_AlsoBlocksTheirSignedInMastodonAccount()
    {
        using var app = new TestApp(moderated: true, settings: new() { ["Petrio:Admins:0"] = "admin@example.com" });
        var author = app.Browser();
        var user = author.SignIn("42", "reader@mastodon.example", "mastodon:https://mastodon.example", "https://mastodon.example/@reader");
        using (var connection = app.Database.Open())
        {
            connection.Execute("UPDATE users SET remoteactor=@actor WHERE id=@Id", new { actor = "https://mastodon.example/users/reader", user.Id });
            connection.Execute("""
                INSERT INTO comments (id, thread, actor, name, content, published, status, remote)
                VALUES ('imported', @thread, @actor, 'Reader', '<p>Hello</p>', @published, 'pending', @remote)
                """, new
            {
                thread = TestApp.PostId,
                actor = "https://mastodon.example/users/reader",
                published = DateTimeOffset.UtcNow.ToString("O"),
                remote = "https://mastodon.example/users/reader/statuses/9002",
            });
        }

        var admin = app.Browser();
        admin.SignIn("admin", "admin@example.com");
        var block = await admin.PostAsync("/api/admin/comments/imported/block");
        var denied = await author.SendAsync(HttpMethod.Get, "/api/session");
        var unblock = await admin.SendAsync(HttpMethod.Delete,
            $"/api/admin/blocked?actor={Uri.EscapeDataString("https://mastodon.example/users/reader")}");
        var restored = await author.SendAsync(HttpMethod.Get, "/api/session");

        Assert.Equal(HttpStatusCode.NoContent, block.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, unblock.StatusCode);
        Assert.Equal(HttpStatusCode.OK, restored.StatusCode);
    }

    [Fact]
    public async Task GivenMastodonComment_WhenRequestIsRetried_DoesNotPostAgain()
    {
        using var app = new TestApp(moderated: true);
        var browser = app.Browser();
        var user = browser.SignIn("42", "reader@mastodon.example", "mastodon:https://mastodon.example", "https://mastodon.example/@reader");
        app.Database.SetTemporary("mastodon-token", user.Id, "token", TimeSpan.FromHours(1));
        SetupMastodon(app);
        var requestId = Guid.NewGuid().ToString();
        var body = new { content = "Hello", @public = true, request = requestId };

        var first = await browser.PostAsync($"/api/thread/{TestApp.PostId}/comments", body);
        var second = await browser.PostAsync($"/api/thread/{TestApp.PostId}/comments", body);
        var conflict = await browser.PostAsync($"/api/thread/{TestApp.PostId}/comments",
            new { content = "Changed", @public = true, request = requestId });

        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal("https://mastodon.example/users/reader/statuses/9002", first.Headers.Location!.ToString());
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        var post = Assert.Single(app.Remote.Requests, request => request.Request.RequestUri!.AbsolutePath == "/api/v1/statuses");
        Assert.Equal(Database.Hash($"{user.Id}:{requestId}"), post.Request.Headers.GetValues("Idempotency-Key").Single());
    }

    [Fact]
    public async Task GivenMastodonSearchReturnsDifferentStatus_WhenCommenting_DoesNotPost()
    {
        var browser = _app.Browser();
        var user = browser.SignIn("42", "reader@mastodon.example", "mastodon:https://mastodon.example", "https://mastodon.example/@reader");
        _app.Database.SetTemporary("mastodon-token", user.Id, "token", TimeSpan.FromHours(1));
        _app.Remote.OnJson(HttpMethod.Get, "https://mastodon.example/api/v2/search", (_, _) =>
            new { statuses = new[] { new { id = "9001", uri = "https://example.com/other" } } });

        var response = await browser.PostAsync($"/api/thread/{TestApp.PostId}/comments", Comment("Hello"));

        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.DoesNotContain(_app.Remote.Requests, request => request.Request.Method == HttpMethod.Post);
    }

    [Fact]
    public async Task GivenMastodonReplyAlreadyMentioningBlog_WhenPosting_DoesNotDuplicateMention()
    {
        var browser = _app.Browser();
        var user = browser.SignIn("42", "reader@mastodon.example", "mastodon:https://mastodon.example", "https://mastodon.example/@reader");
        _app.Database.SetTemporary("mastodon-token", user.Id, "token", TimeSpan.FromHours(1));
        SetupMastodon(_app);

        var response = await browser.PostAsync($"/api/thread/{TestApp.PostId}/comments", Comment("@blog@blog.example Hello"));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var post = Assert.Single(_app.Remote.Requests, request => request.Request.RequestUri!.AbsolutePath == "/api/v1/statuses");
        Assert.Contains("status=%40blog%40blog.example+Hello", post.Body);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GivenReplyImportedDuringMastodonPost_WhenSaving_LinksTheRealActor(bool moderated)
    {
        using var app = new TestApp(moderated: moderated);
        var author = app.Browser();
        var user = author.SignIn("42", "reader@mastodon.example", "mastodon:https://mastodon.example", "https://mastodon.example/@reader");
        app.Database.SetTemporary("mastodon-token", user.Id, "token", TimeSpan.FromHours(1));
        SetupMastodon(app);
        app.Remote.OnJson(HttpMethod.Post, "https://mastodon.example/api/v1/statuses", (_, _) =>
        {
            using var connection = app.Database.Open();
            connection.Execute("""
                INSERT INTO comments (id, thread, actor, name, content, published, status, remote)
                VALUES ('imported', @thread, @actor, 'Reader', '<p>Hello</p>', @published, @status, @remote)
                """, new
            {
                thread = TestApp.PostId,
                actor = "https://mastodon.example/users/reader",
                published = DateTimeOffset.UtcNow.ToString("O"),
                status = moderated ? "pending" : "visible",
                remote = "https://mastodon.example/users/reader/statuses/9002",
            });
            if (!moderated)
            {
                connection.Execute("INSERT INTO jobs(kind, object) VALUES ('announce', 'imported')");
            }
            return new
            {
                id = "9002",
                uri = "https://mastodon.example/users/reader/statuses/9002",
                account = new { id = "42", uri = "https://mastodon.example/users/reader" },
            };
        });

        var response = await author.PostAsync($"/api/thread/{TestApp.PostId}/comments", Comment("Hello"));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal(1, app.Count("SELECT COUNT(*) FROM comments"));
        using var check = app.Database.Open();
        var saved = check.QuerySingle<CommentRow>("SELECT * FROM comments");
        Assert.Equal("imported", saved.Id);
        Assert.Equal(user.Id, saved.Owner);
        Assert.Equal("9002", saved.RemoteId);
        Assert.Equal(moderated ? "pending" : "visible", saved.Status);
        Assert.Equal(moderated ? 0 : 1, app.Count("SELECT COUNT(*) FROM jobs WHERE kind='announce'"));
    }

    private static async Task<(TestApp.Client Author, string Id)> PostMastodonCommentAsync(TestApp app)
    {
        var author = app.Browser();
        var user = author.SignIn("42", "reader@mastodon.example", "mastodon:https://mastodon.example", "https://mastodon.example/@reader");
        app.Database.SetTemporary("mastodon-token", user.Id, "token", TimeSpan.FromHours(1));
        SetupMastodon(app);
        var response = await author.PostAsync($"/api/thread/{TestApp.PostId}/comments",
            new { content = "Hello", @public = true, request = Guid.NewGuid().ToString() });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var result = await response.Content.ReadFromJsonAsync<JsonObject>();
        return (author, result!["id"]!.GetValue<string>());
    }

    private static void SetupMastodon(TestApp app)
    {
        app.Remote.OnJson(HttpMethod.Get, "https://mastodon.example/api/v2/search", (_, _) =>
            new { statuses = new[] { new { id = "9001", uri = $"{TestApp.Blog}/socialweb/notes/{TestApp.PostId}", account = new { acct = "blog@blog.example" } } } });
        app.Remote.OnJson(HttpMethod.Post, "https://mastodon.example/api/v1/statuses", (_, _) =>
            new
            {
                id = "9002",
                url = "https://mastodon.example/@reader/9002",
                uri = "https://mastodon.example/users/reader/statuses/9002",
                account = new { id = "42", uri = "https://mastodon.example/users/reader" },
            });
    }

    [Theory]
    [InlineData("/api/thread/ffffffffffffffffffffffffffffffff/comments", "valid", true, HttpStatusCode.NotFound)]
    [InlineData($"/api/thread/{TestApp.PostId}/comments", "too long", true, HttpStatusCode.BadRequest)]
    [InlineData($"/api/thread/{TestApp.PostId}/comments", "valid", false, HttpStatusCode.BadRequest)]
    [InlineData($"/api/thread/{TestApp.PostId}/comments", "   ", true, HttpStatusCode.BadRequest)]
    public async Task GivenInvalidComment_WhenPosting_ReturnsProblem(string path, string content, bool isPublic, HttpStatusCode expected)
    {
        var browser = _app.Browser();
        browser.SignIn();

        var response = await browser.PostAsync(path, new
        {
            content = content == "too long" ? new string('x', 4001) : content,
            @public = isPublic,
            request = Guid.NewGuid().ToString(),
        });

        Assert.Equal(expected, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType!.MediaType);
        Assert.Equal(0, _app.Count("SELECT COUNT(*) FROM comments"));
    }

    [Fact]
    public async Task GivenUntrustedRequests_WhenWriting_RejectsAnonymousMissingCsrfAndCrossOrigin()
    {
        var browser = _app.Browser();
        await browser.GuestAsync();
        var anonymous = await browser.PostAsync($"/api/thread/{TestApp.PostId}/comments", Comment());
        browser.SignIn();

        var badCsrf = await browser.SendAsync(HttpMethod.Post, $"/api/thread/{TestApp.PostId}/comments", Comment(), csrf: "bad");
        var crossOrigin = await browser.SendAsync(HttpMethod.Post, $"/api/thread/{TestApp.PostId}/like", new { liked = true }, origin: "https://attacker.example");

        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, badCsrf.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, crossOrigin.StatusCode);
    }

    [Fact]
    public async Task GivenModeration_WhenCommenting_PendingCommentIsPrivateToAuthorAndOnlyOwnerCanDelete()
    {
        using var app = new TestApp(moderated: true);
        var author = app.Browser();
        author.SignIn("a");
        var other = app.Browser();
        other.SignIn("b");

        var created = await (await author.PostAsync($"/api/thread/{TestApp.PostId}/comments", Comment("pending"))).Content.ReadFromJsonAsync<JsonObject>();
        var id = created!["id"]!.GetValue<string>();
        var pendingNote = app.Get<IActivityPubDocuments>().Note(id);
        var otherView = await other.GetJsonAsync($"/api/thread/{TestApp.PostId}");
        var otherDelete = await other.SendAsync(HttpMethod.Delete, $"/api/comments/{id}");
        var authorView = await author.GetJsonAsync($"/api/thread/{TestApp.PostId}");
        var authorDelete = await author.SendAsync(HttpMethod.Delete, $"/api/comments/{id}");
        var afterDelete = await author.GetJsonAsync($"/api/thread/{TestApp.PostId}");

        Assert.True(created["pending"]!.GetValue<bool>());
        Assert.Null(pendingNote);
        Assert.Equal(0, app.Count("SELECT COUNT(*) FROM jobs"));
        Assert.Empty(otherView["comments"]!.AsArray());
        Assert.Equal(HttpStatusCode.NotFound, otherDelete.StatusCode);
        Assert.True(authorView["comments"]![0]!["pending"]!.GetValue<bool>());
        Assert.Equal(HttpStatusCode.NoContent, authorDelete.StatusCode);
        Assert.Empty(afterDelete["comments"]!.AsArray());
        Assert.Equal(0, app.Count("SELECT COUNT(*) FROM jobs"));
    }

    [Fact]
    public async Task GivenReader_WhenLikingRepeatedly_IsIdempotentAndUsesNewActivityWhenLikedAgain()
    {
        var browser = _app.Browser();
        browser.SignIn();
        var path = $"/api/thread/{TestApp.PostId}/like";
        string Activity()
        {
            using var connection = _app.Database.Open();
            return connection.ExecuteScalar<string>("SELECT activity FROM likes")!;
        }

        await browser.PostAsync(path, new { liked = true });
        await browser.PostAsync(path, new { liked = true });
        var first = Activity();
        var liked = await browser.GetJsonAsync($"/api/thread/{TestApp.PostId}");
        await browser.PostAsync(path, new { liked = false });
        await browser.PostAsync(path, new { liked = false });
        var unliked = await browser.GetJsonAsync($"/api/thread/{TestApp.PostId}");
        await browser.PostAsync(path, new { liked = true });

        Assert.Equal(1, liked["likes"]!.GetValue<long>());
        Assert.True(liked["liked"]!.GetValue<bool>());
        Assert.Equal(0, unliked["likes"]!.GetValue<long>());
        Assert.NotEqual(first, Activity());
        Assert.Equal(3, _app.Count("SELECT COUNT(*) FROM jobs"));
    }

    [Fact]
    public async Task GivenMissingLikeState_WhenLiking_ReturnsValidationProblem()
    {
        var browser = _app.Browser();
        browser.SignIn();

        var response = await browser.PostAsync($"/api/thread/{TestApp.PostId}/like", new { });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(0, _app.Count("SELECT COUNT(*) FROM likes"));
    }

    [Fact]
    public async Task GivenManifestUrlOnBlog_WhenStarting_LoadsArticlesFromTheBlog()
    {
        using var app = new TestApp(settings: new() { ["Petrio:PostManifest"] = $"{TestApp.Blog}/discussion-posts.json" });
        app.Remote.On(HttpMethod.Get, $"{TestApp.Blog}/discussion-posts.json", (_, _) =>
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(app.ManifestJson) });

        var thread = await app.Browser().GetJsonAsync($"/api/thread/{TestApp.PostId}");

        Assert.Equal("Test article", thread["title"]!.GetValue<string>());
    }

    [Fact]
    public void GivenDatabaseFile_WhenReopened_RetainsSessionsUsersAndJobs()
    {
        var path = _app.DatabasePath;
        var reader = _app.Browser().SignIn("42");
        using (var connection = _app.Database.Open())
        {
            connection.Execute("INSERT INTO jobs(kind, object) VALUES ('comment', 'retained-job')");
        }

        var token = Database.RandomToken();
        _app.Database.SetTemporary("session", Database.Hash(token), new Services.SessionState(reader.Id, "csrf"), TimeSpan.FromHours(1));

        var reopened = new Database(path, "DELETE", TimeProvider.System);

        Assert.Equal(reader.Id, reopened.GetTemporary<Services.SessionState>("session", Database.Hash(token))!.User);
        using var check = reopened.Open();
        Assert.Equal("retained-job", check.ExecuteScalar<string>("SELECT object FROM jobs"));
        Assert.Equal("42", check.ExecuteScalar<string>("SELECT subject FROM users"));
        Assert.Equal("delete", check.ExecuteScalar<string>("PRAGMA journal_mode"));
    }
}
