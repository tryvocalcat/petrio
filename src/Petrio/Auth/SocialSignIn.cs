using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Dapper;
using Petrio.Data;
using Petrio.Network;
using Petrio.Services;
using idunno.AtProto;
using idunno.AtProto.Authentication;
using idunno.Bluesky;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Petrio.Auth;

/// <summary>
/// Social sign-in with GitHub, LinkedIn, Mastodon and Bluesky.
/// </summary>
/// <remarks>
/// Sign-in verifies identity for all providers. Mastodon also requests publish scopes so comments and likes can be posted natively.
/// Pending logins are bound to the browser by an HttpOnly cookie and stored encrypted server-side.
/// </remarks>
public interface ISocialSignIn
{
    /// <summary>Gets the providers that are configured.</summary>
    IReadOnlyList<string> Providers { get; }

    /// <summary>Gets the Bluesky client metadata document, when Bluesky runs on a public HTTPS origin.</summary>
    JsonObject? BlueskyClientMetadata { get; }

    /// <summary>Starts sign-in and returns the provider URL to open.</summary>
    /// <param name="context">The HTTP context, used to bind the login to the browser.</param>
    /// <param name="provider">The provider name.</param>
    /// <param name="thread">The article to return to.</param>
    /// <param name="hint">The Mastodon server or Bluesky handle.</param>
    /// <param name="cancellationToken">Token to cancel the operation.</param>
    /// <returns>The provider authorization URL.</returns>
    /// <exception cref="DiscussionException">Thrown when sign-in cannot start.</exception>
    Task<string> StartAsync(HttpContext context, string provider, string thread, string? hint, CancellationToken cancellationToken);

    /// <summary>Completes sign-in from the provider callback and starts a session.</summary>
    /// <param name="context">The HTTP context.</param>
    /// <param name="provider">The provider name.</param>
    /// <param name="cancellationToken">Token to cancel the operation.</param>
    /// <returns>The article ID to return to.</returns>
    /// <exception cref="SignInFailedException">Thrown when the callback is invalid.</exception>
    Task<string> FinishAsync(HttpContext context, string provider, CancellationToken cancellationToken);
}

/// <summary>Sign-in could not be completed.</summary>
/// <param name="message">An explanation for logs.</param>
public sealed class SignInFailedException(string message) : Exception(message);

/// <inheritdoc cref="ISocialSignIn"/>
public sealed partial class SocialSignIn : ISocialSignIn
{
    /// <summary>The cookie binding a pending login to the browser.</summary>
    public const string LoginCookie = "discussion-login";

    private const string ClientName = "The Raccoon Bytes comments";
    private const string LinkedInIssuer = "https://www.linkedin.com/oauth";
    private const string MastodonAppKind = "mastodon-app-write";
    private static readonly TimeSpan LoginLifetime = TimeSpan.FromMinutes(10);
    private readonly Database _database;
    private readonly IHttpClientFactory _http;
    private readonly ILogger<SocialSignIn> _logger;
    private readonly PetrioOptions _options;
    private readonly ISessionService _sessions;
    private JsonWebKeySet? _linkedInKeys;
    private DateTimeOffset _linkedInKeysFetched;

    /// <summary>Creates the service.</summary>
    /// <param name="database">The database.</param>
    /// <param name="sessions">The session service.</param>
    /// <param name="http">The outbound client factory.</param>
    /// <param name="options">The service settings.</param>
    /// <param name="logger">The logger.</param>
    public SocialSignIn(
        Database database,
        ISessionService sessions,
        IHttpClientFactory http,
        IOptions<PetrioOptions> options,
        ILogger<SocialSignIn> logger)
    {
        _database = database;
        _sessions = sessions;
        _http = http;
        _logger = logger;
        _options = options.Value;
        List<string> providers = [];
        if (_options.GitHub.Configured)
        {
            providers.Add("github");
        }

        if (_options.LinkedIn.Configured)
        {
            providers.Add("linkedin");
        }

        providers.Add("mastodon");
        if (_options.Bluesky.Enabled)
        {
            providers.Add("bluesky");
        }

        Providers = providers;
        if (_options.Bluesky.Enabled && _options.Secure)
        {
            BlueskyClientMetadata = new JsonObject
            {
                ["client_id"] = BlueskyClientId,
                ["client_name"] = ClientName,
                ["client_uri"] = _options.Origin,
                ["redirect_uris"] = new JsonArray(Callback("bluesky")),
                ["grant_types"] = new JsonArray("authorization_code", "refresh_token"),
                ["response_types"] = new JsonArray("code"),
                ["scope"] = "atproto",
                ["application_type"] = "web",
                ["token_endpoint_auth_method"] = "none",
                ["dpop_bound_access_tokens"] = true,
            };
        }
    }

