using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Dapper;
using Petrio.Auth;
using Petrio.Federation;
using Petrio.Network;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Petrio.Tests;

public sealed class SignInTests
{
    private static async Task<(Uri Url, TestApp.Client Browser)> StartAsync(TestApp app, string provider, string? hint = null, TestApp.Client? browser = null)
    {
        browser ??= app.Browser();
        await browser.RefreshAsync();

        var response = await browser.PostAsync($"/auth/{provider}/start", new { thread = TestApp.PostId, hint });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonObject>();
        return (new Uri(body!["url"]!.GetValue<string>()), browser);
    }

    private static Task<HttpResponseMessage> CallbackAsync(TestApp.Client browser, string provider, string state) =>
        browser.SendAsync(HttpMethod.Get, $"/auth/{provider}/callback?state={Uri.EscapeDataString(state)}&code=test");

    private static string Query(Uri url, string name) =>
        System.Web.HttpUtility.ParseQueryString(url.Query)[name]!;

    [Fact]
    public async Task GivenAccountSignIn_WhenProviderReturns_RedirectsToAccount()
    {
        using var app = new TestApp(settings: new() { ["Petrio:GitHub:ClientId"] = "client", ["Petrio:GitHub:ClientSecret"] = "secret" });
        app.Remote.OnJson(HttpMethod.Post, "https://github.com/login/oauth/access_token", (_, _) => new { access_token = "token" });
        app.Remote.OnJson(HttpMethod.Get, "https://api.github.com/user", (_, _) => new { id = 123, login = "reader", name = "Reader" });
        var browser = app.Browser();
        await browser.RefreshAsync();
        var start = await browser.PostAsync("/auth/github/start", new { account = true });
        var url = new Uri((await start.Content.ReadFromJsonAsync<JsonObject>())!["url"]!.GetValue<string>());
        var callback = await CallbackAsync(browser, "github", Query(url, "state"));
        await browser.RefreshAsync();
        var conflicting = await browser.PostAsync("/auth/github/start", new { account = true, admin = true });

        Assert.Equal(HttpStatusCode.Redirect, callback.StatusCode);
        Assert.Equal("/account", callback.Headers.Location!.ToString());
        Assert.Equal(HttpStatusCode.BadRequest, conflicting.StatusCode);
        Assert.NotNull((await browser.GetJsonAsync("/api/session"))["user"]);
    }

