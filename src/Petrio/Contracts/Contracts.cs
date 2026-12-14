using System.ComponentModel.DataAnnotations;

namespace Petrio.Contracts;

/// <summary>The size of the main SQLite database file in bytes.</summary>
public sealed record DatabaseSizeResponse(long SizeBytes);

/// <summary>The reader's session and the sign-in options available.</summary>
/// <param name="User">The signed-in reader, if any.</param>
/// <param name="Csrf">The token to send in the <c>X-CSRF-Token</c> header.</param>
/// <param name="Providers">The configured sign-in providers.</param>
/// <param name="Moderated">Whether new comments wait for review.</param>
/// <param name="Admin">Whether the signed-in reader can moderate.</param>
public sealed record SessionResponse(UserResponse? User, string Csrf, IReadOnlyList<string> Providers, bool Moderated, bool Admin);

/// <summary>A signed-in reader.</summary>
/// <param name="Id">The local user ID.</param>
/// <param name="Name">The display name.</param>
/// <param name="Via">The sign-in provider, for example <c>GitHub</c>.</param>
public sealed record UserResponse(string Id, string Name, string Via);

/// <summary>A blog post and its public discussion counts.</summary>
/// <param name="Id">The post identifier.</param>
/// <param name="Title">The post title.</param>
/// <param name="Url">The blog article URL.</param>
/// <param name="Published">When the article was published.</param>
/// <param name="Comments">The number of approved comments.</param>
/// <param name="Likes">The number of likes known to Petrio.</param>
/// <param name="Checked">When its replies were last checked, if ever.</param>
public sealed record PostResponse(
    string Id, string Title, string Url, DateTimeOffset Published, long Comments, long Likes, DateTimeOffset? Checked);

/// <summary>The result of a manual reply check.</summary>
/// <param name="Checked">Whether a new check ran rather than using the recent-check cooldown.</param>
public sealed record ReplySyncResponse(bool Checked);

/// <summary>The result of refreshing the blog manifest.</summary>
/// <param name="Count">The number of entries read from the manifest.</param>
public sealed record CatalogRefreshResponse(int Count);

/// <summary>An article's conversation.</summary>
/// <param name="Title">The article title.</param>
/// <param name="Url">The article URL.</param>
/// <param name="Note">The canonical discussion root address.</param>
/// <param name="Legacy">The canonical ActivityPub note address.</param>
/// <param name="Likes">The number of public likes.</param>
/// <param name="Liked">Whether the current reader likes the article.</param>
/// <param name="Comments">A page of comments, oldest first.</param>
/// <param name="Next">The offset of the next page, if any.</param>
/// <param name="Total">The number of public comments.</param>
/// <param name="Conversation">The shareable conversation address for Fediverse apps.</param>
/// <param name="Kind">The discussion root type.</param>
/// <param name="RootText">A plain-text snapshot of the original ActivityPub post, when available.</param>
public sealed record ThreadResponse(
    string Title,
    string Url,
    string Note,
    string Legacy,
    long Likes,
    bool Liked,
    IReadOnlyList<CommentResponse> Comments,
    int? Next,
    long Total,
    string Conversation,
    string Kind,
    string? RootText);

/// <summary>A comment in a conversation.</summary>
/// <param name="Id">The comment ID.</param>
/// <param name="Name">The author's display name.</param>
/// <param name="Profile">The author's public profile, if any.</param>
/// <param name="Content">Sanitized HTML content.</param>
/// <param name="Published">When the comment was published, or received when the source has no timestamp.</param>
/// <param name="Pending">Whether it awaits review (visible only to its author).</param>
/// <param name="CanDelete">Whether the current reader may delete it.</param>
/// <param name="Source">The comment's ActivityPub address.</param>
/// <param name="Via">Where the comment came from, for example <c>GitHub</c> or <c>hachyderm.io</c>.</param>
/// <param name="Likes">The number of likes known to Petrio.</param>
/// <param name="Liked">Whether the current reader likes the comment.</param>
/// <param name="ParentId">The top-level parent, when this is a reply.</param>
/// <param name="Removed">Whether this is a placeholder for a removed comment.</param>
/// <param name="ReplyCount">The number of visible replies.</param>
public sealed record CommentResponse(
    string Id,
    string Name,
    string? Profile,
    string Content,
    DateTimeOffset Published,
    bool Pending,
    bool CanDelete,
    string Source,
    string Via,
    long Likes,
    bool Liked,
    string? ParentId,
    bool Removed,
    long ReplyCount);

/// <summary>The pages containing a public comment and its top-level parent.</summary>
/// <param name="Offset">The page offset of the top-level comment.</param>
/// <param name="ParentId">The top-level parent, if the comment is a reply.</param>
/// <param name="ReplyOffset">The reply page offset, if the comment is a reply.</param>
public sealed record CommentLocationResponse(int Offset, string? ParentId, int? ReplyOffset);

/// <summary>A public URL to discuss.</summary>
public sealed record OpenUrlDiscussionRequest
{
    /// <summary>Gets the public HTTPS URL.</summary>
    [Required, StringLength(2048)]
    public required string Url { get; init; }
}

/// <summary>A conversation opened for a URL.</summary>
/// <param name="Id">The conversation ID.</param>
/// <param name="Url">The Petrio conversation page.</param>
/// <param name="Kind">Whether the root belongs to the blog, a remote actor, or Petrio's global actor.</param>
public sealed record UrlDiscussionResponse(string Id, string Url, string Kind);

