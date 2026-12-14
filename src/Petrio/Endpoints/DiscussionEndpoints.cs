using Petrio.Auth;
using Petrio.Contracts;
using Petrio.Services;
using Microsoft.AspNetCore.Http.HttpResults;

namespace Petrio.Endpoints;

/// <summary>The JSON API used by the embedded comment box.</summary>
public static class DiscussionEndpoints
{
    /// <summary>The rate-limit policy for state-changing requests.</summary>
    public const string WritePolicy = "writes";

    /// <summary>Maps the session, conversation, comment and like endpoints.</summary>
    /// <param name="app">The application.</param>
    /// <returns>The application.</returns>
    public static WebApplication MapDiscussion(this WebApplication app)
    {
        var api = app.MapGroup("/api").WithTags("Discussion");

        api.MapGet("/posts", (bool? recentComments, IDiscussionService discussions, CancellationToken cancellationToken) =>
                TypedResults.Ok(discussions.Posts(recentComments ?? false)))
            .WithName("ListPosts")
            .WithSummary("List blog conversations")
            .WithDescription("Lists blog articles with approved comment and known like counts. Set recentComments to sort by the latest visible comment.");

        api.MapPost("/discussions", async Task<Results<Created<UrlDiscussionResponse>, Ok<UrlDiscussionResponse>>> (
                OpenUrlDiscussionRequest request, HttpContext context, ISessionService sessions,
                IUrlDiscussionService discussions, CancellationToken cancellationToken) =>
            {
                sessions.RequireMutation(context, requireUser: true);
                var (thread, created) = await discussions.OpenAsync(request.Url, cancellationToken);
                var url = $"/embed?post={Uri.EscapeDataString(thread.Id)}";
                var result = new UrlDiscussionResponse(thread.Id, url, thread.Kind);
                return created ? TypedResults.Created(url, result) : TypedResults.Ok(result);
            })
            .RequireRateLimiting(WritePolicy)
            .WithName("OpenUrlDiscussion")
            .WithSummary("Open a public URL discussion")
            .WithDescription("Reuses a public ActivityPub object or publishes a Petrio discussion root for a public HTTPS page.")
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status502BadGateway);

        api.MapGet("/session", (HttpContext context, ISessionService sessions, ISocialSignIn signIn, Microsoft.Extensions.Options.IOptions<PetrioOptions> options, CancellationToken cancellationToken) =>
            {
                var session = sessions.Get(context, create: true);
                return TypedResults.Ok(new SessionResponse(
                    session.User is null ? null : new UserResponse(session.User.Id, session.User.Name, session.User.Via),
                    session.State.Csrf,
                    signIn.Providers,
                    options.Value.Moderated,
                    options.Value.IsAdmin(session.User?.Handle)));
            })
            .WithName("GetSession")
            .WithSummary("Get the reader's session")
            .WithDescription("Creates a guest session when needed and returns its CSRF token and the enabled sign-in providers.");

