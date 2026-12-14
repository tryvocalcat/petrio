using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Dapper;
using Petrio.Data;
using Petrio.Federation;
using Petrio.Services;

namespace Petrio.Tests;

public sealed class ActivityPubTests : IDisposable
{
    private const string RemoteActor = "https://remote.example/users/reader";
    private readonly TestApp _app = new();
    private readonly RSA _remoteKey = RSA.Create(2048);

    public ActivityPubTests()
    {
        _app.Remote.OnJson(HttpMethod.Get, RemoteActor, (_, _) => RemoteActorDocument());
    }

    public void Dispose()
    {
        _remoteKey.Dispose();
        _app.Dispose();
    }

    private string Root => $"{TestApp.Origin}/ap/notes/thread-{TestApp.PostId}";

    private JsonObject RemoteActorDocument() => new()
    {
        ["id"] = RemoteActor,
        ["type"] = "Person",
        ["name"] = "Remote reader",
        ["url"] = "https://remote.example/@reader",
        ["inbox"] = $"{RemoteActor}/inbox",
        ["endpoints"] = new JsonObject { ["sharedInbox"] = "https://remote.example/inbox" },
        ["publicKey"] = new JsonObject
        {
            ["id"] = $"{RemoteActor}#main-key",
            ["owner"] = RemoteActor,
            ["publicKeyPem"] = _remoteKey.ExportSubjectPublicKeyInfoPem(),
        },
    };

    private JsonObject RemoteNote(string id = "https://remote.example/notes/1", string? inReplyTo = null, string to = ApJson.Public) => new()
    {
        ["id"] = id,
        ["type"] = "Note",
        ["attributedTo"] = RemoteActor,
        ["inReplyTo"] = inReplyTo ?? Root,
        ["to"] = new JsonArray(to),
        ["content"] = "<p>Hello <script>alert(1)</script><a href=\"javascript:alert(1)\">there</a> <a href=\"https://ok.example\">ok</a></p>",
    };

    [Theory]
    [InlineData("github", "https://github.com/reader", "GitHub")]
    [InlineData("bluesky", "https://bsky.app/profile/did:plc:reader", "Bluesky")]
    [InlineData("linkedin", "https://www.linkedin.com/in/reader", "LinkedIn")]
    public void GivenKnownProfile_WhenActorIsViewed_LinksProviderInSummary(string provider, string profile, string name)
    {
        var user = _app.Browser().SignIn(provider: provider, profile: profile);
        var actor = _app.Get<IActivityPubDocuments>().Actor(user.Id)!;
        var summary = actor["summary"]!.GetValue<string>();
        Assert.Contains($"href=\"{profile}\"", summary);
        Assert.Contains($">{name}</a>", summary);
    }

    [Fact]
    public void GivenUnknownOrUnsafeProfile_WhenActorIsViewed_DoesNotLinkProvider()
    {
        var user = _app.Browser().SignIn(provider: "linkedin");
        using var connection = _app.Database.Open();
        foreach (var profile in new string?[] { null, "javascript:alert(1)", "https://user@unsafe.example/" })
        {
            connection.Execute("UPDATE users SET profile=@profile WHERE id=@id", new { profile, id = user.Id });
            var summary = _app.Get<IActivityPubDocuments>().Actor(user.Id)!["summary"]!.GetValue<string>();
            Assert.Contains("signed in with LinkedIn.", summary);
            Assert.DoesNotContain("javascript:", summary);
            Assert.DoesNotContain("unsafe.example", summary);
        }
    }