/// <summary>A reader's comment and the article it belongs to.</summary>
/// <param name="Id">The comment ID.</param>
/// <param name="Content">Sanitized HTML content.</param>
/// <param name="Published">When the comment was published.</param>
/// <param name="Pending">Whether the comment awaits review.</param>
/// <param name="ThreadTitle">The article title.</param>
/// <param name="ThreadUrl">The article URL.</param>
public sealed record MyCommentResponse(
    string Id, string Content, DateTimeOffset Published, bool Pending, string ThreadTitle, string ThreadUrl);

/// <summary>A page of the signed-in reader's comments.</summary>
/// <param name="Comments">The comments, newest first.</param>
/// <param name="Next">The next offset, if there are more comments.</param>
public sealed record MyCommentsResponse(IReadOnlyList<MyCommentResponse> Comments, int? Next);

/// <summary>A new public comment.</summary>
public sealed record CreateCommentRequest
{
    /// <summary>Gets the plain-text comment.</summary>
    [Required(ErrorMessage = "Write a comment between 1 and 4,000 characters.")]
    [StringLength(4000, ErrorMessage = "Write a comment between 1 and 4,000 characters.")]
    public required string Content { get; init; }

    /// <summary>Gets a value confirming the reader understands the comment is public and federated.</summary>
    public bool Public { get; init; }

    /// <summary>Gets a client-generated ID that makes retries idempotent.</summary>
    [Required(ErrorMessage = "Missing comment request ID.")]
    [RegularExpression("^[a-zA-Z0-9-]{16,80}$", ErrorMessage = "Missing comment request ID.")]
    public required string Request { get; init; }

    /// <summary>Gets the top-level comment to reply to, or null for a new comment.</summary>
    public string? ParentId { get; init; }
}

/// <summary>The result of posting a comment.</summary>
/// <param name="Id">The comment ID.</param>
/// <param name="Pending">Whether it awaits review.</param>
/// <param name="Source">The original public status URL, when posted through Mastodon.</param>
public sealed record CommentCreatedResponse(string Id, bool Pending, string? Source = null);

/// <summary>Likes or unlikes an article or comment.</summary>
public sealed record UpdateLikeRequest
{
    /// <summary>Gets the desired state.</summary>
    [Required(ErrorMessage = "Choose like or unlike.")]
    public required bool? Liked { get; init; }
}

/// <summary>The reader's like state.</summary>
/// <param name="Liked">Whether the reader likes the target.</param>
public sealed record LikeResponse(bool Liked);

/// <summary>The reader's comment-like state and current known count.</summary>
/// <param name="Liked">Whether the reader likes the comment.</param>
/// <param name="Likes">The number of likes known to Petrio.</param>
public sealed record CommentLikeResponse(bool Liked, long Likes);

/// <summary>Starts social sign-in.</summary>
public sealed record StartSignInRequest
{
    /// <summary>Gets the article to return to.</summary>
    [RegularExpression("^[a-f0-9]{32}$", ErrorMessage = "This article does not have a discussion.")]
    public string? Thread { get; init; }

    /// <summary>Gets a value indicating whether to return to the moderation dashboard instead of an article.</summary>
    public bool Admin { get; init; }

    /// <summary>Gets a value indicating whether to return to the reader's account page.</summary>
    public bool Account { get; init; }

    /// <summary>Gets a value indicating whether to return to the landing page.</summary>
    public bool Landing { get; init; }

    /// <summary>Gets a value indicating whether to return to the standalone discussion.</summary>
    public bool Standalone { get; init; }

    /// <summary>Gets the Mastodon server or Bluesky handle.</summary>
    [StringLength(250)]
    public string? Hint { get; init; }
}

/// <summary>Where to send the browser to sign in.</summary>
/// <param name="Url">The provider authorization URL.</param>
public sealed record StartSignInResponse(string Url);

/// <summary>Service health.</summary>
/// <param name="Ok">Whether the database answered.</param>
public sealed record HealthResponse(bool Ok);

/// <summary>Moderation counts and federation health.</summary>
/// <param name="Pending">Comments waiting for review.</param>
/// <param name="Published">Published comments.</param>
/// <param name="Blocked">Blocked authors.</param>
/// <param name="Articles">Articles with discussions.</param>
/// <param name="Queued">Activities waiting to be delivered.</param>
/// <param name="Failed">Deliveries that gave up in the last 30 days.</param>
public sealed record ModerationSummaryResponse(long Pending, long Published, long Blocked, long Articles, long Queued, long Failed);

/// <summary>A comment as seen by a moderator.</summary>
/// <param name="Id">The comment ID.</param>
/// <param name="Name">The author's display name.</param>
/// <param name="Profile">The author's profile, if any.</param>
/// <param name="Via">Where the comment came from.</param>
/// <param name="Content">Sanitized HTML content.</param>
/// <param name="Published">When the comment was received.</param>
/// <param name="Status"><c>pending</c> or <c>visible</c>.</param>
/// <param name="ThreadTitle">The article title.</param>
/// <param name="ThreadUrl">The article URL.</param>
/// <param name="Source">The public original reply URL, when available.</param>
public sealed record ModerationCommentResponse(
    string Id,
    string Name,
    string? Profile,
    string Via,
    string Content,
    DateTimeOffset Published,
    string Status,
    string ThreadTitle,
    string ThreadUrl,
    string? Source);

/// <summary>A page of comments for moderation.</summary>
/// <param name="Comments">The comments, newest first.</param>
/// <param name="Next">The offset of the next page, if any.</param>
public sealed record ModerationCommentListResponse(IReadOnlyList<ModerationCommentResponse> Comments, int? Next);

/// <summary>A blocked author.</summary>
/// <param name="Actor">The author's actor URL.</param>
/// <param name="Name">The author's last known display name.</param>
public sealed record BlockedAuthorResponse(string Actor, string Name);
