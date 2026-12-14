using Petrio.Federation;
using Petrio.Services;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;

namespace Petrio.Middleware;

/// <summary>Maps expected failures to RFC 7807 problem details with reader-safe messages.</summary>
/// <param name="problems">The problem details writer.</param>
/// <param name="logger">The logger.</param>
internal sealed class ApiExceptionHandler(IProblemDetailsService problems, ILogger<ApiExceptionHandler> logger)
    : IExceptionHandler
{
    /// <inheritdoc/>
    public async ValueTask<bool> TryHandleAsync(HttpContext httpContext, Exception exception, CancellationToken cancellationToken)
    {
        var (status, detail) = exception switch
        {
            DiscussionException discussion => (discussion.Status, discussion.Message),
            FederationException federation => (federation.Status, federation.Message),
            BadHttpRequestException bad => (bad.StatusCode, "The request could not be read."),
            _ => (0, null),
        };
        if (status == 0)
        {
            return false;
        }

        logger.LogInformation("Request {Path} failed with {Status}: {Detail}", httpContext.Request.Path, status, detail);
        httpContext.Response.StatusCode = status;
        return await problems.TryWriteAsync(new ProblemDetailsContext
        {
            HttpContext = httpContext,
            Exception = exception,
            ProblemDetails = new ProblemDetails
            {
                Status = status,
                Title = ReasonPhrases(status),
                Detail = detail,
                Instance = httpContext.Request.Path,
            },
        });
    }

    private static string ReasonPhrases(int status) =>
        Microsoft.AspNetCore.WebUtilities.ReasonPhrases.GetReasonPhrase(status) is { Length: > 0 } phrase ? phrase : "Error";
}
