using Microsoft.Extensions.Options;
using Petrio.Contracts;
using Petrio.Data;
using Petrio.Services;

namespace Petrio.Endpoints;

/// <summary>The moderation dashboard API, limited to configured admins.</summary>
public static class AdminEndpoints
{
    /// <summary>Maps the moderation endpoints under <c>/api/admin</c>.</summary>
    /// <param name="app">The application.</param>
    /// <returns>The application.</returns>
    public static WebApplication MapAdmin(this WebApplication app)
    {
        var root = app.Environment.WebRootPath;
        app.MapGet("/admin", () => Results.File(Path.Combine(root, "admin.html"), "text/html; charset=utf-8")).ExcludeFromDescription();

        var admin = app.MapGroup("/api/admin").WithTags("Moderation");

        admin.MapGet("/database", (HttpContext context, ISessionService sessions, IOptions<PetrioOptions> options, IDatabaseAdminService database, CancellationToken cancellationToken) =>
            {
                RequireAdmin(context, sessions, options.Value, mutation: false);
                context.Response.Headers.CacheControl = "private, no-store";
                return TypedResults.Ok(new DatabaseSizeResponse(database.SizeBytes()));
            })
            .WithName("GetDatabaseSize")
            .WithSummary("Get the main SQLite database file size")
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status403Forbidden);

        admin.MapPost("/database/backup", (HttpContext context, ISessionService sessions, IOptions<PetrioOptions> options, IDatabaseAdminService database, CancellationToken cancellationToken) =>
            {
                RequireAdmin(context, sessions, options.Value, mutation: true);
                context.Response.Headers.CacheControl = "private, no-store";
                context.Response.Headers.XContentTypeOptions = "nosniff";
                return TypedResults.File(database.Backup(), "application/vnd.sqlite3", "petrio-backup.sqlite");
            })
            .WithName("DownloadDatabaseBackup")
            .WithSummary("Download a consistent SQLite backup")
            .WithDescription("Creates a snapshot containing private data and signing keys. Requires an admin session and CSRF token.")
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status403Forbidden);

        admin.MapPost("/posts/refresh", async (HttpContext context, ISessionService sessions, IOptions<PetrioOptions> options, IPostCatalog catalog, CancellationToken cancellationToken) =>
            {
                RequireAdmin(context, sessions, options.Value, mutation: true);
                var count = await catalog.RefreshAsync(cancellationToken);
                return TypedResults.Ok(new CatalogRefreshResponse(count));
            })
            .WithName("RefreshPostCatalog")
            .WithSummary("Refresh the blog post list")
            .WithDescription("Reloads the blog manifest without checking replies.")
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status403Forbidden);

        admin.MapPost("/posts/{id}/sync", async (string id, HttpContext context, ISessionService sessions, IOptions<PetrioOptions> options, IDiscussionService discussions, CancellationToken cancellationToken) =>
            {
                RequireAdmin(context, sessions, options.Value, mutation: true);
                return TypedResults.Ok(new ReplySyncResponse(await discussions.ImportAsync(id, cancellationToken)));
            })
            .WithName("SyncPostReplies")
            .WithSummary("Check a post for Fediverse replies")
            .WithDescription("Imports public replies for moderation, with a one-minute per-post cooldown.")
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status502BadGateway);

        admin.MapGet("/summary", (HttpContext context, ISessionService sessions, IOptions<PetrioOptions> options, IModerationService moderation, CancellationToken cancellationToken) =>
            {
                RequireAdmin(context, sessions, options.Value, mutation: false);
                return TypedResults.Ok(moderation.Summary());
            })
            .WithName("GetModerationSummary")
            .WithSummary("Get moderation counts")
            .WithDescription("Counts comments waiting for review, published comments, blocked authors and federation health.")
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status403Forbidden);

        admin.MapGet("/comments", (string? status, int? offset, HttpContext context, ISessionService sessions, IOptions<PetrioOptions> options, IModerationService moderation, CancellationToken cancellationToken) =>
            {
                RequireAdmin(context, sessions, options.Value, mutation: false);
                return TypedResults.Ok(moderation.Comments(status ?? CommentStatus.Pending, offset ?? 0));
            })
            .WithName("ListModerationComments")
            .WithSummary("List comments to moderate")
            .WithDescription("Lists pending or published comments across all articles, newest first.")
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status403Forbidden);

        admin.MapPost("/comments/{id}/approve", (string id, HttpContext context, ISessionService sessions, IOptions<PetrioOptions> options, IModerationService moderation, CancellationToken cancellationToken) =>
            {
                RequireAdmin(context, sessions, options.Value, mutation: true);
                moderation.Approve(id);
                return TypedResults.NoContent();
            })
            .WithName("ApproveComment")
            .WithSummary("Approve a comment")
            .WithDescription("Publishes a pending comment here and on the Fediverse.")
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        admin.MapPost("/comments/{id}/remove", (string id, HttpContext context, ISessionService sessions, IOptions<PetrioOptions> options, IModerationService moderation, CancellationToken cancellationToken) =>
            {
                RequireAdmin(context, sessions, options.Value, mutation: true);
                moderation.Remove(id);
                return TypedResults.NoContent();
            })
            .WithName("RemoveComment")
            .WithSummary("Remove a comment")
            .WithDescription("Removes a comment and asks other servers to delete their copies.")
            .ProducesProblem(StatusCodes.Status404NotFound);

        admin.MapPost("/comments/{id}/block", (string id, HttpContext context, ISessionService sessions, IOptions<PetrioOptions> options, IModerationService moderation, CancellationToken cancellationToken) =>
            {
                RequireAdmin(context, sessions, options.Value, mutation: true);
                moderation.Block(id);
                return TypedResults.NoContent();
            })
            .WithName("BlockAuthor")
            .WithSummary("Block a comment's author")
            .WithDescription("Removes all of the author's comments, likes and follows and rejects future ones.")
            .ProducesProblem(StatusCodes.Status404NotFound);

        admin.MapGet("/blocked", (HttpContext context, ISessionService sessions, IOptions<PetrioOptions> options, IModerationService moderation, CancellationToken cancellationToken) =>
            {
                RequireAdmin(context, sessions, options.Value, mutation: false);
                return TypedResults.Ok(moderation.Blocked());
            })
            .WithName("ListBlockedAuthors")
            .WithSummary("List blocked authors")
            .WithDescription("Lists authors who can no longer comment or like.");

        admin.MapDelete("/blocked", (string actor, HttpContext context, ISessionService sessions, IOptions<PetrioOptions> options, IModerationService moderation, CancellationToken cancellationToken) =>
            {
                RequireAdmin(context, sessions, options.Value, mutation: true);
                moderation.Unblock(actor);
                return TypedResults.NoContent();
            })
            .WithName("UnblockAuthor")
            .WithSummary("Unblock an author")
            .WithDescription("Lets a blocked author participate again. Removed comments stay removed.");

        return app;
    }

    private static UserRow RequireAdmin(HttpContext context, ISessionService sessions, PetrioOptions options, bool mutation)
    {
        var session = mutation ? sessions.RequireMutation(context, requireUser: true) : sessions.Get(context, create: false);
        if (session.User is null)
        {
            throw new DiscussionException(StatusCodes.Status401Unauthorized, "Please sign in first.");
        }

        if (!options.IsAdmin(session.User.Handle))
        {
            throw new DiscussionException(StatusCodes.Status403Forbidden, "This account can't moderate comments.");
        }

        return session.User;
    }
}
