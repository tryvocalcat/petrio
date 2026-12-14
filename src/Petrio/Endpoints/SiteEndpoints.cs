using Dapper;
using Petrio.Auth;
using Petrio.Contracts;
using Petrio.Data;
using Petrio.Services;

namespace Petrio.Endpoints;

/// <summary>The landing page, the embedded comment box and service metadata.</summary>
public static class SiteEndpoints
{
    /// <summary>Maps the landing page, embed page, health check and Bluesky client metadata.</summary>
    /// <param name="app">The application.</param>
    /// <returns>The application.</returns>
    public static WebApplication MapSite(this WebApplication app)
    {
        var root = app.Environment.WebRootPath;
        app.MapGet("/", () => Results.File(Path.Combine(root, "index.html"), "text/html; charset=utf-8")).ExcludeFromDescription();
        app.MapGet("/embed", () => Results.File(Path.Combine(root, "embed.html"), "text/html; charset=utf-8")).ExcludeFromDescription();
        app.MapGet("/account", () => Results.File(Path.Combine(root, "account.html"), "text/html; charset=utf-8")).ExcludeFromDescription();

        app.MapGet("/comments/{id}", (string id, IDiscussionService discussions, CancellationToken cancellationToken) =>
                discussions.CommentArticleUrl(id) is { } url
                    ? Results.Redirect(url)
                    : Results.Text("This comment is unavailable.", "text/plain", statusCode: StatusCodes.Status404NotFound))
            .WithName("ResolveComment")
            .WithSummary("Open a public comment")
            .WithDescription("Redirects to the article and identifies the approved comment to reveal.")
            .Produces(StatusCodes.Status302Found)
            .Produces(StatusCodes.Status404NotFound);

        app.MapGet("/health", (Database database) =>
            {
                using var connection = database.Open();
                return TypedResults.Ok(new HealthResponse(connection.ExecuteScalar<long>("SELECT 1") == 1));
            })
            .WithTags("Service")
            .WithName("GetHealth")
            .WithSummary("Check service health")
            .WithDescription("Returns ok when the database answers.");

        app.MapGet("/client-metadata.json", (ISocialSignIn signIn) =>
                signIn.BlueskyClientMetadata is { } metadata
                    ? Results.Text(metadata.ToJsonString(), "application/json")
                    : Results.NotFound())
            .ExcludeFromDescription();

        return app;
    }
}