    /// <inheritdoc/>
    public IReadOnlyList<string> Providers { get; }

    /// <inheritdoc/>
    public JsonObject? BlueskyClientMetadata { get; }

    private string BlueskyClientId => _options.Secure
        ? $"{_options.Origin}/client-metadata.json"
        : $"http://localhost?redirect_uri={Uri.EscapeDataString(Callback("bluesky"))}&scope=atproto";

    /// <summary>Normalizes a Mastodon server or account into its HTTPS origin.</summary>
    /// <param name="input">For example <c>mastodon.social</c> or <c>@reader@mastodon.social</c>.</param>
    /// <returns>The origin.</returns>
    /// <exception cref="ArgumentException">Thrown when the input is not a public HTTPS server.</exception>
    public static string MastodonOrigin(string? input)
    {
        var value = (input ?? "").Trim();
        if (value.StartsWith('@'))
        {
            value = value[1..].Split('@')[^1];
        }

        var uri = PublicHttp.RequireHttps(value.Contains("://", StringComparison.Ordinal) ? value : $"https://{value}");
        if (uri.AbsolutePath != "/" || uri.Query.Length > 0 || uri.Fragment.Length > 0)
        {
            throw new ArgumentException("Enter your Mastodon server, such as mastodon.social.", nameof(input));
        }

        return uri.GetLeftPart(UriPartial.Authority);
    }

    /// <inheritdoc/>
    public async Task<string> StartAsync(
        HttpContext context,
        string provider,
        string thread,
        string? hint,
        CancellationToken cancellationToken)
    {
        if (!Providers.Contains(provider))
        {
            throw new DiscussionException(StatusCodes.Status400BadRequest, "This sign-in provider is not enabled.");
        }

        var token = Database.RandomToken();
        var verifier = Database.RandomToken();
        string url;
        string? server = null;
        string? blueskyState = null;
        switch (provider)
        {
            case "github":
                url = AuthorizeUrl("https://github.com/login/oauth/authorize", _options.GitHub.ClientId!, provider, "read:user", token, verifier);
                break;
            case "linkedin":
                url = AuthorizeUrl("https://www.linkedin.com/oauth/v2/authorization", _options.LinkedIn.ClientId!, provider, "openid profile", token, null);
                break;
            case "mastodon":
                server = MastodonOrigin(hint);
                var app = await MastodonAppAsync(server, cancellationToken);
                url = AuthorizeUrl(
                    $"{server}/oauth/authorize",
                    app.ClientId,
                    provider,
                    "read:accounts read:search write:statuses write:favourites",
                    token,
                    verifier);
                break;
            default:
                if (hint is null || !BlueskyHandle().IsMatch(hint))
                {
                    throw new ArgumentException("Enter your Bluesky handle, such as name.bsky.social.", nameof(hint));
                }

                using (var agent = BlueskyAgent())
                {
                    var client = agent.CreateOAuthClient();
                    url = (await agent.BuildOAuth2LoginUri(
                        client,
                        new Handle(hint),
                        scopes: ["atproto"],
                        returnUri: new Uri(Callback("bluesky")),
                        cancellationToken: cancellationToken)).AbsoluteUri;
                    blueskyState = client.State?.ToJson() ?? throw new InvalidOperationException("Bluesky did not return login state.");
                }

                break;
        }

        _database.SetTemporary(
            "login",
            Database.Hash(token),
            new PendingLogin(provider, thread, verifier, null, server, blueskyState),
            LoginLifetime);
        context.Response.Cookies.Append(LoginCookie, token, _sessions.Cookie(LoginLifetime));
        return url;
    }

