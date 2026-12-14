using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Petrio.Data;
using Petrio.Network;
using Petrio.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace Petrio.Tests;

/// <summary>Runs the real application against a temporary database with fake outbound HTTP.</summary>
public sealed class TestApp : WebApplicationFactory<Program>
{
    public const string Origin = "https://comments.example";
    public const string Blog = "https://blog.example";
    public const string PostId = "0123456789abcdef0123456789abcdef";
    public const string PostUrl = "https://blog.example/2026/12/test/";

    private readonly string _folder = Path.Combine(Path.GetTempPath(), $"Petrio-tests-{Guid.NewGuid():N}");
    private readonly Dictionary<string, string?> _settings;

    public TestApp(bool moderated = false, Dictionary<string, string?>? settings = null)
    {
        Directory.CreateDirectory(_folder);
        File.WriteAllText(Path.Combine(_folder, "posts.json"), JsonSerializer.Serialize(new[]
        {
            new
            {
                id = PostId,
                url = PostUrl,
                title = "Test article",
                published = "2026-12-01T00:00:00Z",
                legacy = $"{Blog}/socialweb/notes/{PostId}",
                summary = "A short summary.",
                cover = $"{Blog}/img/cover.png",
                tags = new[] { new { name = "Side Projects", url = $"{Blog}/tags/side-projects/" } },
            },
        }));
        _settings = new()
        {
            ["Petrio:Origin"] = Origin,
            ["Petrio:BlogOrigin"] = Blog,
            ["Petrio:Database"] = DatabasePath,
            ["Petrio:JournalMode"] = "DELETE",
            ["Petrio:PostManifest"] = Path.Combine(_folder, "posts.json"),
            ["Petrio:Moderated"] = moderated.ToString(),
            ["Petrio:RunWorker"] = "false",
        };
        Remote.OnJson(HttpMethod.Get, $"{Blog}/@blog", (_, _) => new JsonObject
        {
            ["id"] = $"{Blog}/@blog",
            ["inbox"] = "https://blog.example/inbox",
        });
        Remote.On(HttpMethod.Post, "https://blog.example/inbox", (_, _) => new HttpResponseMessage(HttpStatusCode.Accepted));
        foreach (var (key, value) in settings ?? [])
        {
            _settings[key] = value;
        }
    }

    public string DatabasePath => Path.Combine(_folder, "discussion.sqlite");

    public string ManifestJson => File.ReadAllText(Path.Combine(_folder, "posts.json"));

    public FakeHttp Remote { get; } = new();

    public Database Database => Services.GetRequiredService<Database>();

    public T Get<T>() where T : notnull => Services.GetRequiredService<T>();

    public Client Browser() => new(CreateClient(new WebApplicationFactoryClientOptions
    {
        BaseAddress = new Uri("https://localhost"),
        AllowAutoRedirect = false,
        HandleCookies = false,
    }), this);

