using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using Dapper;
using Petrio.Data;
using Petrio.Federation;

namespace Petrio.Tests;

public sealed class UrlDiscussionTests : IDisposable
{
    private readonly TestApp _app = new();

    public void Dispose() => _app.Dispose();

    [Fact]
    public async Task GivenOrdinaryPage_WhenOpened_PublishesOneGlobalRootAndReusesIt()
    {
        const string url = "https://article.example/story";
        const string inbox = "https://follower.example/inbox";
        _app.Remote.On(HttpMethod.Get, url, (_, _) => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("<html><title>A useful story</title></html>", Encoding.UTF8, "text/html"),
        });
        _app.Remote.On(HttpMethod.Post, inbox, (_, _) => new HttpResponseMessage(HttpStatusCode.Accepted));
        using (var connection = _app.Database.Open())
        {
            connection.Execute("INSERT INTO followers VALUES ('global', 'https://follower.example/u', 'https://follower.example/follow', @inbox)", new { inbox });
        }
        var browser = _app.Browser();
        browser.SignIn();

        var created = await browser.PostAsync("/api/discussions", new { url });
        var body = (await created.Content.ReadFromJsonAsync<JsonObject>())!;
        var id = body["id"]!.GetValue<string>();
        var repeated = await browser.PostAsync("/api/discussions", new { url = $"{url}#section" });
        var documents = _app.Get<IActivityPubDocuments>();
        var root = documents.Note($"thread-{id}")!;
        var actor = documents.WebFinger("acct:global@comments.example")!;
        var outbox = documents.Outbox("global", 0)!;
        await _app.Get<IFederationService>().DrainAsync(CancellationToken.None);

        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        Assert.Equal(HttpStatusCode.OK, repeated.StatusCode);
        Assert.Equal(id, (await repeated.Content.ReadFromJsonAsync<JsonObject>())!["id"]!.GetValue<string>());
        Assert.Equal("global", body["kind"]!.GetValue<string>());
        Assert.Equal($"{TestApp.Origin}/ap/users/global", root["attributedTo"]!.GetValue<string>());
        Assert.Contains("A useful story", root["content"]!.GetValue<string>());
        Assert.Equal("acct:global@comments.example", actor["subject"]!.GetValue<string>());
        Assert.Single(outbox["orderedItems"]!.AsArray());
        var delivery = _app.Remote.Requests.Single(entry => entry.Request.Method == HttpMethod.Post && entry.Request.RequestUri!.ToString() == inbox);
        var activity = JsonNode.Parse(delivery.Body!)!;
        Assert.Equal("Create", activity["type"]!.GetValue<string>());
        Assert.Equal(root["id"]!.GetValue<string>(), activity["object"]!["id"]!.GetValue<string>());
        Assert.Contains("/ap/users/global#main-key", delivery.Request.Headers.GetValues("Signature").Single());
        Assert.Equal(0, _app.Count("SELECT COUNT(*) FROM jobs WHERE kind='root'"));
    }

    [Fact]
    public async Task GivenActivityPubPage_WhenOpened_ReusesCanonicalRootAndDeliversToItsAuthor()
    {
        const string page = "https://remote.example/@author/1";
        const string note = "https://remote.example/notes/1";
        const string actor = "https://remote.example/users/author";
        const string inbox = "https://remote.example/inbox";
        _app.Remote.On(HttpMethod.Get, page, (_, _) => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("<title>Original</title><link rel=\"alternate\" type=\"application/activity+json\" href=\"/notes/1\">",
                Encoding.UTF8, "text/html"),
        });
        _app.Remote.OnJson(HttpMethod.Get, note, (_, _) => new JsonObject
        {
            ["id"] = note, ["type"] = "Note", ["attributedTo"] = actor,
            ["to"] = new JsonArray(ApJson.Public), ["content"] = "<p>Hello remote world</p><script>bad()</script>",
        });
        _app.Remote.OnJson(HttpMethod.Get, actor, (_, _) => new JsonObject { ["id"] = actor, ["inbox"] = inbox });
        _app.Remote.On(HttpMethod.Post, inbox, (_, _) => new HttpResponseMessage(HttpStatusCode.Accepted));
        var browser = _app.Browser();
        browser.SignIn();
        var response = await browser.PostAsync("/api/discussions", new { url = page });
        var result = (await response.Content.ReadFromJsonAsync<JsonObject>())!;
        var id = result["id"]!.GetValue<string>();
        var again = await browser.PostAsync("/api/discussions", new { url = note });
        var view = await browser.GetJsonAsync($"/api/thread/{id}");
        var comment = await browser.PostAsync($"/api/thread/{id}/comments", new
        {
            content = "A reply", @public = true, request = Guid.NewGuid().ToString(),
        });
        var commentId = (await comment.Content.ReadFromJsonAsync<JsonObject>())!["id"]!.GetValue<string>();
        var permalink = await browser.SendAsync(HttpMethod.Get, $"/comments/{commentId}");
        await _app.Get<IFederationService>().DrainAsync(CancellationToken.None);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        Assert.Equal(id, (await again.Content.ReadFromJsonAsync<JsonObject>())!["id"]!.GetValue<string>());
        Assert.Equal("remote", view["kind"]!.GetValue<string>());
        Assert.Equal(note, view["note"]!.GetValue<string>());
        Assert.Equal("Hello remote world", view["rootText"]!.GetValue<string>());
        Assert.Equal($"{TestApp.Origin}/embed?post={id}&comment={commentId}", permalink.Headers.Location!.ToString());
        Assert.Null(_app.Get<IActivityPubDocuments>().Note($"thread-{id}"));
        Assert.Null(_app.Get<IActivityPubDocuments>().ThreadFor($"{TestApp.Origin}/ap/notes/thread-{id}"));
        var sent = _app.Remote.Requests.Where(entry => entry.Request.Method == HttpMethod.Post && entry.Request.RequestUri!.ToString() == inbox)
            .Select(entry => JsonNode.Parse(entry.Body!)!).Single();
        Assert.Equal(note, sent["object"]!["inReplyTo"]!.GetValue<string>());
        Assert.Contains(sent["cc"]!.AsArray(), value => value!.GetValue<string>() == actor);
        Assert.DoesNotContain(_app.Remote.Requests, entry => entry.Request.Method == HttpMethod.Post && entry.Request.RequestUri!.Host == "blog.example");
    }

    [Theory]
    [InlineData("http://example.com/")]
    [InlineData("https://127.0.0.1/")]
    [InlineData("https://user:pass@example.com/")]
    [InlineData("https://example.com:8443/")]
    public async Task GivenUnsafeUrl_WhenOpening_RejectsWithoutFetching(string url)
    {
        var browser = _app.Browser();
        browser.SignIn();
        var response = await browser.PostAsync("/api/discussions", new { url });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(_app.Remote.Requests);
    }

    [Fact]
    public async Task GivenUnsafeRedirectOrBrokenAlternate_WhenOpening_DoesNotCreateRoot()
    {
        _app.Remote.On(HttpMethod.Get, "https://redirect.example/", (_, _) =>
            new HttpResponseMessage(HttpStatusCode.Redirect) { Headers = { Location = new Uri("https://127.0.0.1/private") } });
        _app.Remote.On(HttpMethod.Get, "https://broken.example/", (_, _) => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("<link rel=\"alternate\" type=\"application/activity+json\" href=\"/bad\">", Encoding.UTF8, "text/html"),
        });
        var browser = _app.Browser();
        browser.SignIn();
        var redirect = await browser.PostAsync("/api/discussions", new { url = "https://redirect.example/" });
        var alternate = await browser.PostAsync("/api/discussions", new { url = "https://broken.example/" });
        Assert.Equal(HttpStatusCode.BadGateway, redirect.StatusCode);
        Assert.Equal(HttpStatusCode.BadGateway, alternate.StatusCode);
        Assert.Equal(0, _app.Count("SELECT COUNT(*) FROM threads WHERE kind<>'blog'"));
        Assert.Equal(0, _app.Count("SELECT COUNT(*) FROM jobs WHERE kind='root'"));
    }

    [Fact]
    public async Task GivenGuest_WhenOpeningUrl_RequiresSignIn()
    {
        var browser = _app.Browser();
        await browser.GuestAsync();
        var response = await browser.PostAsync("/api/discussions", new { url = "https://article.example/" });
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Empty(_app.Remote.Requests);
    }

    [Fact]
    public async Task GivenExistingBlogPage_WhenOpened_ReusesItWithoutFetching()
    {
        var browser = _app.Browser();
        browser.SignIn();
        var response = await browser.PostAsync("/api/discussions", new { url = TestApp.PostUrl });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(TestApp.PostId, (await response.Content.ReadFromJsonAsync<JsonObject>())!["id"]!.GetValue<string>());
        Assert.Empty(_app.Remote.Requests);
    }

    [Fact]
    public async Task GivenDiscoveryTimeout_WhenOpening_ReturnsErrorWithoutCreatingRoot()
    {
        _app.Remote.On(HttpMethod.Get, "https://timeout.example/", (_, _) => throw new TaskCanceledException("Timeout"));
        var browser = _app.Browser();
        browser.SignIn();
        var response = await browser.PostAsync("/api/discussions", new { url = "https://timeout.example/" });
        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.Equal(0, _app.Count("SELECT COUNT(*) FROM threads WHERE kind<>'blog'"));
    }

    [Fact]
    public async Task GivenMissingCsrf_WhenOpening_RejectsRequest()
    {
        var browser = _app.Browser();
        browser.SignIn();
        var response = await browser.SendAsync(HttpMethod.Post, "/api/discussions",
            new { url = "https://article.example/" }, csrf: "invalid");
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Empty(_app.Remote.Requests);
    }
}