    [Fact]
    public async Task GivenRemoteNestedReplies_WhenIngested_FlattenUnderOriginalComment()
    {
        var federation = _app.Get<IFederationService>();
        federation.Ingest(RemoteNote("https://remote.example/notes/1"), RemoteActor, RemoteActorDocument(), false);
        federation.Ingest(RemoteNote("https://remote.example/notes/2", "https://remote.example/notes/1"), RemoteActor, RemoteActorDocument(), false);
        federation.Ingest(RemoteNote("https://remote.example/notes/3", "https://remote.example/notes/2"), RemoteActor, RemoteActorDocument(), false);
        var rootId = Database.Hash("https://remote.example/notes/1");
        var view = await _app.Browser().GetJsonAsync($"/api/thread/{TestApp.PostId}");
        var replies = await _app.Browser().GetJsonAsync($"/api/thread/{TestApp.PostId}?parentId={rootId}");
        var collection = await _app.Browser().GetJsonAsync($"/ap/replies/{TestApp.PostId}");

        Assert.Single(view["comments"]!.AsArray());
        Assert.Equal(2, view["comments"]![0]!["replyCount"]!.GetValue<int>());
        Assert.Equal(2, replies["comments"]!.AsArray().Count);
        Assert.All(replies["comments"]!.AsArray(), reply => Assert.Equal(rootId, reply!["parentId"]!.GetValue<string>()));
        Assert.Equal(1, collection["totalItems"]!.GetValue<int>());
    }

    [Fact]
    public async Task GivenRemoteParent_WhenLocalReaderReplies_DeliversNoteToParentAuthor()
    {
        const string parentUrl = "https://remote.example/notes/parent";
        var federation = _app.Get<IFederationService>();
        federation.Ingest(RemoteNote(parentUrl), RemoteActor, RemoteActorDocument(), false);
        _app.Remote.On(HttpMethod.Post, "https://remote.example/inbox", (_, _) => new HttpResponseMessage(HttpStatusCode.Accepted));
        using (var connection = _app.Database.Open()) connection.Execute("DELETE FROM jobs");
        var reader = _app.Browser();
        reader.SignIn();
        var reply = await reader.PostAsync($"/api/thread/{TestApp.PostId}/comments", new
        {
            content = "A reply", @public = true, request = Guid.NewGuid().ToString(), parentId = Database.Hash(parentUrl),
        });
        Assert.Equal(HttpStatusCode.Created, reply.StatusCode);

        await federation.DrainAsync(CancellationToken.None);
        var delivery = _app.Remote.Requests
            .Where(entry => entry.Request.Method == HttpMethod.Post && entry.Request.RequestUri!.Host == "remote.example")
            .Select(entry => JsonNode.Parse(entry.Body!)!)
            .Single(activity => activity["type"]!.GetValue<string>() == "Create");
        Assert.Equal(parentUrl, delivery["object"]!["inReplyTo"]!.GetValue<string>());
        Assert.Contains(delivery["cc"]!.AsArray(), value => value!.GetValue<string>() == RemoteActor);
    }

    private async Task<HttpResponseMessage> DeliverAsync(JsonObject activity, Action<HttpRequestMessage>? tamper = null)
    {
        var body = Encoding.UTF8.GetBytes(activity.ToJsonString());
        var request = new HttpRequestMessage(HttpMethod.Post, "https://localhost/ap/inbox") { Content = new ByteArrayContent(body) };
        request.Content.Headers.ContentType = new("application/activity+json");
        HttpSignatures.Sign(request, $"{RemoteActor}#main-key", _remoteKey, body, DateTimeOffset.UtcNow);
        tamper?.Invoke(request);
        return await _app.Browser().Http.SendAsync(request);
    }

    [Theory]
    [InlineData("text/html", false)]
    [InlineData("*/*", false)]
    [InlineData("application/activity+json", true)]
    [InlineData("application/ld+json; profile=\"https://www.w3.org/ns/activitystreams\"", true)]
    [InlineData("text/html, application/activity+json;q=0", false)]
    public async Task GivenConversationAddress_WhenRequested_RedirectsToArticleOrCanonicalNote(string accept, bool activityPub)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/posts/{TestApp.PostId}");
        request.Headers.TryAddWithoutValidation("Accept", accept);