    /// <inheritdoc/>
    public async Task<string> FinishAsync(HttpContext context, string provider, CancellationToken cancellationToken)
    {
        var token = context.Request.Cookies[LoginCookie];
        var pending = token is null ? null : _database.GetTemporary<PendingLogin>("login", Database.Hash(token));
        if (token is null || pending is null || pending.Provider != provider)
        {
            throw new SignInFailedException("Sign-in expired or belongs to another provider.");
        }

        var query = context.Request.Query;
        if (!string.IsNullOrEmpty(query["error"]))
        {
            throw new SignInFailedException($"The provider returned {query["error"]}.");
        }

        var code = query["code"].ToString();
        if (provider != "bluesky" && (string.IsNullOrEmpty(code) ||
            !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(query["state"].ToString()), Encoding.UTF8.GetBytes(token))))
        {
            throw new SignInFailedException("Sign-in did not match this browser.");
        }

        var identity = provider switch
        {
            "github" => await GitHubAsync(code, pending, cancellationToken),
            "linkedin" => await LinkedInAsync(code, pending, cancellationToken),
            "mastodon" => await MastodonAsync(code, pending, cancellationToken),
            _ => await BlueskyAsync(context.Request.QueryString.Value ?? "", pending, cancellationToken),
        };

        _database.DeleteTemporary("login", Database.Hash(token));
        context.Response.Cookies.Delete(LoginCookie, _sessions.Cookie(null));
        var user = Upsert(identity);
        if (user.Blocked == 1)
        {
            throw new SignInFailedException("This account cannot participate.");
        }

        if (user.RemoteActor is not null)
        {
            using var connection = _database.Open();
            if (connection.ExecuteScalar<bool>("SELECT EXISTS(SELECT 1 FROM blocked_actors WHERE actor=@RemoteActor)", user))
            {
                throw new SignInFailedException("This account cannot participate.");
            }
        }

        if (identity.MastodonAccessToken is { Length: > 0 } accessToken)
        {
            _database.SetTemporary("mastodon-token", user.Id, accessToken, TimeSpan.FromDays(30));
        }

        if (identity.Provider is "github" or "linkedin" or "bluesky")
        {
            await UpdateAvatarAsync(user.Id, identity.Avatar, cancellationToken);
        }