    [Fact]
    public async Task GivenGitHub_WhenSigningIn_BindsBrowserStateAndProviderAndKeepsNumericIdentity()
    {
        using var app = new TestApp(settings: new() { ["Petrio:GitHub:ClientId"] = "client", ["Petrio:GitHub:ClientSecret"] = "secret" });
        var login = "reader";
        var avatarUrl = "https://avatars.example/photo";
        byte[] image = [0xff, 0xd8, 0xff, 0xd9];
        app.Remote.OnJson(HttpMethod.Post, "https://github.com/login/oauth/access_token", (_, _) => new { access_token = "token", token_type = "bearer" });
        app.Remote.OnJson(HttpMethod.Get, "https://api.github.com/user", (request, _) =>
        {
            Assert.Equal("Bearer token", request.Headers.Authorization!.ToString());
            return new { id = 12345, login, name = "Reader", avatar_url = avatarUrl };
        });
        app.Remote.On(HttpMethod.Get, avatarUrl, (request, _) =>
        {
            Assert.Null(request.Headers.Authorization);
            var content = new ByteArrayContent(image);
            content.Headers.ContentType = new("image/jpeg");
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        });

        var (url, browser) = await StartAsync(app, "github");
        var wrongState = await CallbackAsync(browser, "github", "wrong");
        var wrongProvider = await CallbackAsync(browser, "linkedin", Query(url, "state"));
        var signedIn = await CallbackAsync(browser, "github", Query(url, "state"));
        login = "renamed-reader";
        avatarUrl = "http://127.0.0.1/unsafe";
        var (second, _) = await StartAsync(app, "github", browser: browser);
        await CallbackAsync(browser, "github", Query(second, "state"));

        Assert.Equal("S256", Query(url, "code_challenge_method"));
        Assert.Equal(HttpStatusCode.BadRequest, wrongState.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, wrongProvider.StatusCode);
        Assert.Equal(HttpStatusCode.Redirect, signedIn.StatusCode);
        Assert.Equal($"{TestApp.PostUrl}#comments-wrapper", signedIn.Headers.Location!.ToString());
        Assert.Contains("code_verifier=", app.Remote.Requests.First(entry => entry.Request.RequestUri!.Host == "github.com").Body);
        Assert.True(browser.Cookies.ContainsKey("discussion-session"));
        Assert.False(browser.Cookies.ContainsKey(SocialSignIn.LoginCookie));
        Assert.Equal(1, app.Count("SELECT COUNT(*) FROM users"));
        using var connection = app.Database.Open();
        Assert.Equal("12345", connection.ExecuteScalar<string>("SELECT subject FROM users"));
        Assert.Equal("https://github.com/renamed-reader", connection.ExecuteScalar<string>("SELECT profile FROM users"));
        var id = connection.QuerySingle<string>("SELECT id FROM users");
        var documents = app.Get<IActivityPubDocuments>();
        var actor = documents.Actor(id)!;
        Assert.Equal("Reader (GitHub)", actor["name"]!.GetValue<string>());
        Assert.Contains("signed in with GitHub", actor["summary"]!.GetValue<string>());
        Assert.Contains("Powered by", actor["summary"]!.GetValue<string>());
        Assert.StartsWith($"{documents.ActorUrl(id)}/avatar?v=", actor["icon"]!["url"]!.GetValue<string>());
        var avatar = await browser.SendAsync(HttpMethod.Get, $"/ap/users/{id}/avatar");
        Assert.Equal("image/jpeg", avatar.Content.Headers.ContentType!.MediaType);
        Assert.Equal(image, await avatar.Content.ReadAsByteArrayAsync());
        Assert.Equal("nosniff", avatar.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal("reader_githubcom", actor["preferredUsername"]!.GetValue<string>());
        foreach (var lookup in new[] { "acct:Reader_GitHubCom@comments.example", $"acct:{id}@comments.example", documents.ActorUrl(id) })
        {
            var discovery = documents.WebFinger(lookup)!;
            Assert.Equal("acct:reader_githubcom@comments.example", discovery["subject"]!.GetValue<string>());
            Assert.Equal(documents.ActorUrl(id), discovery["links"]![0]!["href"]!.GetValue<string>());
        }
    }

    [Fact]
    public async Task GivenLinkedIn_WhenSigningInWithoutNonce_ValidatesStateTokenAndUserinfoSubject()
    {
        using var app = new TestApp(settings: new() { ["Petrio:LinkedIn:ClientId"] = "client", ["Petrio:LinkedIn:ClientSecret"] = "secret" });
        using var rsa = RSA.Create(2048);
        using var untrustedRsa = RSA.Create(2048);
        var key = new RsaSecurityKey(rsa) { KeyId = "test" };
        var untrustedKey = new RsaSecurityKey(untrustedRsa) { KeyId = "test" };
        var signingKey = key;
        var jwk = JsonWebKeyConverter.ConvertFromRSASecurityKey(new RsaSecurityKey(rsa.ExportParameters(false)) { KeyId = "test" });
        string? nonce = null;
        var audience = "client";
        var userinfoSubject = "linkedin-subject";
        app.Remote.OnJson(HttpMethod.Get, "https://www.linkedin.com/oauth/openid/jwks", (_, _) =>
            new { keys = new[] { new { kty = jwk.Kty, n = jwk.N, e = jwk.E, kid = "test", alg = "RS256", use = "sig" } } });
        app.Remote.OnJson(HttpMethod.Post, "https://www.linkedin.com/oauth/v2/accessToken", (_, _) => new
        {
            access_token = "token",
            token_type = "bearer",
            id_token = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
            {
                Issuer = "https://www.linkedin.com/oauth",
                Audience = audience,
                Claims = nonce is null
                    ? new Dictionary<string, object> { ["sub"] = "linkedin-subject" }
                    : new Dictionary<string, object> { ["sub"] = "linkedin-subject", ["nonce"] = nonce },
                Expires = DateTime.UtcNow.AddMinutes(10),
                SigningCredentials = new SigningCredentials(signingKey, SecurityAlgorithms.RsaSha256),
            }),
        });
        app.Remote.OnJson(HttpMethod.Get, "https://api.linkedin.com/v2/userinfo", (_, _) =>
            new { sub = userinfoSubject, name = "LinkedIn reader", picture = "https://images.example/linkedin?signature=private" });
        app.Remote.On(HttpMethod.Get, "https://images.example/linkedin", (request, _) =>
        {
            Assert.Null(request.Headers.Authorization);
            var content = new ByteArrayContent([137, 80, 78, 71]);
            content.Headers.ContentType = new("image/png");
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        });

        var (url, browser) = await StartAsync(app, "linkedin");
        var wrongState = await CallbackAsync(browser, "linkedin", "wrong");
        var valid = await CallbackAsync(browser, "linkedin", Query(url, "state"));
        var (second, _) = await StartAsync(app, "linkedin", browser: browser);
        userinfoSubject = "different-person";
        var mismatched = await CallbackAsync(browser, "linkedin", Query(second, "state"));
        var (third, _) = await StartAsync(app, "linkedin", browser: browser);
        userinfoSubject = "linkedin-subject";
        audience = "different-client";
        var wrongAudience = await CallbackAsync(browser, "linkedin", Query(third, "state"));
        var (fourth, _) = await StartAsync(app, "linkedin", browser: browser);
        audience = "client";
        nonce = "unexpected-nonce";
        var unexpectedNonce = await CallbackAsync(browser, "linkedin", Query(fourth, "state"));
        var (fifth, _) = await StartAsync(app, "linkedin", browser: browser);
        nonce = null;
        signingKey = untrustedKey;
        var wrongSignature = await CallbackAsync(browser, "linkedin", Query(fifth, "state"));
        var (sixth, _) = await StartAsync(app, "linkedin", browser: browser);
        signingKey = key;
        var loginToken = browser.Cookies[SocialSignIn.LoginCookie];
        app.Database.SetTemporary("login", Petrio.Data.Database.Hash(loginToken),
            new { Provider = "linkedin", Thread = TestApp.PostId, Verifier = "old", Nonce = "old-nonce", Server = (string?)null, BlueskyState = (string?)null },
            TimeSpan.FromMinutes(10));
        var missingLegacyNonce = await CallbackAsync(browser, "linkedin", Query(sixth, "state"));
        nonce = "old-nonce";
        var validLegacyNonce = await CallbackAsync(browser, "linkedin", Query(sixth, "state"));

        Assert.Null(System.Web.HttpUtility.ParseQueryString(url.Query)["nonce"]);
        Assert.Equal(HttpStatusCode.BadRequest, wrongState.StatusCode);
        Assert.Equal(HttpStatusCode.Redirect, valid.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, mismatched.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, wrongAudience.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, unexpectedNonce.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, wrongSignature.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, missingLegacyNonce.StatusCode);
        Assert.Equal(HttpStatusCode.Redirect, validLegacyNonce.StatusCode);
        Assert.DoesNotContain("expired or been cancelled", await wrongAudience.Content.ReadAsStringAsync());
        using var connection = app.Database.Open();
        Assert.Equal("linkedin-subject", connection.ExecuteScalar<string>("SELECT subject FROM users"));
        Assert.Equal(Guid.Parse(connection.QuerySingle<string>("SELECT id FROM users")).ToString("N") + "_linkedincom",
            connection.QuerySingle<string>("SELECT username FROM users"));
        var id = connection.QuerySingle<string>("SELECT id FROM users");
        var actor = app.Get<IActivityPubDocuments>().Actor(id)!;
        Assert.Equal("LinkedIn reader (LinkedIn)", actor["name"]!.GetValue<string>());
        Assert.StartsWith($"{TestApp.Origin}/ap/users/{id}/avatar?v=", actor["icon"]!["url"]!.GetValue<string>());
        Assert.DoesNotContain("signature", actor.ToJsonString());
        var avatar = await browser.SendAsync(HttpMethod.Get, $"/ap/users/{id}/avatar");
        Assert.Equal("image/png", avatar.Content.Headers.ContentType!.MediaType);
    }

