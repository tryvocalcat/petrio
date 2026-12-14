using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Dapper;
using Microsoft.Data.Sqlite;
using Petrio.Data;

namespace Petrio.Tests;

public sealed class AdminTests : IDisposable
{
    private const string AdminHandle = "mapache@hachyderm.io";
    private readonly TestApp _app = new(moderated: true, settings: new() { ["Petrio:Admins:0"] = AdminHandle });

    public void Dispose() => _app.Dispose();

    private async Task<string> PendingCommentAsync(string subject = "reader")
    {
        var reader = _app.Browser();
        reader.SignIn(subject);
        var response = await reader.PostAsync($"/api/thread/{TestApp.PostId}/comments",
            new { content = "Needs review", @public = true, request = Guid.NewGuid().ToString() });
        return (await response.Content.ReadFromJsonAsync<JsonObject>())!["id"]!.GetValue<string>();
    }

    [Fact]
    public async Task GivenDatabaseControls_WhenRequested_RequireAdminAndValidCsrf()
    {
        var guest = _app.Browser();
        await guest.GuestAsync();
        var reader = _app.Browser();
        reader.SignIn("reader", "reader@example.com");
        var admin = _app.Browser();
        admin.SignIn("maho", AdminHandle);

        Assert.Equal(HttpStatusCode.Unauthorized, (await guest.SendAsync(HttpMethod.Get, "/api/admin/database")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await guest.PostAsync("/api/admin/database/backup")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await reader.SendAsync(HttpMethod.Get, "/api/admin/database")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await reader.PostAsync("/api/admin/database/backup")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await admin.SendAsync(HttpMethod.Post, "/api/admin/database/backup", csrf: "invalid")).StatusCode);
    }

