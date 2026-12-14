using System.Security.Cryptography;
using System.Text;
using Dapper;
using Petrio.Data;
using Microsoft.Extensions.Options;

namespace Petrio.Services;

/// <summary>Opaque cookie sessions with CSRF tokens, stored encrypted in SQLite.</summary>
public interface ISessionService
{
    /// <summary>Reads the current session, optionally creating a guest session.</summary>
    /// <param name="context">The HTTP context.</param>
    /// <param name="create">Whether to create a guest session when none exists.</param>
    /// <returns>The session.</returns>
    /// <exception cref="DiscussionException">Thrown when the signed-in reader is blocked.</exception>
    CurrentSession Get(HttpContext context, bool create);

    /// <summary>Validates a state-changing request's origin and CSRF token.</summary>
    /// <param name="context">The HTTP context.</param>
    /// <param name="requireUser">Whether a signed-in reader is required.</param>
    /// <returns>The session.</returns>
    /// <exception cref="DiscussionException">Thrown when validation fails.</exception>
    CurrentSession RequireMutation(HttpContext context, bool requireUser);

    /// <summary>Starts a signed-in session for a reader.</summary>
    /// <param name="context">The HTTP context.</param>
    /// <param name="user">The reader.</param>
    void SignIn(HttpContext context, UserRow user);

    /// <summary>Ends the current session.</summary>
    /// <param name="context">The HTTP context.</param>
    void SignOut(HttpContext context);

    /// <summary>Creates cookie options matching the service origin.</summary>
    /// <param name="lifetime">The cookie lifetime, or <see langword="null"/> to expire it.</param>
    /// <returns>The options.</returns>
    CookieOptions Cookie(TimeSpan? lifetime);
}

/// <summary>Session data stored server-side.</summary>
/// <param name="User">The signed-in user ID, if any.</param>
/// <param name="Csrf">The CSRF token for this session.</param>
public sealed record SessionState(string? User, string Csrf);

/// <summary>The session attached to a request.</summary>
/// <param name="State">The stored state.</param>
/// <param name="User">The signed-in reader, if any.</param>
public sealed record CurrentSession(SessionState State, UserRow? User);

/// <inheritdoc cref="ISessionService"/>
public sealed class SessionService(Database database, IOptions<PetrioOptions> options) : ISessionService
{
    /// <summary>The session cookie name.</summary>
    public const string CookieName = "discussion-session";

    private static readonly TimeSpan GuestLifetime = TimeSpan.FromHours(1);
    private static readonly TimeSpan UserLifetime = TimeSpan.FromDays(7);
    private readonly PetrioOptions _options = options.Value;

    /// <inheritdoc/>
    public CurrentSession Get(HttpContext context, bool create)
    {
        var token = context.Request.Cookies[CookieName];
        var state = token is null ? null : database.GetTemporary<SessionState>("session", Database.Hash(token));
        if (state is null)
        {
            state = new SessionState(null, Database.RandomToken());
            if (create)
            {
                token = Database.RandomToken();
                database.SetTemporary("session", Database.Hash(token), state, GuestLifetime);
                context.Response.Cookies.Append(CookieName, token, Cookie(GuestLifetime));
            }
        }

        UserRow? user = null;
        if (state.User is not null)
        {
            using var connection = database.Open();
            user = connection.QuerySingleOrDefault<UserRow>("SELECT * FROM users WHERE id=@User", state);
            if (user?.Blocked == 1)
            {
                throw new DiscussionException(StatusCodes.Status403Forbidden, "This account cannot participate in discussions.");
            }
            if (user?.RemoteActor is not null &&
                connection.ExecuteScalar<bool>("SELECT EXISTS(SELECT 1 FROM blocked_actors WHERE actor=@RemoteActor)", user))
            {
                throw new DiscussionException(StatusCodes.Status403Forbidden, "This account cannot participate in discussions.");
            }
        }

        return new CurrentSession(state, user);
    }

    /// <inheritdoc/>
    public CurrentSession RequireMutation(HttpContext context, bool requireUser)
    {
        if (context.Request.Headers.Origin.ToString() != _options.Origin)
        {
            throw new DiscussionException(StatusCodes.Status403Forbidden, "This request did not originate from the discussion.");
        }

        var session = Get(context, create: false);
        var supplied = context.Request.Headers["X-CSRF-Token"].ToString();
        if (context.Request.Cookies[CookieName] is null ||
            !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(supplied), Encoding.UTF8.GetBytes(session.State.Csrf)))
        {
            throw new DiscussionException(StatusCodes.Status403Forbidden, "Your session expired. Reload the discussion and try again.");
        }

        if (requireUser && session.User is null)
        {
            throw new DiscussionException(StatusCodes.Status401Unauthorized, "Please sign in first.");
        }

        return session;
    }

    /// <inheritdoc/>
    public void SignIn(HttpContext context, UserRow user)
    {
        if (context.Request.Cookies[CookieName] is { } previous)
        {
            database.DeleteTemporary("session", Database.Hash(previous));
        }

        var token = Database.RandomToken();
        database.SetTemporary("session", Database.Hash(token), new SessionState(user.Id, Database.RandomToken()), UserLifetime);
        context.Response.Cookies.Append(CookieName, token, Cookie(UserLifetime));
    }

    /// <inheritdoc/>
    public void SignOut(HttpContext context)
    {
        if (context.Request.Cookies[CookieName] is { } token)
        {
            database.DeleteTemporary("session", Database.Hash(token));
        }

        context.Response.Cookies.Delete(CookieName, Cookie(null));
    }

    /// <inheritdoc/>
    public CookieOptions Cookie(TimeSpan? lifetime) => new()
    {
        HttpOnly = true,
        Secure = _options.Secure,
        SameSite = SameSiteMode.Lax,
        Path = "/",
        MaxAge = lifetime,
        IsEssential = true,
    };
}
