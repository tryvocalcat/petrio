using System.Text.Json.Nodes;
using Petrio.Federation;
using Microsoft.Extensions.Options;

namespace Petrio.Endpoints;

/// <summary>ActivityPub and WebFinger endpoints.</summary>
public static class ActivityPubEndpoints
{
    private const string ContentType = "application/activity+json; charset=utf-8";

    /// <summary>Maps actor, note, collection, inbox and discovery endpoints.</summary>
    /// <param name="app">The application.</param>
    /// <returns>The application.</returns>
    public static WebApplication MapActivityPub(this WebApplication app)
    {
        app.MapGet("/.well-known/webfinger", (string? resource, IActivityPubDocuments documents) =>
                Json(documents.WebFinger(resource), "application/jrd+json; charset=utf-8"))
            .ExcludeFromDescription();

        app.MapGet("/posts/{id}", (string id, HttpRequest request, HttpResponse response, IActivityPubDocuments documents, CancellationToken cancellationToken) =>
        {
            response.Headers.Append("Vary", "Accept");
            if (documents.Thread(id) is not { } thread)
            {
                return Results.NotFound();
            }

            var activityPub = request.GetTypedHeaders().Accept?.Any(value =>
                value.Quality.GetValueOrDefault(1) > 0 &&
                (string.Equals(value.MediaType.Value, ApJson.MediaType, StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(value.MediaType.Value, "application/ld+json", StringComparison.OrdinalIgnoreCase))) == true;
            return Results.Redirect(activityPub ? thread.Legacy
                : thread.Kind == "blog" ? thread.Url : $"/embed?post={Uri.EscapeDataString(thread.Id)}");
        })
            .WithName("ResolvePost")
            .WithSummary("Resolve a conversation address")
            .WithDescription("Redirects ActivityPub requests to the existing note and browser requests to the article.")
            .Produces(StatusCodes.Status302Found)
            .Produces(StatusCodes.Status404NotFound);

        var ap = app.MapGroup("/ap").ExcludeFromDescription();

        ap.MapGet("/users/{id}", (string id, HttpRequest request, IActivityPubDocuments documents, IOptions<PetrioOptions> options) =>
        {
            var actor = documents.Actor(id);
            if (actor is null)
            {
                return Results.NotFound();
            }

            return ApJson.Wants(request.Headers.Accept)
                ? Json(actor)
                : Results.Redirect(ApJson.String(actor["url"]) ?? options.Value.BlogOrigin);
        });
        ap.MapGet("/users/{id}/avatar", (string id, HttpResponse response, IActivityPubDocuments documents) =>
        {
            if (documents.Avatar(id) is not { } avatar)
            {
                return Results.NotFound();
            }

            response.Headers.XContentTypeOptions = "nosniff";
            return Results.File(avatar.Image, avatar.MediaType);
        });
        ap.MapGet("/users/{id}/outbox", (string id, int? page, IActivityPubDocuments documents) =>
            page is < 0 ? Results.BadRequest() : Json(documents.Outbox(id, page)));
        ap.MapGet("/users/{id}/followers", (string id, IActivityPubDocuments documents) => Json(documents.Followers(id)));
        ap.MapGet("/notes/{id}", (string id, HttpRequest request, IActivityPubDocuments documents) =>
        {
            var note = documents.Note(id);
            if (note is null)
            {
                return Results.NotFound();
            }

            if (ApJson.IsType(note, "Tombstone"))
            {
                return Json(note, status: StatusCodes.Status410Gone);
            }

            return ApJson.Wants(request.Headers.Accept) ? Json(note) : Results.Redirect(ApJson.String(note["url"])!);
        });
        ap.MapGet("/replies/{id}", (string id, IActivityPubDocuments documents) =>
            documents.Thread(id) is { } thread ? Json(documents.Replies(thread)) : Results.NotFound());

        ap.MapPost("/inbox", Receive);
        ap.MapPost("/users/{id}/inbox", (string id, HttpRequest request, IActivityPubDocuments documents, IFederationService federation, CancellationToken cancellationToken) =>
            documents.Actor(id) is null ? Task.FromResult(Results.NotFound()) : Receive(request, federation, cancellationToken));

        return app;
    }

    private static async Task<IResult> Receive(HttpRequest request, IFederationService federation, CancellationToken cancellationToken)
    {
        await federation.ReceiveAsync(request, cancellationToken);
        return Results.Accepted();
    }

    private static IResult Json(JsonObject? document, string contentType = ContentType, int status = StatusCodes.Status200OK) =>
        document is null
            ? Results.NotFound()
            : Results.Text(document.ToJsonString(), contentType, statusCode: status);
}
