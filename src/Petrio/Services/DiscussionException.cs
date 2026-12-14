namespace Petrio.Services;

/// <summary>A request failed for a reason that is safe to show to readers.</summary>
/// <param name="status">The HTTP status code.</param>
/// <param name="message">The reader-facing explanation.</param>
public sealed class DiscussionException(int status, string message) : Exception(message)
{
    /// <summary>Gets the HTTP status code.</summary>
    public int Status { get; } = status;
}
