using System.Data;
using System.Security.Cryptography;
using System.Text;
using Dapper;
using Microsoft.Data.Sqlite;

namespace Petrio.Data;

/// <summary>
/// Owns the SQLite database: schema, transactions, encrypted short-lived values and secrets.
/// </summary>
/// <remarks>
/// Every operation opens a pooled connection. Transactions start with <c>BEGIN IMMEDIATE</c>, so
/// writers are serialized and readers never observe half-applied changes.
/// </remarks>
public sealed class Database
{
    private const int SchemaVersion = 8;
    private static readonly JsonSerializerOptions TransientJson = new(JsonSerializerDefaults.Web);
    private readonly string _connectionString;
    private readonly byte[] _encryptionKey;

    /// <summary>Opens or creates the database and applies the schema.</summary>
    /// <param name="path">The database file path.</param>
    /// <param name="journalMode">Either <c>WAL</c> or <c>DELETE</c>.</param>
    /// <param name="timeProvider">The clock used for expiry.</param>
    /// <exception cref="ArgumentException">Thrown when the journal mode is unsupported.</exception>
    public Database(string path, string journalMode, TimeProvider timeProvider)
    {
        if (journalMode is not ("WAL" or "DELETE"))
        {
            throw new ArgumentException("Unsupported SQLite journal mode.", nameof(journalMode));
        }

        Time = timeProvider;
        Path = System.IO.Path.GetFullPath(path);
        var directory = System.IO.Path.GetDirectoryName(Path)!;
        Directory.CreateDirectory(directory);
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = Path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            ForeignKeys = true,
            Pooling = true,
            DefaultTimeout = 30,
        }.ToString();

        using var connection = Open();
        JournalMode = connection.ExecuteScalar<string>($"PRAGMA journal_mode={journalMode}")!.ToUpperInvariant();
        if (JournalMode != journalMode)
        {
            throw new InvalidOperationException($"SQLite refused journal mode {journalMode}; it reported {JournalMode}.");
        }

        connection.Execute(Schema);
        var version = connection.ExecuteScalar<long>("PRAGMA user_version");
        if (version < 2)
        {
            using var migration = connection.BeginTransaction();
            connection.Execute("""
                ALTER TABLE threads ADD COLUMN summary TEXT;
                ALTER TABLE threads ADD COLUMN cover TEXT;
                ALTER TABLE threads ADD COLUMN tags TEXT;
                ALTER TABLE users ADD COLUMN handle TEXT;
                PRAGMA user_version=2;
                """, transaction: migration);
            migration.Commit();
        }

        if (version < 3)
        {
            using var migration = connection.BeginTransaction();
            connection.Execute("""
                ALTER TABLE comments ADD COLUMN replyto TEXT;
                ALTER TABLE likes ADD COLUMN target TEXT;
                ALTER TABLE threads ADD COLUMN replies_checked INTEGER NOT NULL DEFAULT 0;
                PRAGMA user_version=3;
                """, transaction: migration);
            migration.Commit();
        }

        if (version < 4)
        {
            using var migration = connection.BeginTransaction();
            connection.Execute("""
                ALTER TABLE users ADD COLUMN username TEXT COLLATE NOCASE;
                CREATE UNIQUE INDEX users_username ON users(username);
                """, transaction: migration);
            foreach (var user in connection.Query<UserRow>("SELECT * FROM users ORDER BY rowid", transaction: migration))
            {
                AssignUsername(connection, migration, user);
            }
            connection.Execute("PRAGMA user_version=4", transaction: migration);
            migration.Commit();
        }

        if (version < 5)
        {
            using var migration = connection.BeginTransaction();
            connection.Execute("""
                ALTER TABLE comments ADD COLUMN remoteid TEXT;
                ALTER TABLE users ADD COLUMN remoteactor TEXT;
                """, transaction: migration);
            connection.Execute("PRAGMA user_version=5", transaction: migration);
            migration.Commit();
        }