    [Theory]
    [InlineData("DELETE")]
    [InlineData("WAL")]
    public async Task GivenAdmin_WhenDownloadingDatabase_ReturnsConsistentSnapshot(string journalMode)
    {
        using var app = new TestApp(settings: new()
        {
            ["Petrio:Admins:0"] = AdminHandle,
            ["Petrio:JournalMode"] = journalMode,
        });
        var admin = app.Browser();
        admin.SignIn("maho", AdminHandle);
        using var connection = app.Database.Open();
        connection.Execute("""
            INSERT INTO comments (id, thread, actor, name, content, published, status)
            VALUES ('backup-test', @thread, 'https://remote.example/u', 'Reader', 'Snapshot data', '2020', 'visible')
            """, new { thread = TestApp.PostId });

        var stats = await admin.SendAsync(HttpMethod.Get, "/api/admin/database");
        var size = await stats.Content.ReadFromJsonAsync<JsonObject>();
        var backup = await admin.PostAsync("/api/admin/database/backup");
        Assert.Equal(HttpStatusCode.OK, stats.StatusCode);
        Assert.Equal(new FileInfo(app.DatabasePath).Length, size!["sizeBytes"]!.GetValue<long>());
        Assert.Contains("no-store", stats.Headers.CacheControl!.ToString());
        Assert.Equal(HttpStatusCode.OK, backup.StatusCode);
        Assert.Equal("application/vnd.sqlite3", backup.Content.Headers.ContentType!.MediaType);
        Assert.Contains("petrio-backup.sqlite", backup.Content.Headers.ContentDisposition!.ToString());
        Assert.Contains("no-store", backup.Headers.CacheControl!.ToString());

        var path = Path.Combine(Path.GetTempPath(), $"petrio-test-backup-{Guid.NewGuid():N}.sqlite");
        try
        {
            await File.WriteAllBytesAsync(path, await backup.Content.ReadAsByteArrayAsync());
            using var snapshot = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
            snapshot.Open();
            Assert.Equal("ok", snapshot.ExecuteScalar<string>("PRAGMA integrity_check"));
            Assert.Equal("Snapshot data", snapshot.ExecuteScalar<string>("SELECT content FROM comments WHERE id='backup-test'"));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task GivenNonAdmin_WhenUsingDashboardApi_IsRejected()
    {
        var id = await PendingCommentAsync();
        var anonymous = _app.Browser();
        var reader = _app.Browser();
        reader.SignIn("someone", "someone@hachyderm.io");

        var unauthenticated = await anonymous.SendAsync(HttpMethod.Get, "/api/admin/comments");
        var forbidden = await reader.SendAsync(HttpMethod.Get, "/api/admin/comments");
        var approve = await reader.PostAsync($"/api/admin/comments/{id}/approve");
        var session = await reader.GetJsonAsync("/api/session");

        Assert.Equal(HttpStatusCode.Unauthorized, unauthenticated.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, approve.StatusCode);
        Assert.False(session["admin"]!.GetValue<bool>());
        Assert.Equal(1, _app.Count("SELECT COUNT(*) FROM comments WHERE status='pending'"));
    }

    [Fact]
    public async Task GivenAdmin_WhenApproving_PublishesCommentAndQueuesFederation()
    {
        var id = await PendingCommentAsync();
        var admin = _app.Browser();
        admin.SignIn("maho", AdminHandle);

        var session = await admin.GetJsonAsync("/api/session");
        var pending = await admin.GetJsonAsync("/api/admin/comments?status=pending");
        var approve = await admin.PostAsync($"/api/admin/comments/{id}/approve");
        var again = await admin.PostAsync($"/api/admin/comments/{id}/approve");
        var summary = await admin.GetJsonAsync("/api/admin/summary");

        Assert.True(session["admin"]!.GetValue<bool>());
        Assert.Equal("Test article", pending["comments"]![0]!["threadTitle"]!.GetValue<string>());
        Assert.Equal("GitHub", pending["comments"]![0]!["via"]!.GetValue<string>());
        Assert.Null(pending["comments"]![0]!["source"]);
        Assert.Equal(HttpStatusCode.NoContent, approve.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
        Assert.Equal(0, summary["pending"]!.GetValue<long>());
        Assert.Equal(1, summary["published"]!.GetValue<long>());
        Assert.Equal(2, _app.Count("SELECT COUNT(*) FROM jobs"));
        var published = await admin.GetJsonAsync("/api/admin/comments?status=visible");
        Assert.Equal($"{TestApp.Origin}/ap/notes/{id}", published["comments"]![0]!["source"]!.GetValue<string>());
    }

    [Fact]
    public async Task GivenRemoteReply_WhenListedForModeration_ExposesOriginalAddress()
    {
        var admin = _app.Browser();
        admin.SignIn("maho", AdminHandle);
        using (var connection = _app.Database.Open())
        {
            connection.Execute("""
                INSERT INTO comments (id, thread, actor, name, content, published, status, remote)
                VALUES ('remote', @thread, 'https://remote.example/actor', 'Reader', 'Hello', '2026-12-01T00:00:00Z', 'pending', 'https://remote.example/notes/1')
                """, new { thread = TestApp.PostId });
        }

        var pending = await admin.GetJsonAsync("/api/admin/comments?status=pending");

        Assert.Equal("https://remote.example/notes/1", pending["comments"]![0]!["source"]!.GetValue<string>());
    }

    [Fact]
    public async Task GivenManualSync_WhenAdminChecksPost_RespectsCooldownAndKeepsCountsPublicOnly()
    {
        await PendingCommentAsync();
        var admin = _app.Browser();
        admin.SignIn("maho", AdminHandle);
        _app.Remote.OnJson(HttpMethod.Get, $"{TestApp.Blog}/socialweb/replies/{TestApp.PostId}",
            (_, _) => new JsonObject { ["items"] = new JsonArray() });

        var response = await admin.PostAsync($"/api/admin/posts/{TestApp.PostId}/sync");
        var first = await response.Content.ReadFromJsonAsync<JsonObject>();
        var again = await admin.PostAsync($"/api/admin/posts/{TestApp.PostId}/sync");
        var second = await again.Content.ReadFromJsonAsync<JsonObject>();
        var catalogResponse = await admin.SendAsync(HttpMethod.Get, "/api/posts");
        var posts = await catalogResponse.Content.ReadFromJsonAsync<JsonArray>();

        Assert.True(first!["checked"]!.GetValue<bool>());
        Assert.False(second!["checked"]!.GetValue<bool>());
        Assert.Equal(0, posts![0]!["comments"]!.GetValue<long>());
        Assert.NotNull(posts[0]!["checked"]);
        Assert.Single(_app.Remote.Requests, r => r.Request.RequestUri!.AbsolutePath.Contains("/socialweb/replies/"));
    }

    [Fact]
    public async Task GivenNonAdmin_WhenRequestingSyncOrCatalogRefresh_IsRejected()
    {
        var reader = _app.Browser();
        reader.SignIn("someone", "someone@hachyderm.io");

        var sync = await reader.PostAsync($"/api/admin/posts/{TestApp.PostId}/sync");
        var refresh = await reader.PostAsync("/api/admin/posts/refresh");

        Assert.Equal(HttpStatusCode.Forbidden, sync.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, refresh.StatusCode);
    }

    [Fact]
    public async Task GivenFailedReplyCheck_WhenAdminSyncs_ReportsFailureWithoutMarkingSuccess()
    {
        var admin = _app.Browser();
        admin.SignIn("maho", AdminHandle);
        _app.Remote.On(HttpMethod.Get, $"{TestApp.Blog}/socialweb/replies/{TestApp.PostId}",
            (_, _) => new HttpResponseMessage(HttpStatusCode.InternalServerError));

        var sync = await admin.PostAsync($"/api/admin/posts/{TestApp.PostId}/sync");
        var catalogResponse = await admin.SendAsync(HttpMethod.Get, "/api/posts");
        var posts = await catalogResponse.Content.ReadFromJsonAsync<JsonArray>();

        Assert.Equal(HttpStatusCode.BadGateway, sync.StatusCode);
        Assert.Null(posts![0]!["checked"]);
    }

    [Fact]
    public async Task GivenAdmin_WhenBlockingAndUnblocking_RemovesCommentsAndRestoresParticipation()
    {
        var id = await PendingCommentAsync("troll");
        var admin = _app.Browser();
        admin.SignIn("maho", AdminHandle);
        var target = await PendingCommentAsync("other");
        await admin.PostAsync($"/api/admin/comments/{target}/approve");
        var troll = _app.Browser();
        troll.SignIn("troll");
        await troll.PostAsync($"/api/comments/{target}/like", new { liked = true });
        Assert.Equal(1, _app.Count("SELECT COUNT(*) FROM comment_likes"));

        var block = await admin.PostAsync($"/api/admin/comments/{id}/block");
        var blocked = await admin.SendAsync(HttpMethod.Get, "/api/admin/blocked");
        var authors = (await blocked.Content.ReadFromJsonAsync<JsonArray>())!;
        var actor = authors[0]!["actor"]!.GetValue<string>();
        var unblock = await admin.SendAsync(HttpMethod.Delete, $"/api/admin/blocked?actor={Uri.EscapeDataString(actor)}");

        Assert.Equal(HttpStatusCode.NoContent, block.StatusCode);
        Assert.Equal("Reader troll", authors[0]!["name"]!.GetValue<string>());
        Assert.Equal(HttpStatusCode.NoContent, unblock.StatusCode);
        Assert.Equal(0, _app.Count("SELECT COUNT(*) FROM blocked_actors"));
        Assert.Equal(0, _app.Count("SELECT COUNT(*) FROM users WHERE blocked=1"));
        Assert.Equal(1, _app.Count("SELECT COUNT(*) FROM comments WHERE status='deleted'"));
        Assert.Equal(0, _app.Count("SELECT COUNT(*) FROM comment_likes"));
    }

    [Fact]
    public async Task GivenAdminDestination_WhenStartingSignIn_DoesNotRequireAnArticle()
    {
        var browser = _app.Browser();
        await browser.GuestAsync();

        var response = await browser.PostAsync("/auth/github/start", new { admin = true });
        var missingArticle = await browser.PostAsync("/auth/mastodon/start", new { hint = "mastodon.example" });

        // GitHub isn't configured in this test app, which proves the request got past destination validation.
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("not enabled", await response.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.NotFound, missingArticle.StatusCode);
    }

    [Fact]
    public void GivenVersionSevenDatabase_WhenOpened_PreservesExistingThreadAndComment()
    {
        var path = Path.Combine(Path.GetTempPath(), $"petrio-v7-{Guid.NewGuid():N}.sqlite");
        try
        {
            var oldDatabase = new Database(path, "DELETE", TimeProvider.System);
            using (var connection = oldDatabase.Open())
            {
                connection.Execute("""
                    DROP TABLE thread_aliases;
                    ALTER TABLE threads DROP COLUMN kind;
                    ALTER TABLE threads DROP COLUMN rootactor;
                    ALTER TABLE threads DROP COLUMN roottext;
                    INSERT INTO threads (id, url, title, published, legacy) VALUES ('t', 'https://blog.example/post', 'Post', '2020', 'https://blog.example/note');
                    INSERT INTO comments (id, thread, actor, name, content, published, status)
                        VALUES ('c', 't', 'https://remote.example/u', 'Reader', 'Existing comment', '2020', 'visible');
                    PRAGMA user_version=7;
                    """);
            }

            var migrated = new Database(path, "DELETE", TimeProvider.System);
            using var check = migrated.Open();
            Assert.Equal(8, check.ExecuteScalar<long>("PRAGMA user_version"));
            Assert.Equal("blog", check.ExecuteScalar<string>("SELECT kind FROM threads WHERE id='t'"));
            Assert.Equal("Existing comment", check.ExecuteScalar<string>("SELECT content FROM comments WHERE id='c'"));
            Assert.Equal(0, check.ExecuteScalar<long>("SELECT COUNT(*) FROM thread_aliases"));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(path);
        }
    }

    [Fact]
    public void GivenVersionOneDatabase_WhenOpened_AddsNewColumnsAndKeepsData()
    {
        var path = Path.Combine(Path.GetTempPath(), $"petrio-v1-{Guid.NewGuid():N}.sqlite");
        try
        {
            using (var connection = new SqliteConnection($"Data Source={path};Pooling=False"))
            {
                connection.Open();
                connection.Execute("""
                    CREATE TABLE users (id TEXT PRIMARY KEY, provider TEXT NOT NULL, subject TEXT NOT NULL, name TEXT NOT NULL,
                      profile TEXT, blocked INTEGER NOT NULL DEFAULT 0, UNIQUE(provider, subject));
                    CREATE TABLE threads (id TEXT PRIMARY KEY, url TEXT NOT NULL UNIQUE, title TEXT NOT NULL,
                      published TEXT NOT NULL, legacy TEXT NOT NULL UNIQUE);
                    INSERT INTO users (id, provider, subject, name) VALUES ('u1', 'github', '1', 'Existing reader');
                    INSERT INTO users (id, provider, subject, name, profile) VALUES ('u2', 'github', '2', 'Another reader', 'https://github.com/1');
                    PRAGMA user_version=1;
                    """);
            }

            var database = new Database(path, "DELETE", TimeProvider.System);

            using var check = database.Open();
            Assert.Equal(8, check.ExecuteScalar<long>("PRAGMA user_version"));
            Assert.Equal("1_githubcom", check.ExecuteScalar<string>("SELECT username FROM users WHERE id='u1'"));
            Assert.Equal("1_githubcom_2", check.ExecuteScalar<string>("SELECT username FROM users WHERE id='u2'"));
            Assert.Equal("Existing reader", check.ExecuteScalar<string>("SELECT name FROM users WHERE id='u1' AND handle IS NULL"));
            Assert.Equal(0, check.ExecuteScalar<long>("SELECT COUNT(summary) + COUNT(cover) + COUNT(tags) FROM threads"));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(path);
        }
    }

    [Fact]
    public void GivenVersionTwoDatabase_WhenOpened_PreservesPublishedDataAndQueues()
    {
        var path = Path.Combine(Path.GetTempPath(), $"petrio-v2-{Guid.NewGuid():N}.sqlite");
        try
        {
            var oldDatabase = new Database(path, "DELETE", TimeProvider.System);
            using (var connection = oldDatabase.Open())
            {
                connection.Execute("""
                    DROP TABLE thread_aliases;
                    ALTER TABLE threads DROP COLUMN kind;
                    ALTER TABLE threads DROP COLUMN rootactor;
                    ALTER TABLE threads DROP COLUMN roottext;
                    DROP TABLE comment_likes;
                    DROP TABLE avatars;
                    DROP INDEX comments_parent;
                    ALTER TABLE comments DROP COLUMN parentid;
                    DROP INDEX users_username;
                    ALTER TABLE users DROP COLUMN username;
                    ALTER TABLE users DROP COLUMN remoteactor;
                    ALTER TABLE comments DROP COLUMN replyto;
                    ALTER TABLE comments DROP COLUMN remoteid;
                    ALTER TABLE likes DROP COLUMN target;
                    ALTER TABLE threads DROP COLUMN replies_checked;
                    INSERT INTO users (id, provider, subject, name) VALUES ('u', 'github', '1', 'Reader');
                    INSERT INTO threads (id, url, title, published, legacy) VALUES ('t', 'https://blog.example/post', 'Post', '2020', 'https://blog.example/note');
                    INSERT INTO comments (id, thread, owner, actor, name, content, published, status)
                        VALUES ('c', 't', 'u', 'https://local.example/u', 'Reader', 'Existing comment', '2020', 'visible');
                    INSERT INTO likes (thread, actor, activity) VALUES ('t', 'https://local.example/u', 'https://local.example/like');
                    INSERT INTO jobs (kind, object) VALUES ('publish', 'c');
                    INSERT INTO deliveries (activity, signer, inbox, body, created)
                        VALUES ('activity', 'signer', 'https://remote.example/inbox', '{}', 1);
                    PRAGMA user_version=2;
                    """);
            }

            var migrated = new Database(path, "DELETE", TimeProvider.System);
            using var check = migrated.Open();
            Assert.Equal(8, check.ExecuteScalar<long>("PRAGMA user_version"));
            Assert.Equal("Existing comment", check.ExecuteScalar<string>("SELECT content FROM comments WHERE id='c' AND replyto IS NULL"));
            Assert.Equal(1, check.ExecuteScalar<long>("SELECT COUNT(*) FROM likes WHERE target IS NULL"));
            Assert.Equal(1, check.ExecuteScalar<long>("SELECT COUNT(*) FROM jobs WHERE object='c'"));
            Assert.Equal(1, check.ExecuteScalar<long>("SELECT COUNT(*) FROM deliveries WHERE activity='activity' AND body='{}'"));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(path);
        }
    }

    [Fact]
    public void GivenVersionFourDatabase_WhenOpened_PreservesSecretsAndAddsMastodonColumns()
    {
        var path = Path.Combine(Path.GetTempPath(), $"petrio-v4-{Guid.NewGuid():N}.sqlite");
        try
        {
            var oldDatabase = new Database(path, "DELETE", TimeProvider.System);
            oldDatabase.SetTemporary("test", "token", "preserved", TimeSpan.FromHours(1));
            using (var connection = oldDatabase.Open())
            {
                connection.Execute("""
                    DROP TABLE thread_aliases;
                    ALTER TABLE threads DROP COLUMN kind;
                    ALTER TABLE threads DROP COLUMN rootactor;
                    ALTER TABLE threads DROP COLUMN roottext;
                    DROP TABLE comment_likes;
                    DROP TABLE avatars;
                    DROP INDEX comments_parent;
                    ALTER TABLE comments DROP COLUMN parentid;
                    ALTER TABLE comments DROP COLUMN remoteid;
                    ALTER TABLE users DROP COLUMN remoteactor;
                    PRAGMA user_version=4;
                    """);
            }

            var migrated = new Database(path, "DELETE", TimeProvider.System);
            using var check = migrated.Open();
            Assert.Equal(8, check.ExecuteScalar<long>("PRAGMA user_version"));
            Assert.Equal("preserved", migrated.GetTemporary<string>("test", "token"));
            Assert.Equal(1, check.ExecuteScalar<long>("SELECT COUNT(*) FROM pragma_table_info('comments') WHERE name='remoteid'"));
            Assert.Equal(1, check.ExecuteScalar<long>("SELECT COUNT(*) FROM pragma_table_info('users') WHERE name='remoteactor'"));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(path);
        }
    }

    [Fact]
    public void GivenVersionFiveDatabase_WhenOpened_PreservesDataAndAddsProfileAndCommentLikes()
    {
        var path = Path.Combine(Path.GetTempPath(), $"petrio-v5-{Guid.NewGuid():N}.sqlite");
        try
        {
            var oldDatabase = new Database(path, "DELETE", TimeProvider.System);
            oldDatabase.SetTemporary("test", "token", "preserved", TimeSpan.FromHours(1));
            using (var connection = oldDatabase.Open())
            {
                connection.Execute("""
                    DROP TABLE thread_aliases;
                    ALTER TABLE threads DROP COLUMN kind;
                    ALTER TABLE threads DROP COLUMN rootactor;
                    ALTER TABLE threads DROP COLUMN roottext;
                    DROP TABLE comment_likes;
                    DROP TABLE avatars;
                    DROP INDEX comments_parent;
                    ALTER TABLE comments DROP COLUMN parentid;
                    INSERT INTO users (id, provider, subject, name) VALUES ('u', 'github', '123', 'Reader');
                    PRAGMA user_version=5;
                    """);
            }

            var migrated = new Database(path, "DELETE", TimeProvider.System);
            using var check = migrated.Open();
            Assert.Equal(8, check.ExecuteScalar<long>("PRAGMA user_version"));
            Assert.Equal("preserved", migrated.GetTemporary<string>("test", "token"));
            Assert.Equal("Reader", check.ExecuteScalar<string>("SELECT name FROM users WHERE id='u'"));
            Assert.Equal(2, check.ExecuteScalar<long>("SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name IN ('avatars', 'comment_likes')"));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(path);
        }
    }
}