        _sessions.SignIn(context, user);
        return pending.Thread;
    }

    private async Task<Identity> GitHubAsync(string code, PendingLogin pending, CancellationToken cancellationToken)
    {
        var tokens = await TokenAsync("https://github.com/login/oauth/access_token", _options.GitHub, code, "github", pending.Verifier, cancellationToken);
        var profile = await Client().GetJsonAsync("https://api.github.com/user", AccessToken(tokens), cancellationToken);
        var login = ApString(profile["login"]) ?? throw new SignInFailedException("GitHub returned no login.");
        return new Identity(
            "github",
            profile["id"]?.ToJsonString() ?? throw new SignInFailedException("GitHub returned no account ID."),
            ApString(profile["name"]) is { Length: > 0 } name ? name : login,
            $"https://github.com/{Uri.EscapeDataString(login)}",
            $"github:{login}",
            Avatar: ApString(profile["avatar_url"]));
    }

    private async Task<Identity> LinkedInAsync(string code, PendingLogin pending, CancellationToken cancellationToken)
    {
        var tokens = await TokenAsync("https://www.linkedin.com/oauth/v2/accessToken", _options.LinkedIn, code, "linkedin", null, cancellationToken);
        var idToken = ApString(tokens["id_token"]) ?? throw new SignInFailedException("LinkedIn did not return an identity token.");
        var validation = await ValidateLinkedInTokenAsync(idToken, refreshKeys: false, cancellationToken);
        if (!validation.IsValid && validation.Exception is SecurityTokenSignatureKeyNotFoundException)
        {
            validation = await ValidateLinkedInTokenAsync(idToken, refreshKeys: true, cancellationToken);
        }

        if (!validation.IsValid)
        {
            throw new SignInFailedException($"LinkedIn identity token is invalid: {validation.Exception?.GetType().Name}.");
        }

        var claims = (JsonWebToken)validation.SecurityToken;
        var nonce = claims.TryGetPayloadValue<string>("nonce", out var value) ? value : null;
        // Earlier in-flight logins requested a nonce and must still validate it.
        if ((pending.Nonce is null && nonce is not null) ||
            (pending.Nonce is not null && (nonce is null ||
                !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(nonce), Encoding.UTF8.GetBytes(pending.Nonce)))))
        {
            throw new SignInFailedException("LinkedIn identity token nonce does not match.");
        }

        var profile = await Client().GetJsonAsync("https://api.linkedin.com/v2/userinfo", AccessToken(tokens), cancellationToken);
        if (ApString(profile["sub"]) != claims.Subject)
        {
            throw new SignInFailedException("LinkedIn profile does not match the identity token.");
        }

        return new Identity("linkedin", claims.Subject, ApString(profile["name"]) ?? "LinkedIn reader", null,
            $"linkedin:{claims.Subject}", Avatar: ApString(profile["picture"]));
    }

    private async Task<Identity> MastodonAsync(string code, PendingLogin pending, CancellationToken cancellationToken)
    {
        var server = pending.Server ?? throw new SignInFailedException("Mastodon server is missing.");
        var app = _database.GetTemporary<MastodonApp>(MastodonAppKind, server)
            ?? throw new SignInFailedException("Mastodon registration expired.");
        var tokens = await TokenAsync($"{server}/oauth/token", new ClientCredentials { ClientId = app.ClientId, ClientSecret = app.ClientSecret },
            code, "mastodon", pending.Verifier, cancellationToken);
        var profile = await Client().GetJsonAsync($"{server}/api/v1/accounts/verify_credentials", AccessToken(tokens), cancellationToken);
        var id = ApString(profile["id"]) ?? throw new SignInFailedException("Mastodon returned no account ID.");
        var name = ApString(profile["display_name"]) is { Length: > 0 } display ? display : ApString(profile["username"]) ?? "Mastodon reader";
        var username = ApString(profile["username"]) ?? throw new SignInFailedException("Mastodon returned no username.");
        var profileUrl = PublicHttp.RequireHttps(ApString(profile["url"])).AbsoluteUri;
        var actor = ApString(profile["uri"]);
        if (actor is null)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, profileUrl);
            request.Headers.Accept.ParseAdd("application/activity+json");
            using var response = await Client().SendPublicAsync(request, cancellationToken);
            var document = await PublicHttp.ReadJsonAsync(response, cancellationToken);
            actor = ApString(document["id"]) ?? throw new SignInFailedException("Mastodon returned no ActivityPub account ID.");
        }

        return new Identity(
            $"mastodon:{server}",
            id,
            name,
            profileUrl,
            $"{username}@{new Uri(server).Host}",
            AccessToken(tokens),
            PublicHttp.RequireHttps(actor).AbsoluteUri);
    }

    private async Task<Identity> BlueskyAsync(string callbackData, PendingLogin pending, CancellationToken cancellationToken)
    {
        var state = OAuthLoginState.FromJson(pending.BlueskyState ?? throw new SignInFailedException("Bluesky state is missing."))
            ?? throw new SignInFailedException("Bluesky state is invalid.");
        using var agent = BlueskyAgent();
        if (!await agent.ProcessOAuth2LoginResponse(agent.CreateOAuthClient(state), callbackData, cancellationToken) || agent.Did is null)
        {
            throw new SignInFailedException("Bluesky did not authorize the sign-in.");
        }

        var did = agent.Did.ToString();
        try
        {
            await agent.Logout(cancellationToken);
        }
        catch (Exception exception) when (exception is HttpRequestException or OAuthException)
        {
            _logger.LogWarning("Could not revoke the Bluesky session: {Reason}", exception.Message);
        }

        var profile = await Client().GetJsonAsync(
            $"https://public.api.bsky.app/xrpc/app.bsky.actor.getProfile?actor={Uri.EscapeDataString(did)}", null, cancellationToken);
        var name = ApString(profile["displayName"]) is { Length: > 0 } display ? display : ApString(profile["handle"]) ?? did;
        return new Identity("bluesky", did, name, $"https://bsky.app/profile/{did}",
            $"bluesky:{ApString(profile["handle"]) ?? did}", Avatar: ApString(profile["avatar"]));
    }

    private async Task UpdateAvatarAsync(string userId, string? url, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            using var connection = _database.Open();
            connection.Execute("DELETE FROM avatars WHERE owner=@userId", new { userId });
            return;
        }

        try
        {
            var uri = PublicHttp.RequireHttps(url);
            for (var redirects = 0; redirects <= 3; redirects++)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, uri);
                using var response = await Client().SendPublicAsync(request, cancellationToken);
                if ((int)response.StatusCode is >= 300 and < 400 && response.Headers.Location is { } location)
                {
                    if (redirects == 3)
                    {
                        throw new HttpRequestException("The profile image redirected too many times.");
                    }

                    uri = PublicHttp.RequireHttps(new Uri(uri, location).AbsoluteUri);
                    continue;
                }

                response.EnsureSuccessStatusCode();
                var mediaType = response.Content.Headers.ContentType?.MediaType?.ToLowerInvariant();
                if (mediaType is not ("image/jpeg" or "image/png" or "image/gif" or "image/webp"))
                {
                    throw new HttpRequestException("The profile image has an unsupported media type.");
                }

                var image = await PublicHttp.ReadBoundedAsync(response.Content, PublicHttp.MaxResponseBytes, cancellationToken);
                if (image.Length == 0)
                {
                    throw new HttpRequestException("The profile image is empty.");
                }

                var digest = Convert.ToHexStringLower(SHA256.HashData(image));
                using var connection = _database.Open();
                connection.Execute("""
                    INSERT INTO avatars(owner, media_type, image, digest) VALUES (@userId, @mediaType, @image, @digest)
                    ON CONFLICT(owner) DO UPDATE SET media_type=excluded.media_type, image=excluded.image, digest=excluded.digest
                    """, new { userId, mediaType, image, digest });
                return;
            }
        }
        catch (Exception exception) when (exception is HttpRequestException or ArgumentException or IOException)
        {
            _logger.LogWarning("Could not import profile image for reader {UserId}: {ErrorType}", userId, exception.GetType().Name);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning("Profile image import timed out for reader {UserId}", userId);
        }
    }

    private async Task<MastodonApp> MastodonAppAsync(string server, CancellationToken cancellationToken)
    {
        if (_database.GetTemporary<MastodonApp>(MastodonAppKind, server) is { } cached)
        {
            return cached;
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, $"{server}/api/v1/apps")
        {
            Content = JsonContent.Create(new JsonObject
            {
                ["client_name"] = ClientName,
                ["redirect_uris"] = Callback("mastodon"),
                ["scopes"] = "read:accounts read:search write:statuses write:favourites",
                ["website"] = _options.BlogOrigin,
            }),
        };
        using var response = await Client().SendPublicAsync(request, cancellationToken);
        var registration = await PublicHttp.ReadJsonAsync(response, cancellationToken);
        var app = new MastodonApp(
            ApString(registration["client_id"]) ?? throw new InvalidOperationException("This server did not register a sign-in application."),
            ApString(registration["client_secret"]) ?? throw new InvalidOperationException("This server did not register a sign-in application."));
        _database.SetTemporary(MastodonAppKind, server, app, TimeSpan.FromDays(30));
        return app;
    }

    private async Task<JsonObject> TokenAsync(
        string endpoint,
        ClientCredentials credentials,
        string code,
        string provider,
        string? verifier,
        CancellationToken cancellationToken)
    {
        Dictionary<string, string> form = new()
        {
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["redirect_uri"] = Callback(provider),
            ["client_id"] = credentials.ClientId!,
            ["client_secret"] = credentials.ClientSecret!,
        };
        if (verifier is not null)
        {
            form["code_verifier"] = verifier;
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = new FormUrlEncodedContent(form) };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        using var response = await Client().SendPublicAsync(request, cancellationToken);
        var tokens = await PublicHttp.ReadJsonAsync(response, cancellationToken);
        if (ApString(tokens["error"]) is { } error)
        {
            throw new SignInFailedException($"Token request failed: {error}.");
        }

        return tokens;
    }

    private async Task<TokenValidationResult> ValidateLinkedInTokenAsync(string idToken, bool refreshKeys, CancellationToken cancellationToken)
    {
        if (refreshKeys || _linkedInKeys is null || _database.Time.GetUtcNow() - _linkedInKeysFetched > TimeSpan.FromHours(12))
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "https://www.linkedin.com/oauth/openid/jwks");
            using var response = await Client().SendPublicAsync(request, cancellationToken);
            _linkedInKeys = new JsonWebKeySet((await PublicHttp.ReadJsonAsync(response, cancellationToken)).ToJsonString());
            _linkedInKeysFetched = _database.Time.GetUtcNow();
        }

        return await new JsonWebTokenHandler().ValidateTokenAsync(idToken, new TokenValidationParameters
        {
            ValidIssuer = LinkedInIssuer,
            ValidAudience = _options.LinkedIn.ClientId,
            IssuerSigningKeys = _linkedInKeys.GetSigningKeys(),
            ValidAlgorithms = [SecurityAlgorithms.RsaSha256],
            ValidateLifetime = true,
            RequireSignedTokens = true,
            RequireExpirationTime = true,
        });
    }

    private UserRow Upsert(Identity identity) => _database.Transaction((connection, transaction) =>
    {
        connection.Execute("""
            INSERT INTO users (id, provider, subject, name, profile, handle, remoteactor) VALUES (@id, @Provider, @Subject, @name, @Profile, @Handle, @RemoteActor)
            ON CONFLICT(provider, subject) DO UPDATE SET name=excluded.name, profile=excluded.profile, handle=excluded.handle, remoteactor=excluded.remoteactor
            """,
            new
            {
                id = Guid.NewGuid().ToString(),
                identity.Provider,
                identity.Subject,
                name = identity.Name.Length > 120 ? identity.Name[..120] : identity.Name,
                identity.Profile,
                identity.Handle,
                identity.RemoteActor,
            }, transaction);
        var user = connection.QuerySingle<UserRow>("SELECT * FROM users WHERE provider=@Provider AND subject=@Subject", identity, transaction);
        return user with { Username = Database.AssignUsername(connection, transaction, user) };
    });

    private string AuthorizeUrl(string endpoint, string clientId, string provider, string scope, string state, string? verifier)
    {
        var url = $"{endpoint}?response_type=code&client_id={Uri.EscapeDataString(clientId)}" +
            $"&redirect_uri={Uri.EscapeDataString(Callback(provider))}&scope={Uri.EscapeDataString(scope)}&state={Uri.EscapeDataString(state)}";
        if (verifier is null)
        {
            return url;
        }

        var challenge = Convert.ToBase64String(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return $"{url}&code_challenge={challenge}&code_challenge_method=S256";
    }

    private BlueskyAgent BlueskyAgent() => new(_http, new BlueskyAgentOptions
    {
        OAuthOptions = new OAuthOptions
        {
            ClientId = BlueskyClientId,
            ReturnUri = new Uri(Callback("bluesky")),
            Scopes = ["atproto"],
        },
    });

    private string Callback(string provider) => $"{_options.Origin}/auth/{provider}/callback";

    private HttpClient Client() => _http.CreateClient(PublicHttp.ClientName);

    private static string AccessToken(JsonObject tokens) =>
        ApString(tokens["access_token"]) ?? throw new SignInFailedException("The provider returned no access token.");

    private static string? ApString(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    [GeneratedRegex("^[a-zA-Z0-9.-]+\\.[a-zA-Z]{2,}$")]
    private static partial Regex BlueskyHandle();

    private sealed record PendingLogin(string Provider, string Thread, string Verifier, string? Nonce, string? Server, string? BlueskyState);

    private sealed record MastodonApp(string ClientId, string ClientSecret);

    private sealed record Identity(
        string Provider,
        string Subject,
        string Name,
        string? Profile,
        string Handle,
        string? MastodonAccessToken = null,
        string? RemoteActor = null,
        string? Avatar = null);
}