        var response = await _app.Browser().Http.SendAsync(request);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal(activityPub ? $"{TestApp.Blog}/socialweb/notes/{TestApp.PostId}" : TestApp.PostUrl,
            response.Headers.Location!.ToString());
        Assert.Contains("Accept", response.Headers.Vary);
    }

    [Fact]
    public async Task GivenUnknownConversationAddress_WhenRequested_ReturnsNotFound()
    {
        var response = await _app.Browser().Http.GetAsync("/posts/ffffffffffffffffffffffffffffffff");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task GivenConversation_WhenViewed_ProvidesRouterAndCanonicalNote()
    {
        var view = await _app.Browser().GetJsonAsync($"/api/thread/{TestApp.PostId}");
        Assert.Equal($"{TestApp.Origin}/posts/{TestApp.PostId}", view["conversation"]!.GetValue<string>());
        Assert.Equal($"{TestApp.Blog}/socialweb/notes/{TestApp.PostId}", view["note"]!.GetValue<string>());
        Assert.Equal($"{TestApp.Blog}/socialweb/notes/{TestApp.PostId}", view["legacy"]!.GetValue<string>());
    }

    [Fact]
    public async Task GivenRemoteLikeAndUndo_WhenTargetingVisibleComment_TracksOnlyTheActorsActivity()
    {
        var author = _app.Browser();
        author.SignIn();
        var created = await author.PostAsync($"/api/thread/{TestApp.PostId}/comments",
            new { content = "Hello", @public = true, request = Guid.NewGuid().ToString() });
        var id = (await created.Content.ReadFromJsonAsync<JsonObject>())!["id"]!.GetValue<string>();
        var activity = new JsonObject
        {
            ["id"] = "https://remote.example/likes/1",
            ["type"] = "Like",
            ["actor"] = RemoteActor,
            ["object"] = $"{TestApp.Origin}/ap/notes/{id}",
        };
        await DeliverAsync(activity);
        await DeliverAsync(activity);
        var view = await author.GetJsonAsync($"/api/thread/{TestApp.PostId}");
        Assert.Equal(1, view["comments"]![0]!["likes"]!.GetValue<long>());
        await DeliverAsync(new JsonObject
        {
            ["id"] = "https://remote.example/undo/other",
            ["type"] = "Undo", ["actor"] = RemoteActor, ["object"] = "https://remote.example/likes/other",
        });
        Assert.Equal(1, _app.Count("SELECT COUNT(*) FROM comment_likes"));
        await DeliverAsync(new JsonObject
        {
            ["id"] = "https://remote.example/undo/1",
            ["type"] = "Undo", ["actor"] = RemoteActor, ["object"] = activity["id"]!.DeepClone(),
        });
        Assert.Equal(0, _app.Count("SELECT COUNT(*) FROM comment_likes"));
    }

    [Fact]
    public async Task GivenRemoteComment_WhenLikedAndUnliked_DeliversActivitiesToItsAuthor()
    {
        const string note = "https://remote.example/notes/1";
        _app.Get<IFederationService>().Ingest(RemoteNote(note), RemoteActor, RemoteActorDocument(), false);
        _app.Remote.On(HttpMethod.Post, "https://remote.example/inbox", (_, _) => new HttpResponseMessage(HttpStatusCode.Accepted));
        var browser = _app.Browser();
        browser.SignIn();
        var view = await browser.GetJsonAsync($"/api/thread/{TestApp.PostId}");
        var id = view["comments"]![0]!["id"]!.GetValue<string>();
        using (var connection = _app.Database.Open()) connection.Execute("DELETE FROM jobs");

        await browser.PostAsync($"/api/comments/{id}/like", new { liked = true });
        await _app.Get<IFederationService>().DrainAsync(CancellationToken.None);
        await browser.PostAsync($"/api/comments/{id}/like", new { liked = false });
        await _app.Get<IFederationService>().DrainAsync(CancellationToken.None);

        var posts = _app.Remote.Requests.Where(entry => entry.Request.Method == HttpMethod.Post &&
            entry.Request.RequestUri!.Host == "remote.example").Select(entry => JsonNode.Parse(entry.Body!)!).ToList();
        Assert.Equal(2, posts.Count);
        Assert.Equal("Like", posts[0]["type"]!.GetValue<string>());
        Assert.Equal(note, posts[0]["object"]!.GetValue<string>());
        Assert.Equal(RemoteActor, posts[0]["cc"]![0]!.GetValue<string>());
        Assert.Equal("Undo", posts[1]["type"]!.GetValue<string>());
        Assert.Equal(note, posts[1]["object"]!["object"]!.GetValue<string>());
    }

    [Fact]
    public async Task GivenCommentLikeRemovedBeforeDelivery_WhenJobsDrain_DoesNotPublishStaleLike()
    {
        _app.Get<IFederationService>().Ingest(RemoteNote(), RemoteActor, RemoteActorDocument(), false);
        _app.Remote.On(HttpMethod.Post, "https://remote.example/inbox", (_, _) => new HttpResponseMessage(HttpStatusCode.Accepted));
        var browser = _app.Browser();
        browser.SignIn();
        var view = await browser.GetJsonAsync($"/api/thread/{TestApp.PostId}");
        var id = view["comments"]![0]!["id"]!.GetValue<string>();
        using (var connection = _app.Database.Open()) connection.Execute("DELETE FROM jobs");
        await browser.PostAsync($"/api/comments/{id}/like", new { liked = true });
        await browser.PostAsync($"/api/comments/{id}/like", new { liked = false });

        await _app.Get<IFederationService>().DrainAsync(CancellationToken.None);

        var posts = _app.Remote.Requests.Where(entry => entry.Request.Method == HttpMethod.Post &&
            entry.Request.RequestUri!.Host == "remote.example").Select(entry => JsonNode.Parse(entry.Body!)!).ToList();
        Assert.Single(posts);
        Assert.Equal("Undo", posts[0]["type"]!.GetValue<string>());
    }

    [Fact]
    public async Task WhenDiscovering_ServesWebFingerRootNoteActorAndRepliesAndRejectsUnsignedInbox()
    {
        var http = _app.Browser().Http;
        http.DefaultRequestHeaders.Accept.ParseAdd("application/activity+json");

        var webfinger = await http.GetFromJsonAsync<JsonObject>("/.well-known/webfinger?resource=acct:blog@comments.example");
        var root = await http.GetFromJsonAsync<JsonObject>($"/ap/notes/thread-{TestApp.PostId}");
        var actor = await http.GetFromJsonAsync<JsonObject>("/ap/users/blog");
        var replies = await http.GetFromJsonAsync<JsonObject>($"/ap/replies/{TestApp.PostId}");
        var unsigned = await http.PostAsync("/ap/inbox", new StringContent(
            new JsonObject { ["type"] = "Create", ["actor"] = RemoteActor, ["object"] = RemoteNote() }.ToJsonString()));

        Assert.Equal($"{TestApp.Origin}/ap/users/blog", webfinger!["links"]![0]!["href"]!.GetValue<string>());
        Assert.Equal(Root, root!["id"]!.GetValue<string>());
        Assert.Null(root["inReplyTo"]);
        Assert.StartsWith("<p><strong>Test article</strong></p><p>A short summary.</p>", root["content"]!.GetValue<string>());
        Assert.Contains("Read the full post", root["content"]!.GetValue<string>());
        Assert.Equal("#SideProjects", root["tag"]![0]!["name"]!.GetValue<string>());
        Assert.Equal("https://blog.example/img/cover.png", root["attachment"]![0]!["url"]!.GetValue<string>());
        Assert.StartsWith("-----BEGIN PUBLIC KEY-----", actor!["publicKey"]!["publicKeyPem"]!.GetValue<string>());
        Assert.Equal(0, replies!["totalItems"]!.GetValue<int>());
        Assert.Equal(HttpStatusCode.Unauthorized, unsigned.StatusCode);
        Assert.Equal(0, _app.Count("SELECT COUNT(*) FROM comments"));
    }

    [Fact]
    public async Task GivenSignedReply_WhenDeliveredToInbox_StoresSanitizedCommentAndQueuesAnnouncement()
    {
        var response = await DeliverAsync(new JsonObject
        {
            ["id"] = "https://remote.example/create/1",
            ["type"] = "Create",
            ["actor"] = RemoteActor,
            ["object"] = RemoteNote(),
        });

        using var connection = _app.Database.Open();
        var saved = connection.QuerySingle<Data.CommentRow>("SELECT * FROM comments");
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal("Remote reader", saved.Name);
        Assert.Equal("https://remote.example/@reader", saved.Profile);
        Assert.DoesNotContain("<script", saved.Content);
        Assert.DoesNotContain("javascript:", saved.Content);
        Assert.Contains("rel=\"nofollow noopener noreferrer\"", saved.Content);
        Assert.Equal(1, _app.Count("SELECT COUNT(*) FROM jobs WHERE kind='announce'"));
    }

    [Fact]
    public async Task GivenBlogReplies_WhenSynced_RequiresModerationAndPreservesDecisions()
    {
        using var app = new TestApp(moderated: true);
        const string noteId = "https://remote.example/notes/imported";
        var content = "<p>Original reply</p>";
        app.Remote.OnJson(HttpMethod.Get, $"{TestApp.Blog}/socialweb/replies/{TestApp.PostId}",
            (_, _) => new JsonObject { ["items"] = new JsonArray(noteId, noteId) });
        app.Remote.OnJson(HttpMethod.Get, RemoteActor, (_, _) => RemoteActorDocument());
        app.Remote.OnJson(HttpMethod.Get, noteId, (_, _) =>
        {
            var note = RemoteNote(noteId, $"{TestApp.Blog}/socialweb/notes/{TestApp.PostId}");
            note["content"] = content;
            note["published"] = "2024-06-07T08:09:10+02:00";
            return note;
        });
        var federation = app.Get<IFederationService>();
        var thread = app.Get<IDiscussionService>().Thread(TestApp.PostId);

        await federation.ImportLegacyAsync(thread, CancellationToken.None);
        var moderation = app.Get<IModerationService>();
        var pending = Assert.Single(moderation.Comments("pending", 0).Comments);
        Assert.Equal(new DateTimeOffset(2024, 6, 7, 8, 9, 10, TimeSpan.FromHours(2)), pending.Published);
        Assert.Equal(0, app.Get<IDiscussionService>().View(TestApp.PostId, 0, null).Total);
        moderation.Approve(pending.Id);
        await federation.ImportLegacyAsync(thread, CancellationToken.None);
        Assert.Empty(moderation.Comments("pending", 0).Comments);
        Assert.Equal(1, app.Get<IDiscussionService>().View(TestApp.PostId, 0, null).Total);

        content = "<p>Edited reply</p>";
        await federation.ImportLegacyAsync(thread, CancellationToken.None);
        Assert.Single(moderation.Comments("pending", 0).Comments);
        moderation.Remove(pending.Id);
        await federation.ImportLegacyAsync(thread, CancellationToken.None);
        Assert.Empty(moderation.Comments("pending", 0).Comments);
        Assert.Equal(0, app.Get<IDiscussionService>().View(TestApp.PostId, 0, null).Total);
    }

    [Fact]
    public async Task GivenAutomaticSyncDisabled_WhenWorkerRuns_DoesNotPollReplies()
    {
        using var app = new TestApp(settings: new() { ["Petrio:RunWorker"] = "true" });
        var requests = 0;
        app.Remote.OnJson(HttpMethod.Get, $"{TestApp.Blog}/socialweb/replies/{TestApp.PostId}",
            (_, _) => { Interlocked.Increment(ref requests); return new JsonObject { ["items"] = new JsonArray() }; });

        _ = app.Browser();
        await Task.Delay(300);

        Assert.Equal(0, Volatile.Read(ref requests));
    }

    [Fact]
    public async Task GivenExistingBlogInbox_WhenWorkerRuns_ImportsWithoutAReaderVisit()
    {
        using var app = new TestApp(moderated: true, settings: new() { ["Petrio:RunWorker"] = "true", ["Petrio:AutoSyncReplies"] = "true" });
        const string noteId = "https://remote.example/notes/background";
        app.Remote.OnJson(HttpMethod.Get, $"{TestApp.Blog}/socialweb/replies/{TestApp.PostId}",
            (_, _) => new JsonObject { ["items"] = new JsonArray(noteId) });
        app.Remote.OnJson(HttpMethod.Get, RemoteActor, (_, _) => RemoteActorDocument());
        app.Remote.OnJson(HttpMethod.Get, noteId, (_, _) =>
            RemoteNote(noteId, $"{TestApp.Blog}/socialweb/notes/{TestApp.PostId}"));

        _ = app.Browser();
        var moderation = app.Get<IModerationService>();
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (moderation.Summary().Pending == 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(50);
        }

        Assert.Single(moderation.Comments("pending", 0).Comments);
    }

    [Fact]
    public async Task GivenFailedAutomaticSync_WhenWorkerRuns_DoesNotMarkPostAsChecked()
    {
        using var app = new TestApp(settings: new() { ["Petrio:RunWorker"] = "true", ["Petrio:AutoSyncReplies"] = "true" });
        var requests = 0;
        app.Remote.On(HttpMethod.Get, $"{TestApp.Blog}/socialweb/replies/{TestApp.PostId}", (_, _) =>
        {
            Interlocked.Increment(ref requests);
            return new HttpResponseMessage(HttpStatusCode.BadGateway);
        });

        _ = app.Browser();
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (Volatile.Read(ref requests) == 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(50);
        }

        Assert.True(Volatile.Read(ref requests) > 0);
        Assert.Equal(0, app.Count("SELECT replies_checked FROM threads LIMIT 1"));
    }

    [Fact]
    public async Task GivenLocalCommentAndLike_WhenPublished_DeliversToOriginalBlogInbox()
    {
        var browser = _app.Browser();
        browser.SignIn();
        await browser.PostAsync($"/api/thread/{TestApp.PostId}/comments",
            new { content = "A reply", @public = true, request = Guid.NewGuid().ToString() });
        await browser.PostAsync($"/api/thread/{TestApp.PostId}/like", new { liked = true });
        await _app.Get<IFederationService>().DrainAsync(CancellationToken.None);

        var posts = _app.Remote.Requests
            .Where(entry => entry.Request.Method == HttpMethod.Post && entry.Request.RequestUri!.Host == "blog.example")
            .Select(entry => JsonNode.Parse(entry.Body!)!).ToList();
        Assert.Equal(2, posts.Count);
        var create = Assert.Single(posts, item => item["type"]!.GetValue<string>() == "Create");
        var like = Assert.Single(posts, item => item["type"]!.GetValue<string>() == "Like");
        var original = $"{TestApp.Blog}/socialweb/notes/{TestApp.PostId}";
        Assert.Equal(original, create["object"]!["inReplyTo"]!.GetValue<string>());
        Assert.Equal(original, like["object"]!.GetValue<string>());

        await browser.PostAsync($"/api/thread/{TestApp.PostId}/like", new { liked = false });
        await _app.Get<IFederationService>().DrainAsync(CancellationToken.None);
        var undo = JsonNode.Parse(_app.Remote.Requests.Last(entry =>
            entry.Request.Method == HttpMethod.Post && entry.Request.RequestUri!.Host == "blog.example").Body!)!;
        Assert.Equal(original, undo["object"]!["object"]!.GetValue<string>());
    }

    [Fact]
    public async Task GivenEarlierPetrioCommentAndLike_WhenUsingThem_PreservesTheirOriginalTarget()
    {
        var browser = _app.Browser();
        browser.SignIn();
        await browser.PostAsync($"/api/thread/{TestApp.PostId}/comments",
            new { content = "Earlier reply", @public = true, request = Guid.NewGuid().ToString() });
        await browser.PostAsync($"/api/thread/{TestApp.PostId}/like", new { liked = true });
        string id;
        using (var connection = _app.Database.Open())
        {
            id = connection.ExecuteScalar<string>("SELECT id FROM comments")!;
            connection.Execute("UPDATE comments SET replyto=NULL");
            connection.Execute("UPDATE likes SET target=NULL");
            connection.Execute("DELETE FROM jobs");
        }

        var note = _app.Get<IActivityPubDocuments>().Note(id)!;
        Assert.Equal(Root, note["inReplyTo"]!.GetValue<string>());
        await browser.PostAsync($"/api/thread/{TestApp.PostId}/like", new { liked = false });
        using var check = _app.Database.Open();
        var payload = JsonNode.Parse(check.ExecuteScalar<string>("SELECT object FROM jobs WHERE kind='unlike'")!)!;
        Assert.Equal(Root, payload["target"]!.GetValue<string>());
    }

    [Fact]
    public async Task GivenPreviouslyApprovedReply_WhenItsOriginReturnsGone_RemovesItFromBlog()
    {
        const string noteId = "https://remote.example/notes/deleted";
        _app.Remote.OnJson(HttpMethod.Get, $"{TestApp.Blog}/socialweb/replies/{TestApp.PostId}",
            (_, _) => new JsonObject { ["items"] = new JsonArray(noteId) });
        _app.Remote.OnJson(HttpMethod.Get, noteId, (_, _) =>
            RemoteNote(noteId, $"{TestApp.Blog}/socialweb/notes/{TestApp.PostId}"));
        var federation = _app.Get<IFederationService>();
        var discussions = _app.Get<IDiscussionService>();
        var thread = discussions.Thread(TestApp.PostId);
        await federation.ImportLegacyAsync(thread, CancellationToken.None);
        Assert.Equal(1, discussions.View(TestApp.PostId, 0, null).Total);

        _app.Remote.On(HttpMethod.Get, noteId, (_, _) => new HttpResponseMessage(HttpStatusCode.Gone));
        await federation.ImportLegacyAsync(thread, CancellationToken.None);

        Assert.Equal(0, discussions.View(TestApp.PostId, 0, null).Total);
    }

    [Fact]
    public async Task GivenTamperedBody_WhenDeliveredToInbox_RejectsSignature()
    {
        var response = await DeliverAsync(
            new JsonObject { ["id"] = "https://remote.example/create/2", ["type"] = "Create", ["actor"] = RemoteActor, ["object"] = RemoteNote() },
            request => request.Content = new StringContent("{\"type\":\"Create\",\"actor\":\"https://remote.example/users/reader\"}"));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal(0, _app.Count("SELECT COUNT(*) FROM comments"));
    }

    [Fact]
    public async Task GivenActivityForAnotherActor_WhenDeliveredToInbox_RejectsImpersonation()
    {
        var response = await DeliverAsync(new JsonObject
        {
            ["id"] = "https://other.example/create/1",
            ["type"] = "Create",
            ["actor"] = "https://other.example/users/victim",
            ["object"] = RemoteNote(),
        });

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal(0, _app.Count("SELECT COUNT(*) FROM comments"));
    }

    [Fact]
    public void GivenInvalidRemoteNotes_WhenIngesting_RejectsPrivateSpoofedAndUnrelatedReplies()
    {
        var federation = _app.Get<IFederationService>();
        var author = RemoteActorDocument();

        Assert.Throws<RemoteCommentRejectedException>(() =>
            federation.Ingest(RemoteNote("https://remote.example/notes/private", to: RemoteActor), RemoteActor, author, false));
        Assert.Throws<RemoteCommentRejectedException>(() =>
            federation.Ingest(RemoteNote("https://spoof.example/notes/1"), RemoteActor, author, false));
        Assert.Throws<RemoteCommentRejectedException>(() =>
            federation.Ingest(RemoteNote(inReplyTo: "https://other.example/post"), RemoteActor, author, false));
        Assert.Equal(0, _app.Count("SELECT COUNT(*) FROM comments"));
    }

    [Fact]
    public async Task GivenFollow_WhenDeliveredToInbox_StoresFollowerAndQueuesAcceptToPersonalInbox()
    {
        var response = await DeliverAsync(new JsonObject
        {
            ["id"] = "https://remote.example/follow/1",
            ["type"] = "Follow",
            ["actor"] = RemoteActor,
            ["object"] = $"{TestApp.Origin}/ap/users/blog",
        });

        using var connection = _app.Database.Open();
        var delivery = connection.QuerySingle<Data.DeliveryRow>("SELECT * FROM deliveries");
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal("https://remote.example/inbox", connection.ExecuteScalar<string>("SELECT inbox FROM followers"));
        Assert.Equal($"{RemoteActor}/inbox", delivery.Inbox);
        Assert.Equal("Accept", JsonNode.Parse(delivery.Body)!["type"]!.GetValue<string>());
    }

    [Fact]
    public async Task GivenFollowerAndActivity_WhenDraining_SendsVerifiableSignedDeliveriesAndKeepsDeleteJournal()
    {
        _app.Remote.On(HttpMethod.Post, "https://remote.example/inbox", (_, _) => new HttpResponseMessage(HttpStatusCode.Accepted));
        var browser = _app.Browser();
        var reader = browser.SignIn();
        using (var connection = _app.Database.Open())
        {
            connection.Execute("INSERT INTO followers VALUES ('blog', @RemoteActor, 'https://remote.example/follow/1', 'https://remote.example/inbox')",
                new { RemoteActor });
        }

        await browser.PostAsync($"/api/thread/{TestApp.PostId}/comments", new { content = "A federated comment", @public = true, request = Guid.NewGuid().ToString() });
        await browser.PostAsync($"/api/thread/{TestApp.PostId}/like", new { liked = true });
        await _app.Get<IFederationService>().DrainAsync(CancellationToken.None);

        var posts = _app.Remote.Requests.Where(entry => entry.Request.Method == HttpMethod.Post &&
            entry.Request.RequestUri!.Host == "remote.example").ToList();
        Assert.Equal(
            ["Announce", "Create", "Like"],
            posts.Select(post => JsonNode.Parse(post.Body!)!["type"]!.GetValue<string>()).Order().ToArray());
        var publicKey = _app.Get<ActorKey>().PublicKeyPem;
        foreach (var (request, body) in posts)
        {
            var signature = HttpSignatures.Parse(request.Headers.GetValues("Signature").Single())!;
            var digest = request.Headers.GetValues("Digest").Single();
            var signing = $"(request-target): post /inbox\nhost: remote.example\ndate: {request.Headers.Date!.Value:r}\ndigest: {digest}";
            Assert.Equal(HttpSignatures.Digest(Encoding.UTF8.GetBytes(body!)), digest);
            Assert.True(HttpSignatures.Verify(publicKey, signing, signature.Signature));
        }

        Assert.Contains(posts, post => post.Request.Headers.GetValues("Signature").Single().Contains($"/ap/users/{reader.Id}#main-key"));
        Assert.Equal(0, _app.Count("SELECT COUNT(*) FROM jobs"));
        Assert.Equal(0, _app.Count("SELECT COUNT(*) FROM deliveries"));
        using var check = _app.Database.Open();
        Assert.Equal("delete", check.ExecuteScalar<string>("PRAGMA journal_mode"));
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable, 0)]
    [InlineData(HttpStatusCode.Gone, 1)]
    public async Task GivenFailingInbox_WhenDraining_RetriesTransientFailuresAndStopsOnPermanentOnes(HttpStatusCode status, long failed)
    {
        _app.Remote.On(HttpMethod.Post, "https://remote.example/inbox", (_, _) => new HttpResponseMessage(status));
        var browser = _app.Browser();
        browser.SignIn();
        using (var connection = _app.Database.Open())
        {
            connection.Execute("INSERT INTO followers VALUES ('blog', @RemoteActor, 'https://remote.example/follow/1', 'https://remote.example/inbox')",
                new { RemoteActor });
        }

        await browser.PostAsync($"/api/thread/{TestApp.PostId}/like", new { liked = true });
        await _app.Get<IFederationService>().DrainAsync(CancellationToken.None);

        using var check = _app.Database.Open();
        var delivery = check.QuerySingle<Data.DeliveryRow>("SELECT * FROM deliveries");
        Assert.Equal(1, delivery.Attempts);
        Assert.Equal(failed, delivery.Failed);
        Assert.True(delivery.Next > _app.Database.Now);
    }
}
