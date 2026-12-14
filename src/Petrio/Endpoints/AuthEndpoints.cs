using Petrio.Auth;
using Petrio.Contracts;
using Petrio.Services;
using Microsoft.Extensions.Options;

namespace Petrio.Endpoints;

/// <summary>Social sign-in endpoints.</summary>
public static class AuthEndpoints
{
    /// <summary>The sign-in destination for the moderation dashboard.</summary>
    public const string AdminDestination = "admin";

    /// <summary>The sign-in destination for the reader account page.</summary>
    public const string AccountDestination = "account";
    /// <summary>The landing page sign-in destination.</summary>
    public const string LandingDestination = "landing";

    /// <summary>Maps sign-in start and provider callbacks.</summary>
    /// <param name="app">The application.</param>
    /// <returns>The application.</returns>
    public static WebApplication MapAuth(this WebApplication app)
    {
        var auth = app.MapGroup("/auth").WithTags("Sign-in");

        auth.MapPost("/{provider}/start", async (
                string provider,
                StartSignInRequest request,
                HttpContext context,
                ISessionService sessions,
                IDiscussionService discussions,
                ISocialSignIn signIn,
                ILogger<SocialSignIn> logger,
                CancellationToken cancellationToken) =>
            {
                sessions.RequireMutation(context, requireUser: false);
                string destination;
                if ((request.Admin ? 1 : 0) + (request.Account ? 1 : 0) + (request.Landing ? 1 : 0) > 1 ||
                    (request.Standalone && (request.Admin || request.Account || request.Landing)))
                {
                    throw new DiscussionException(StatusCodes.Status400BadRequest, "Choose one sign-in destination.");
                }
                if (request.Landing)
                {
                    destination = LandingDestination;
                }
                else if (request.Account)
                {
                    destination = AccountDestination;
                }
                else if (request.Admin)
                {
                    destination = AdminDestination;
                }
                else
                {
                    var thread = discussions.Thread(request.Thread ?? "");
                    destination = request.Standalone || thread.Kind != "blog" ? $"embed:{thread.Id}" : thread.Id;
                }

                try
                {
                    return TypedResults.Ok(new StartSignInResponse(
                        await signIn.StartAsync(context, provider, destination, request.Hint?.Trim(), cancellationToken)));
                }
                catch (Exception exception) when (exception is not DiscussionException and not OperationCanceledException)
                {
                    logger.LogWarning("Could not start {Provider} sign-in: {Reason}", provider, exception.Message);
                    throw new DiscussionException(StatusCodes.Status400BadRequest, "Could not start sign-in. Check your handle or server and try again.");
                }
            })
            .RequireRateLimiting(DiscussionEndpoints.WritePolicy)
            .WithName("StartSignIn")
            .WithSummary("Start social sign-in")
            .WithDescription("Returns the provider URL. The browser is bound to the login by an HttpOnly cookie.")
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status403Forbidden);

        auth.MapGet("/{provider}/callback", async (
                string provider,
                HttpContext context,
                ISocialSignIn signIn,
                IDiscussionService discussions,
                IOptions<PetrioOptions> options,
                ILogger<SocialSignIn> logger,
                CancellationToken cancellationToken) =>
            {
                try
                {
                    var destination = await signIn.FinishAsync(context, provider, cancellationToken);
                    if (destination == AdminDestination)
                    {
                        return Results.Redirect("/admin");
                    }
                    if (destination == AccountDestination)
                    {
                        return Results.Redirect("/account");
                    }
                    if (destination == LandingDestination)
                    {
                        return Results.Redirect("/?continue=discussion#discuss");
                    }
                    if (destination.StartsWith("embed:", StringComparison.Ordinal))
                    {
                        var standalone = discussions.Thread(destination["embed:".Length..]);
                        return Results.Redirect($"/embed?post={Uri.EscapeDataString(standalone.Id)}");
                    }

                    var thread = discussions.Thread(destination);
                    return Results.Redirect($"{thread.Url}#comments-wrapper");
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    logger.LogWarning("{Provider} sign-in failed: {Reason}", provider, exception.Message);
                    var blog = Html.Escape(options.Value.BlogOrigin);
                    return Results.Content($"""
                        <!doctype html><meta charset="utf-8"><title>Sign-in failed</title>
                        <h1>We could not sign you in</h1><p>Sign-in could not be completed. Please try again. If it keeps happening, the sign-in provider or Petrio may be experiencing a problem.</p>
                        <p><a href="{blog}">Return to the blog and try again</a>. Your draft stays in this browser.</p>
                        """, "text/html; charset=utf-8", statusCode: StatusCodes.Status400BadRequest);
                }
            })
            .ExcludeFromDescription();

        return app;
    }
}