    public long Count(string sql)
    {
        using var connection = Database.Open();
        return Dapper.SqlMapper.ExecuteScalar<long>(connection, sql);
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        foreach (var (key, value) in _settings)
        {
            builder.UseSetting(key, value);
        }

        builder.UseEnvironment("Testing");
        builder.ConfigureTestServices(services =>
        {
            services.AddHttpClient(PublicHttp.ClientName).ConfigurePrimaryHttpMessageHandler(() => Remote);
            services.AddHttpClient(idunno.AtProto.HttpClientOptions.AtProtoHttpClient).ConfigurePrimaryHttpMessageHandler(() => Remote);
        });
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_folder, recursive: true);
        }
        catch (IOException)
        {
            // A lingering handle on Windows only leaks a temporary folder.
        }
    }

    /// <summary>An HTTP client that keeps the discussion cookies and CSRF token explicitly.</summary>
    public sealed class Client(HttpClient http, TestApp app)
    {
        public HttpClient Http { get; } = http;

        public Dictionary<string, string> Cookies { get; } = [];

        public string? Csrf { get; set; }

        public UserRow SignIn(
            string subject = "123",
            string? handle = null,
            string provider = "github",
            string? profile = null)
        {
            using var connection = app.Database.Open();
            Dapper.SqlMapper.Execute(connection, """
                INSERT INTO users (id, provider, subject, name, profile, handle) VALUES (@id, @provider, @subject, @name, @profile, @handle)
                ON CONFLICT(provider, subject) DO NOTHING
                """, new
            {
                id = Guid.NewGuid().ToString(),
                provider,
                subject,
                name = $"Reader {subject}",
                profile = profile ?? "https://github.com/reader",
                handle,
            });
            var user = Dapper.SqlMapper.QuerySingle<UserRow>(
                connection,
                "SELECT * FROM users WHERE provider=@provider AND subject=@subject",
                new { provider, subject });
            var token = Database.RandomToken();
            Csrf = Database.RandomToken();
            app.Database.SetTemporary("session", Database.Hash(token), new SessionState(user.Id, Csrf), TimeSpan.FromHours(1));
            Cookies[SessionService.CookieName] = token;
            return user;
        }

        public async Task GuestAsync()
        {
            Cookies.Clear();
            await RefreshAsync();
        }

        public async Task RefreshAsync()
        {
            var session = await GetJsonAsync("/api/session");
            Csrf = session["csrf"]!.GetValue<string>();
        }

        public async Task<HttpResponseMessage> SendAsync(
            HttpMethod method,
            string path,
            object? body = null,
            string? origin = Origin,
            string? csrf = null)
        {
            using var request = new HttpRequestMessage(method, path);
            if (Cookies.Count > 0)
            {
                request.Headers.Add("Cookie", string.Join("; ", Cookies.Select(cookie => $"{cookie.Key}={cookie.Value}")));
            }

            if (method != HttpMethod.Get)
            {
                request.Content = JsonContent.Create(body ?? new { });
                if (origin is not null)
                {
                    request.Headers.Add("Origin", origin);
                }

                request.Headers.Add("X-CSRF-Token", csrf ?? Csrf ?? "");
            }

            var response = await Http.SendAsync(request);
            if (response.Headers.TryGetValues("Set-Cookie", out var values))
            {
                foreach (var cookie in values)
                {
                    var pair = cookie.Split(';')[0].Split('=', 2);
                    if (pair[1].Length == 0 || cookie.Contains("expires=Thu, 01 Jan 1970", StringComparison.OrdinalIgnoreCase))
                    {
                        Cookies.Remove(pair[0]);
                    }
                    else
                    {
                        Cookies[pair[0]] = pair[1];
                    }
                }
            }

            return response;
        }

        public Task<HttpResponseMessage> PostAsync(string path, object? body = null) => SendAsync(HttpMethod.Post, path, body);

        public async Task<JsonObject> GetJsonAsync(string path)
        {
            var response = await SendAsync(HttpMethod.Get, path);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return (await response.Content.ReadFromJsonAsync<JsonObject>())!;
        }
    }
}

/// <summary>Answers outbound requests from registered routes and records them.</summary>
public sealed class FakeHttp : HttpMessageHandler
{
    private readonly List<(HttpMethod Method, string Url, Func<HttpRequestMessage, string?, HttpResponseMessage> Respond)> _routes = [];

    public List<(HttpRequestMessage Request, string? Body)> Requests { get; } = [];

    public void On(HttpMethod method, string url, Func<HttpRequestMessage, string?, HttpResponseMessage> respond) =>
        _routes.Add((method, url, respond));

    public void OnJson(HttpMethod method, string url, Func<HttpRequestMessage, string?, object> respond) =>
        On(method, url, (request, body) => Json(respond(request, body)));

    public static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(value is JsonNode node ? node.ToJsonString() : JsonSerializer.Serialize(value), System.Text.Encoding.UTF8, "application/json"),
    };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        Requests.Add((request, body));
        var url = request.RequestUri!.GetLeftPart(UriPartial.Path);
        var route = _routes.LastOrDefault(route => route.Method == request.Method && route.Url == url);
        return route.Respond is null ? new HttpResponseMessage(HttpStatusCode.NotFound) : route.Respond(request, body);
    }
}