    [Fact]
    public void GivenExistingGitHubReader_UsesPublicNumericAvatarUntilNextSignIn()
    {
        using var app = new TestApp();
        var user = app.Browser().SignIn(subject: "12345");
        var actor = app.Get<IActivityPubDocuments>().Actor(user.Id)!;
        Assert.Equal("https://avatars.githubusercontent.com/u/12345?v=4", actor["icon"]!["url"]!.GetValue<string>());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GivenMastodon_WhenSigningIn_RegistersOncePerServerAndCompletesPkce(bool accountHasActor)
    {
        using var app = new TestApp();
        app.Database.SetTemporary("mastodon-app", "https://mastodon.example",
            new { ClientId = "old-client", ClientSecret = "old-secret" }, TimeSpan.FromDays(1));
        app.Remote.OnJson(HttpMethod.Post, "https://mastodon.example/api/v1/apps", (_, body) =>
        {
            Assert.Equal("read:accounts read:search write:statuses write:favourites", JsonNode.Parse(body!)!["scopes"]!.GetValue<string>());
            return new { client_id = "mastodon-client", client_secret = "mastodon-secret" };
        });
        app.Remote.OnJson(HttpMethod.Post, "https://mastodon.example/oauth/token", (_, _) => new { access_token = "token", token_type = "bearer" });
        app.Remote.OnJson(HttpMethod.Get, "https://mastodon.example/api/v1/accounts/verify_credentials", (_, _) =>
            new JsonObject
            {
                ["id"] = "42",
                ["username"] = "reader",
                ["display_name"] = "Mastodon reader",
                ["url"] = "https://mastodon.example/@reader",
                ["uri"] = accountHasActor ? "https://mastodon.example/users/reader" : null,
            });
        app.Remote.OnJson(HttpMethod.Get, "https://mastodon.example/@reader", (request, _) =>
        {
            Assert.Contains(request.Headers.Accept, header => header.MediaType == "application/activity+json");
            return new { id = "https://mastodon.example/users/reader" };
        });

        var (url, browser) = await StartAsync(app, "mastodon", "@reader@mastodon.example");
        var signedIn = await CallbackAsync(browser, "mastodon", Query(url, "state"));
        await StartAsync(app, "mastodon", "mastodon.example", browser);

        Assert.Equal("mastodon.example", url.Host);
        Assert.Equal("read:accounts read:search write:statuses write:favourites", Query(url, "scope"));
        Assert.Equal("S256", Query(url, "code_challenge_method"));
        Assert.Equal(HttpStatusCode.Redirect, signedIn.StatusCode);
        Assert.Single(app.Remote.Requests, entry => entry.Request.RequestUri!.AbsolutePath == "/api/v1/apps");
        Assert.Contains("code_verifier=", app.Remote.Requests.Single(entry => entry.Request.RequestUri!.AbsolutePath == "/oauth/token").Body);
        using var connection = app.Database.Open();
        Assert.Equal("mastodon:https://mastodon.example|42", connection.ExecuteScalar<string>("SELECT provider || '|' || subject FROM users"));
        Assert.Equal("reader@mastodon.example", connection.ExecuteScalar<string>("SELECT handle FROM users"));
        Assert.Equal("https://mastodon.example/users/reader", connection.ExecuteScalar<string>("SELECT remoteactor FROM users"));
        var id = connection.QuerySingle<string>("SELECT id FROM users");
        var username = connection.QuerySingle<string>("SELECT username FROM users");
        Assert.Null(app.Get<IActivityPubDocuments>().Actor(id));
        Assert.Null(app.Get<IActivityPubDocuments>().WebFinger($"acct:{id}@comments.example"));
        Assert.Null(app.Get<IActivityPubDocuments>().WebFinger($"acct:{username}@comments.example"));
    }

    [Theory]
    [InlineData("http://mastodon.social")]
    [InlineData("https://user:password@mastodon.social")]
    [InlineData("https://127.0.0.1")]
    [InlineData("https://[::1]")]
    [InlineData("https://169.254.169.254")]
    [InlineData("https://mastodon.social/path")]
    [InlineData("https://localhost")]
    public void GivenUnsafeServer_MastodonOrigin_ThrowsArgumentException(string value) =>
        Assert.Throws<ArgumentException>(() => SocialSignIn.MastodonOrigin(value));

    [Fact]
    public void GivenAccountHandle_MastodonOrigin_ReturnsServerOrigin() =>
        Assert.Equal("https://mastodon.social", SocialSignIn.MastodonOrigin("@reader@mastodon.social"));

    [Theory]
    [InlineData("127.0.0.1", false)]
    [InlineData("10.0.0.1", false)]
    [InlineData("100.64.0.1", false)]
    [InlineData("172.16.0.1", false)]
    [InlineData("192.168.0.1", false)]
    [InlineData("169.254.169.254", false)]
    [InlineData("::1", false)]
    [InlineData("::ffff:127.0.0.1", false)]
    [InlineData("fc00::1", false)]
    [InlineData("fe80::1", false)]
    [InlineData("2002:7f00:0001::1", false)]
    [InlineData("8.8.8.8", true)]
    [InlineData("2606:4700:4700::1111", true)]
    public void GivenAddress_IsPublic_RejectsPrivateRanges(string address, bool expected) =>
        Assert.Equal(expected, PublicHttp.IsPublic(IPAddress.Parse(address)));

    [Fact]
    public async Task GivenBlueskyOnHttps_ClientMetadata_RequestsIdentityOnlyWithDpop()
    {
        using var app = new TestApp(settings: new() { ["Petrio:Bluesky:Enabled"] = "true" });
        var browser = app.Browser();

        var metadata = await browser.GetJsonAsync("/client-metadata.json");
        var session = await browser.GetJsonAsync("/api/session");

        Assert.Equal($"{TestApp.Origin}/client-metadata.json", metadata["client_id"]!.GetValue<string>());
        Assert.Equal("atproto", metadata["scope"]!.GetValue<string>());
        Assert.True(metadata["dpop_bound_access_tokens"]!.GetValue<bool>());
        Assert.Equal($"{TestApp.Origin}/auth/bluesky/callback", metadata["redirect_uris"]![0]!.GetValue<string>());
        Assert.Contains("bluesky", session["providers"]!.AsArray().Select(provider => provider!.GetValue<string>()));
    }

    [Fact]
    public async Task GivenUnconfiguredProvider_WhenStarting_ReturnsProblem()
    {
        using var app = new TestApp();
        var browser = app.Browser();
        await browser.GuestAsync();

        var response = await browser.PostAsync("/auth/github/start", new { thread = TestApp.PostId });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType!.MediaType);
    }
}