        if (version < 6)
        {
            using var migration = connection.BeginTransaction();
            connection.Execute("""
                CREATE TABLE avatars (
                  owner TEXT PRIMARY KEY REFERENCES users(id), media_type TEXT NOT NULL, image BLOB NOT NULL, digest TEXT NOT NULL
                );
                CREATE TABLE comment_likes (
                  comment TEXT NOT NULL REFERENCES comments(id), actor TEXT NOT NULL,
                  activity TEXT NOT NULL UNIQUE, target TEXT NOT NULL, remoteid TEXT,
                  PRIMARY KEY(comment, actor)
                );
                """, transaction: migration);
            connection.Execute("PRAGMA user_version=6", transaction: migration);
            migration.Commit();
        }
        if (version < 7)
        {
            using var migration = connection.BeginTransaction();
            connection.Execute("""
                ALTER TABLE comments ADD COLUMN parentid TEXT REFERENCES comments(id);
                CREATE INDEX comments_parent ON comments(thread, parentid, published, id);
                """, transaction: migration);
            connection.Execute("PRAGMA user_version=7", transaction: migration);
            migration.Commit();
        }
        if (version < 8)
        {
            using var migration = connection.BeginTransaction();
            connection.Execute("""
                ALTER TABLE threads ADD COLUMN kind TEXT NOT NULL DEFAULT 'blog';
                ALTER TABLE threads ADD COLUMN rootactor TEXT;
                ALTER TABLE threads ADD COLUMN roottext TEXT;
                CREATE TABLE thread_aliases (
                  url TEXT PRIMARY KEY, thread TEXT NOT NULL REFERENCES threads(id)
                );
                CREATE INDEX thread_aliases_thread ON thread_aliases(thread);
                """, transaction: migration);
            connection.Execute($"PRAGMA user_version={SchemaVersion}", transaction: migration);
            migration.Commit();
        }
        connection.Execute(
            "INSERT OR IGNORE INTO secrets VALUES ('encryption', @value)",
            new { value = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)) });
        _encryptionKey = Convert.FromBase64String(
            connection.ExecuteScalar<string>("SELECT value FROM secrets WHERE key='encryption'")!);
        RestrictPermissions(directory, Path);
    }

    /// <summary>Gets the absolute database path.</summary>
    public string Path { get; }

    /// <summary>Gets the journal mode SQLite actually applied.</summary>
    public string JournalMode { get; }

    /// <summary>Gets the clock used for expiry and scheduling.</summary>
    public TimeProvider Time { get; }

    /// <summary>Gets the current time in Unix milliseconds.</summary>
    public long Now => Time.GetUtcNow().ToUnixTimeMilliseconds();

    internal static string AssignUsername(SqliteConnection connection, IDbTransaction transaction, UserRow user)
    {
        if (user.Username is not null)
        {
            return user.Username;
        }

        var host = user.MastodonHost;
        var site = host ?? user.Provider switch
        {
            "github" => "github.com",
            "linkedin" => "linkedin.com",
            "bluesky" => "bsky.app",
            _ => user.Provider,
        };
        var prefix = user.Provider + ":";
        var publicLogin = host is not null ? user.Handle?.Split('@')[0]
            : user.Provider == "linkedin" ? null
            : user.Handle?.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) == true ? user.Handle[prefix.Length..]
            : user.Provider == "github" && Uri.TryCreate(user.Profile, UriKind.Absolute, out var profile)
                && profile.Host == "github.com" ? profile.AbsolutePath.Trim('/') : null;
        static string Slug(string value) => new(value.ToLowerInvariant().Where(char.IsAsciiLetterOrDigit).Take(50).ToArray());
        var login = Slug(publicLogin ?? "");
        if (login.Length == 0)
        {
            login = Slug(user.Provider == "linkedin" ? user.Id : user.Subject);
        }
        var candidate = $"{login}_{Slug(site)}";
        var username = candidate;
        for (var n = 2; connection.ExecuteScalar<bool>("SELECT EXISTS(SELECT 1 FROM users WHERE username=@username)",
                 new { username }, transaction); n++)
        {
            username = $"{candidate}_{n}";
        }
        connection.Execute("UPDATE users SET username=@username WHERE id=@Id", new { username, user.Id }, transaction);
        return username;
    }

    /// <summary>Opens a pooled connection.</summary>
    /// <returns>An open connection the caller disposes.</returns>
    public SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        return connection;
    }

    /// <summary>Runs work inside an immediate transaction and commits it.</summary>
    /// <typeparam name="T">The result type.</typeparam>
    /// <param name="work">The work to perform.</param>
    /// <returns>The value returned by <paramref name="work"/>.</returns>
    public T Transaction<T>(Func<SqliteConnection, IDbTransaction, T> work)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        var result = work(connection, transaction);
        transaction.Commit();
        return result;
    }

    /// <summary>Runs work inside an immediate transaction and commits it.</summary>
    /// <param name="work">The work to perform.</param>
    public void Transaction(Action<SqliteConnection, IDbTransaction> work) =>
        Transaction<bool>((connection, transaction) =>
        {
            work(connection, transaction);
            return true;
        });

    /// <summary>Stores an encrypted value that expires.</summary>
    /// <typeparam name="T">The value type.</typeparam>
    /// <param name="kind">The value category.</param>
    /// <param name="key">The key inside the category.</param>
    /// <param name="value">The value to store.</param>
    /// <param name="lifetime">How long the value remains readable.</param>
    public void SetTemporary<T>(string kind, string key, T value, TimeSpan lifetime)
    {
        var plain = JsonSerializer.SerializeToUtf8Bytes(value, TransientJson);
        var nonce = RandomNumberGenerator.GetBytes(12);
        var tag = new byte[16];
        var cipher = new byte[plain.Length];
        using (var aes = new AesGcm(_encryptionKey, tag.Length))
        {
            aes.Encrypt(nonce, plain, cipher, tag, Associated(kind, key));
        }

        using var connection = Open();
        connection.Execute(
            "INSERT OR REPLACE INTO transient VALUES (@kind, @key, @payload, @expires)",
            new
            {
                kind,
                key,
                payload = Convert.ToBase64String([.. nonce, .. tag, .. cipher]),
                expires = Now + (long)lifetime.TotalMilliseconds,
            });
    }

    /// <summary>Reads an encrypted value if it exists and has not expired.</summary>
    /// <typeparam name="T">The value type.</typeparam>
    /// <param name="kind">The value category.</param>
    /// <param name="key">The key inside the category.</param>
    /// <returns>The value, or <see langword="default"/> when absent, expired or tampered with.</returns>
    public T? GetTemporary<T>(string kind, string key)
    {
        using var connection = Open();
        var payload = connection.ExecuteScalar<string?>(
            "SELECT value FROM transient WHERE kind=@kind AND key=@key AND expires>@now",
            new { kind, key, now = Now });
        if (payload is null)
        {
            return default;
        }

        var bytes = Convert.FromBase64String(payload);
        if (bytes.Length < 28)
        {
            return default;
        }

        var plain = new byte[bytes.Length - 28];
        try
        {
            using var aes = new AesGcm(_encryptionKey, 16);
            aes.Decrypt(bytes.AsSpan(0, 12), bytes.AsSpan(28), bytes.AsSpan(12, 16), plain, Associated(kind, key));
        }
        catch (AuthenticationTagMismatchException)
        {
            return default;
        }

        return JsonSerializer.Deserialize<T>(plain, TransientJson);
    }

    /// <summary>Deletes a short-lived value.</summary>
    /// <param name="kind">The value category.</param>
    /// <param name="key">The key inside the category.</param>
    public void DeleteTemporary(string kind, string key)
    {
        using var connection = Open();
        connection.Execute("DELETE FROM transient WHERE kind=@kind AND key=@key", new { kind, key });
    }

    /// <summary>Deletes expired short-lived values and failed deliveries older than 30 days.</summary>
    public void PurgeExpired()
    {
        using var connection = Open();
        connection.Execute("DELETE FROM transient WHERE expires<=@now", new { now = Now });
        connection.Execute(
            "DELETE FROM deliveries WHERE failed=1 AND created<@cutoff",
            new { cutoff = Now - (long)TimeSpan.FromDays(30).TotalMilliseconds });
    }

    /// <summary>Reads a persistent secret, creating it on first use.</summary>
    /// <param name="key">The secret name.</param>
    /// <param name="create">Creates the initial value.</param>
    /// <returns>The stored value.</returns>
    public string GetOrCreateSecret(string key, Func<string> create)
    {
        using var connection = Open();
        var existing = connection.ExecuteScalar<string?>("SELECT value FROM secrets WHERE key=@key", new { key });
        if (existing is not null)
        {
            return existing;
        }

        connection.Execute("INSERT OR IGNORE INTO secrets VALUES (@key, @value)", new { key, value = create() });
        return connection.ExecuteScalar<string>("SELECT value FROM secrets WHERE key=@key", new { key })!;
    }

    /// <summary>Queues an outbound publication job inside the caller's transaction.</summary>
    /// <param name="connection">The connection of the current transaction.</param>
    /// <param name="transaction">The current transaction.</param>
    /// <param name="kind">The job kind.</param>
    /// <param name="value">The job's object.</param>
    public static void Queue(SqliteConnection connection, IDbTransaction transaction, string kind, string value) =>
        connection.Execute("INSERT INTO jobs(kind, object) VALUES (@kind, @value)", new { kind, value }, transaction);

    /// <summary>Computes a lowercase hexadecimal SHA-256 digest.</summary>
    /// <param name="value">The value to hash.</param>
    /// <returns>The digest.</returns>
    public static string Hash(string value) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    /// <summary>Creates a random URL-safe token with 256 bits of entropy.</summary>
    /// <returns>The token.</returns>
    public static string RandomToken() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] Associated(string kind, string key) => Encoding.UTF8.GetBytes($"{kind}\n{key}");

    private static void RestrictPermissions(string directory, string file)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            // Some mounted storage, such as App Service's /home share, does not support POSIX modes.
        }
    }

    private const string Schema = """
        CREATE TABLE IF NOT EXISTS users (
          id TEXT PRIMARY KEY, provider TEXT NOT NULL, subject TEXT NOT NULL,
          name TEXT NOT NULL, profile TEXT, blocked INTEGER NOT NULL DEFAULT 0,
          UNIQUE(provider, subject)
        );
        CREATE TABLE IF NOT EXISTS threads (
          id TEXT PRIMARY KEY, url TEXT NOT NULL UNIQUE, title TEXT NOT NULL,
          published TEXT NOT NULL, legacy TEXT NOT NULL UNIQUE
        );
        CREATE TABLE IF NOT EXISTS comments (
          id TEXT PRIMARY KEY, thread TEXT NOT NULL REFERENCES threads(id),
          owner TEXT REFERENCES users(id), actor TEXT NOT NULL, name TEXT NOT NULL,
          profile TEXT, content TEXT NOT NULL, published TEXT NOT NULL,
          status TEXT NOT NULL, remote TEXT UNIQUE, request TEXT,
          UNIQUE(owner, request)
        );
        CREATE INDEX IF NOT EXISTS thread_comments ON comments(thread, published);
        CREATE TABLE IF NOT EXISTS likes (
          thread TEXT NOT NULL REFERENCES threads(id), actor TEXT NOT NULL,
          activity TEXT NOT NULL UNIQUE, PRIMARY KEY(thread, actor)
        );
        CREATE TABLE IF NOT EXISTS followers (
          target TEXT NOT NULL, actor TEXT NOT NULL, follow TEXT NOT NULL,
          inbox TEXT NOT NULL, PRIMARY KEY(target, actor)
        );
        CREATE TABLE IF NOT EXISTS jobs (
          id INTEGER PRIMARY KEY, kind TEXT NOT NULL, object TEXT NOT NULL,
          error TEXT, attempts INTEGER NOT NULL DEFAULT 0, next INTEGER NOT NULL DEFAULT 0
        );
        CREATE TABLE IF NOT EXISTS deliveries (
          id INTEGER PRIMARY KEY, activity TEXT NOT NULL, signer TEXT NOT NULL,
          inbox TEXT NOT NULL, body TEXT NOT NULL, attempts INTEGER NOT NULL DEFAULT 0,
          next INTEGER NOT NULL DEFAULT 0, failed INTEGER NOT NULL DEFAULT 0,
          error TEXT, created INTEGER NOT NULL, UNIQUE(activity, inbox)
        );
        CREATE INDEX IF NOT EXISTS pending_deliveries ON deliveries(failed, next);
        CREATE TABLE IF NOT EXISTS secrets (key TEXT PRIMARY KEY, value TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS transient (
          kind TEXT NOT NULL, key TEXT NOT NULL, value TEXT NOT NULL, expires INTEGER NOT NULL,
          PRIMARY KEY(kind, key)
        );
        CREATE TABLE IF NOT EXISTS blocked_actors (actor TEXT PRIMARY KEY);
        """;
}