        api.MapGet("/me/comments", (int? offset, HttpContext context, ISessionService sessions, IDiscussionService discussions, CancellationToken cancellationToken) =>
            {
                var user = sessions.Get(context, create: false).User
                    ?? throw new DiscussionException(StatusCodes.Status401Unauthorized, "Please sign in first.");
                return TypedResults.Ok(discussions.MyComments(user, offset ?? 0));
            })
            .WithName("ListMyComments")
            .WithSummary("List your comments")
            .WithDescription("Returns the signed-in reader's comments known to Petrio, including comments awaiting review, 50 at a time.")
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status403Forbidden);

        api.MapPost("/logout", (HttpContext context, ISessionService sessions, CancellationToken cancellationToken) =>
            {
                sessions.RequireMutation(context, requireUser: false);
                sessions.SignOut(context);
                return TypedResults.NoContent();
            })
            .WithName("Logout")
            .WithSummary("Sign out")
            .WithDescription("Ends the current session. Requires the CSRF token.")
            .ProducesProblem(StatusCodes.Status403Forbidden);

        api.MapGet("/thread/{id}", (string id, int? offset, string? parentId, HttpContext context, ISessionService sessions, IDiscussionService discussions, CancellationToken cancellationToken) =>
                TypedResults.Ok(discussions.View(id, offset ?? 0, sessions.Get(context, create: false).User, parentId)))
            .WithName("GetThread")
            .WithSummary("Get an article's conversation")
            .WithDescription("Returns top-level comments or, with parentId, their replies, 50 at a time.")
            .ProducesProblem(StatusCodes.Status404NotFound);

        api.MapGet("/thread/{id}/comments/{commentId}/location", (string id, string commentId, HttpContext context, ISessionService sessions, IDiscussionService discussions, CancellationToken cancellationToken) =>
                TypedResults.Ok(discussions.LocateComment(id, commentId, sessions.Get(context, create: false).User)))
            .WithName("LocateComment")
            .WithSummary("Locate a public comment")
            .WithDescription("Returns the conversation and reply page offsets needed to display an approved comment.")
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity);

        api.MapPost("/thread/{id}/comments", async Task<Results<Created<CommentCreatedResponse>, Ok<CommentCreatedResponse>>> (
                string id,
                CreateCommentRequest request,
                HttpContext context,
                ISessionService sessions,
                IDiscussionService discussions,
                Federation.IActivityPubDocuments documents,
                CancellationToken cancellationToken) =>
            {
                var user = sessions.RequireMutation(context, requireUser: true).User!;
                var (comment, created) = await discussions.CommentAsync(user, id, request, cancellationToken);
                return created
                    ? TypedResults.Created(comment.Source ?? documents.NoteUrl(comment.Id), comment)
                    : TypedResults.Ok(comment);
            })
            .RequireRateLimiting(WritePolicy)
            .WithName("CreateComment")
            .WithSummary("Post a public comment")
            .WithDescription("Creates a comment. Repeating a request ID returns the original comment instead of a duplicate.")
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        api.MapDelete("/comments/{id}", async (string id, HttpContext context, ISessionService sessions, IDiscussionService discussions, CancellationToken cancellationToken) =>
            {
                await discussions.DeleteAsync(sessions.RequireMutation(context, requireUser: true).User!, id, cancellationToken);
                return TypedResults.NoContent();
            })
            .RequireRateLimiting(WritePolicy)
            .WithName("DeleteComment")
            .WithSummary("Delete your comment")
            .WithDescription("Deletes the author's Mastodon status, or queues a federated deletion for a Petrio-authored comment.")
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status502BadGateway);

        api.MapPost("/thread/{id}/like", async Task<Ok<LikeResponse>> (string id, UpdateLikeRequest request, HttpContext context, ISessionService sessions, IDiscussionService discussions, CancellationToken cancellationToken) =>
            {
                await discussions.LikeAsync(sessions.RequireMutation(context, requireUser: true).User!, id, request.Liked!.Value, cancellationToken);
                return TypedResults.Ok(new LikeResponse(request.Liked.Value));
            })
            .RequireRateLimiting(WritePolicy)
            .WithName("UpdateLike")
            .WithSummary("Like or unlike an article")
            .WithDescription("Likes are public and federated.")
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status404NotFound);

        api.MapPost("/comments/{id}/like", async Task<Ok<CommentLikeResponse>> (string id, UpdateLikeRequest request, HttpContext context, ISessionService sessions, IDiscussionService discussions, CancellationToken cancellationToken) =>
            {
                var count = await discussions.LikeCommentAsync(sessions.RequireMutation(context, requireUser: true).User!, id, request.Liked!.Value, cancellationToken);
                return TypedResults.Ok(new CommentLikeResponse(request.Liked.Value, count));
            })
            .RequireRateLimiting(WritePolicy)
            .WithName("UpdateCommentLike")
            .WithSummary("Like or unlike a visible comment")
            .WithDescription("Likes are public and federated. Mastodon readers use their own accounts.")
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status502BadGateway);

        api.MapPost("/thread/{id}/import", async (string id, HttpContext context, ISessionService sessions, IDiscussionService discussions, CancellationToken cancellationToken) =>
            {
                sessions.RequireMutation(context, requireUser: false);
                await discussions.ImportAsync(id, cancellationToken);
                return TypedResults.NoContent();
            })
            .RequireRateLimiting(WritePolicy)
            .WithName("ImportEarlierReplies")
            .WithSummary("Load earlier Fediverse replies")
            .WithDescription("Imports public replies to the article's earlier Fediverse post, subject to moderation.")
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status502BadGateway);

        return app;
    }
}
