using Dapper;
using Petrio.Contracts;
using Petrio.Data;
using Petrio.Federation;
using Petrio.Network;
using Microsoft.Extensions.Options;
using System.Net;
using System.Net.Http.Headers;
using System.Data;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Petrio.Services;

/// <summary>Comments and likes on blog articles.</summary>
public interface IDiscussionService
{
    /// <summary>Lists blog articles with their public discussion counts.</summary>
    /// <param name="recentComments">Whether to order by the latest public comment first.</param>
    /// <returns>The articles, ordered by publication date when comments are not used or tied.</returns>
    IReadOnlyList<PostResponse> Posts(bool recentComments = false);

    /// <summary>Gets an article or throws 404.</summary>
    /// <param name="id">The article ID.</param>
    /// <returns>The article.</returns>
    /// <exception cref="DiscussionException">Thrown when the article has no discussion.</exception>
    ThreadRow Thread(string id);

    /// <summary>Gets a page of an article's conversation.</summary>
    /// <param name="id">The article ID.</param>
    /// <param name="offset">The number of comments to skip.</param>
    /// <param name="user">The current reader, if signed in.</param>
    /// <param name="parentId">A top-level comment whose replies should be listed, if any.</param>
    /// <returns>The conversation page.</returns>
    ThreadResponse View(string id, int offset, UserRow? user, string? parentId = null);

    /// <summary>Finds the article URL for a public comment.</summary>
    /// <param name="commentId">The comment identifier.</param>
    /// <returns>The article URL, or null if the comment is unavailable.</returns>
    string? CommentArticleUrl(string commentId);

    /// <summary>Locates a public comment within the reader's conversation pages.</summary>
    /// <param name="threadId">The article identifier.</param>
    /// <param name="commentId">The comment identifier.</param>
    /// <param name="user">The current reader, if signed in.</param>
    /// <returns>The offsets needed to display the comment.</returns>
    CommentLocationResponse LocateComment(string threadId, string commentId, UserRow? user);

    /// <summary>Lists a reader's comments known to Petrio.</summary>
    /// <param name="user">The signed-in reader.</param>
    /// <param name="offset">The number of comments to skip.</param>
    /// <returns>A page of comments.</returns>
    MyCommentsResponse MyComments(UserRow user, int offset);

    /// <summary>Posts a comment, or returns the earlier result for a repeated request ID.</summary>
    /// <param name="user">The author.</param>
    /// <param name="threadId">The article ID.</param>
    /// <param name="request">The comment.</param>
    /// <param name="cancellationToken">Token to cancel outbound provider calls.</param>
    /// <returns>The comment and whether it was newly created.</returns>
    Task<(CommentCreatedResponse Comment, bool Created)> CommentAsync(UserRow user, string threadId, CreateCommentRequest request, CancellationToken cancellationToken);

    /// <summary>Deletes the reader's own comment, including its Mastodon status when applicable.</summary>
    /// <param name="user">The author.</param>
    /// <param name="commentId">The comment ID.</param>
    /// <param name="cancellationToken">Token to cancel outbound provider calls.</param>
    Task DeleteAsync(UserRow user, string commentId, CancellationToken cancellationToken);

    /// <summary>Sets whether the reader likes an article.</summary>
    /// <param name="user">The reader.</param>
    /// <param name="threadId">The article ID.</param>
    /// <param name="liked">The desired state.</param>
    /// <param name="cancellationToken">Token to cancel outbound provider calls.</param>
    Task LikeAsync(UserRow user, string threadId, bool liked, CancellationToken cancellationToken);

    /// <summary>Sets whether the reader likes a visible comment.</summary>
    /// <param name="user">The reader.</param>
    /// <param name="commentId">The comment ID.</param>
    /// <param name="liked">The desired state.</param>
    /// <param name="cancellationToken">Token to cancel outbound provider calls.</param>
    /// <returns>The number of known likes.</returns>
    Task<long> LikeCommentAsync(UserRow user, string commentId, bool liked, CancellationToken cancellationToken);

    /// <summary>Imports earlier Fediverse replies at most once a minute per article.</summary>
    /// <param name="threadId">The article ID.</param>
    /// <param name="cancellationToken">Token to cancel the operation.</param>
    /// <returns>Whether a new check ran rather than using the recent-check cooldown.</returns>
    Task<bool> ImportAsync(string threadId, CancellationToken cancellationToken);
}

/// <inheritdoc cref="IDiscussionService"/>
public sealed class DiscussionService(
    Database database,
    IActivityPubDocuments documents,
    IFederationService federation,
    IHttpClientFactory http,
    IOptions<PetrioOptions> options,
    ILogger<DiscussionService> logger) : IDiscussionService
{
    private const int PageSize = 50;
    private const string MastodonTokenKind = "mastodon-token";
    private readonly PetrioOptions _options = options.Value;
    private readonly SemaphoreSlim _importLock = new(1, 1);
    private readonly SemaphoreSlim _mastodonWriteLock = new(1, 1);

    /// <inheritdoc/>
    public IReadOnlyList<PostResponse> Posts(bool recentComments = false)
    {
        using var connection = database.Open();
        var rows = connection.Query<ThreadRow>("""
            SELECT t.*, t.replies_checked AS RepliesChecked,
              (SELECT COUNT(*) FROM comments c WHERE c.thread=t.id AND c.status='visible') AS Comments,
              (SELECT COUNT(*) FROM likes l WHERE l.thread=t.id) AS Likes
            FROM threads t
            ORDER BY CASE WHEN @recentComments THEN
                (SELECT MAX(julianday(c.published)) FROM comments c WHERE c.thread=t.id AND c.status='visible')
              END DESC, t.published DESC, t.id
            """, new { recentComments });
        return [.. rows.Select(row => new PostResponse(
            row.Id, row.Title, row.Url, DateTimeOffset.Parse(row.Published), row.Comments, row.Likes,
            row.RepliesChecked == 0 ? null : DateTimeOffset.FromUnixTimeMilliseconds(row.RepliesChecked)))];
    }

    /// <inheritdoc/>
    public ThreadRow Thread(string id) =>
        documents.Thread(id) ?? throw new DiscussionException(StatusCodes.Status404NotFound, "This article does not have a discussion.");

    /// <inheritdoc/>
    public string? CommentArticleUrl(string commentId)
    {
        using var connection = database.Open();
        var thread = connection.QuerySingleOrDefault<ThreadRow>("""
            SELECT t.* FROM comments c JOIN threads t ON t.id=c.thread
            WHERE c.id=@commentId AND c.status='visible'
            """, new { commentId });
        return thread is null ? null : thread.Kind == "blog"
            ? $"{thread.Url}#comment-{Uri.EscapeDataString(commentId)}"
            : $"{_options.Origin}/embed?post={Uri.EscapeDataString(thread.Id)}&comment={Uri.EscapeDataString(commentId)}";
    }

    /// <inheritdoc/>
    public CommentLocationResponse LocateComment(string threadId, string commentId, UserRow? user)
    {
        Thread(threadId);
        using var connection = database.Open();
        var target = connection.QuerySingleOrDefault<CommentRow>("""
            SELECT * FROM comments WHERE id=@commentId AND thread=@threadId AND status='visible'
            """, new { commentId, threadId })
            ?? throw new DiscussionException(StatusCodes.Status404NotFound, "This comment is unavailable.");
        var parent = target.ParentId is null ? target : connection.QuerySingleOrDefault<CommentRow>("""
            SELECT * FROM comments WHERE id=@ParentId AND thread=@threadId AND parentid IS NULL
              AND status IN ('visible', 'deleted')
            """, new { target.ParentId, threadId })
            ?? throw new DiscussionException(StatusCodes.Status404NotFound, "This comment is unavailable.");
        var owner = user?.Id ?? "";
        var beforeParent = connection.ExecuteScalar<int>("""
            SELECT COUNT(*) FROM comments c WHERE c.thread=@threadId AND c.parentid IS NULL
              AND (c.published < @Published OR (c.published = @Published AND c.id < @Id))
              AND (c.status='visible' OR (c.status='pending' AND c.owner=@owner)
                OR (c.status='deleted' AND EXISTS(
                  SELECT 1 FROM comments r WHERE r.parentid=c.id AND
                    (r.status='visible' OR (r.status='pending' AND r.owner=@owner)))))
            """, new { threadId, parent.Published, parent.Id, owner });
        var beforeReply = target.ParentId is null ? 0 : connection.ExecuteScalar<int>("""
            SELECT COUNT(*) FROM comments c WHERE c.thread=@threadId AND c.parentid=@ParentId
              AND (c.published < @Published OR (c.published = @Published AND c.id < @Id))
              AND (c.status='visible' OR (c.status='pending' AND c.owner=@owner))
            """, new { threadId, target.ParentId, target.Published, target.Id, owner });
        var offset = beforeParent / PageSize * PageSize;
        var replyOffset = beforeReply / PageSize * PageSize;
        if (offset > 100_000 || replyOffset > 100_000)
        {
            throw new DiscussionException(StatusCodes.Status422UnprocessableEntity, "This comment is beyond the supported page limit.");
        }

        return new CommentLocationResponse(offset, target.ParentId, target.ParentId is null ? null : replyOffset);
    }

    /// <inheritdoc/>
    public ThreadResponse View(string id, int offset, UserRow? user, string? parentId = null)
    {
        var thread = Thread(id);
        if (offset is < 0 or > 100_000)
        {
            throw new DiscussionException(StatusCodes.Status400BadRequest, "Invalid comment page.");
        }

        using var connection = database.Open();
        var actor = user is null ? null : LikeActor(user);
        if (parentId is not null && !connection.ExecuteScalar<bool>("""
            SELECT EXISTS(SELECT 1 FROM comments WHERE id=@parentId AND thread=@Id AND parentid IS NULL
              AND (status IN ('visible', 'deleted') OR (status='pending' AND owner=@owner)))
            """, new { parentId, thread.Id, owner = user?.Id ?? "" }))
        {
            throw new DiscussionException(StatusCodes.Status404NotFound, "Comment not found.");
        }
        var rows = connection.Query<CommentRow>("""
            SELECT c.*, u.provider AS OwnerProvider,
              (SELECT COUNT(*) FROM comment_likes l WHERE l.comment=c.id) AS Likes,
              EXISTS(SELECT 1 FROM comment_likes l WHERE l.comment=c.id AND l.actor=@actor) AS Liked,
              (SELECT COUNT(*) FROM comments r WHERE r.parentid=c.id AND
                (r.status='visible' OR (r.status='pending' AND r.owner=@owner))) AS ReplyCount
            FROM comments c LEFT JOIN users u ON u.id=c.owner
            WHERE c.thread=@Id AND ((@parentId IS NULL AND c.parentid IS NULL) OR c.parentid=@parentId)
              AND (c.status='visible' OR (c.status='pending' AND c.owner=@owner)
                OR (@parentId IS NULL AND c.status='deleted' AND EXISTS(
                  SELECT 1 FROM comments r WHERE r.parentid=c.id AND
                    (r.status='visible' OR (r.status='pending' AND r.owner=@owner)))))
            ORDER BY c.published, c.id LIMIT @limit OFFSET @offset
            """, new { thread.Id, parentId, actor, owner = user?.Id ?? "", limit = PageSize + 1, offset }).ToList();
        return new ThreadResponse(
            thread.Title,
            thread.Url,
            thread.Legacy,
            thread.Legacy,
            connection.ExecuteScalar<long>("SELECT COUNT(*) FROM likes WHERE thread=@Id", thread),
            actor is not null && connection.ExecuteScalar<long>(
                "SELECT COUNT(*) FROM likes WHERE thread=@Id AND actor=@actor", new { thread.Id, actor }) > 0,
            [.. rows.Take(PageSize).Select(row => new CommentResponse(
                row.Id,
                row.Status == CommentStatus.Deleted ? "Comment removed" : row.Name,
                row.Status == CommentStatus.Deleted ? null : row.Profile,
                row.Status == CommentStatus.Deleted ? "" : row.Content,
                DateTimeOffset.Parse(row.Published),
                row.Status == CommentStatus.Pending,
                row.Status != CommentStatus.Deleted && user is not null && row.Owner == user.Id,
                row.Status == CommentStatus.Deleted ? "" : row.Remote ?? documents.NoteUrl(row.Id),
                row.Status == CommentStatus.Deleted ? "" : row.Via,
                row.Status == CommentStatus.Visible ? row.Likes : 0,
                row.Status == CommentStatus.Visible && row.Liked,
                row.ParentId,
                row.Status == CommentStatus.Deleted,
                row.ReplyCount))],
            rows.Count > PageSize ? offset + PageSize : null,
            connection.ExecuteScalar<long>("SELECT COUNT(*) FROM comments WHERE thread=@Id AND status='visible'", thread),
            $"{_options.Origin}/posts/{thread.Id}",
            thread.Kind,
            thread.RootText);
    }

    /// <inheritdoc/>
    public MyCommentsResponse MyComments(UserRow user, int offset)
    {
        if (offset is < 0 or > 100_000)
        {
            throw new DiscussionException(StatusCodes.Status400BadRequest, "Invalid comment page.");
        }

        using var connection = database.Open();
        var remoteActor = TryMastodonServer(user, out _) ? user.RemoteActor : null;
        var rows = connection.Query<CommentRow>("""
            SELECT c.*, t.title AS ThreadTitle, t.url AS ThreadUrl, t.kind AS ThreadKind
            FROM comments c JOIN threads t ON t.id=c.thread
            WHERE c.status IN ('visible', 'pending')
              AND (c.owner=@Id OR (c.owner IS NULL AND @remoteActor IS NOT NULL AND c.actor=@remoteActor))
            ORDER BY julianday(c.published) DESC, c.id DESC LIMIT @limit OFFSET @offset
            """, new { user.Id, remoteActor, limit = PageSize + 1, offset }).ToList();
        return new MyCommentsResponse(
            [.. rows.Take(PageSize).Select(row => new MyCommentResponse(
                row.Id, row.Content, DateTimeOffset.Parse(row.Published), row.Status == CommentStatus.Pending,
                row.ThreadTitle!, row.ThreadKind == "blog" ? row.ThreadUrl!
                    : $"{_options.Origin}/embed?post={Uri.EscapeDataString(row.Thread)}"))],
            rows.Count > PageSize ? offset + PageSize : null);
    }

    /// <inheritdoc/>
    public async Task<(CommentCreatedResponse Comment, bool Created)> CommentAsync(
        UserRow user,
        string threadId,
        CreateCommentRequest request,
        CancellationToken cancellationToken)
    {
        var thread = Thread(threadId);
        var text = request.Content.Trim();
        if (text.Length is 0 or > 4000)
        {
            throw new DiscussionException(StatusCodes.Status400BadRequest, "Write a comment between 1 and 4,000 characters.");
        }

        if (!request.Public)
        {
            throw new DiscussionException(StatusCodes.Status400BadRequest, "Please confirm that your comment is public and federated.");
        }

        var content = Html.Paragraph(text);
        if (TryMastodonServer(user, out var server))
        {
            return await CommentViaMastodonAsync(user, thread, request, content, server, cancellationToken);
        }

        return database.Transaction((connection, transaction) =>
        {
            var existing = connection.QuerySingleOrDefault<CommentRow>(
                "SELECT * FROM comments WHERE owner=@owner AND request=@Request",
                new { owner = user.Id, request.Request }, transaction);
            if (existing is not null)
            {
                if (existing.Thread != thread.Id || existing.Content != content || existing.ParentId != request.ParentId)
                {
                    throw new DiscussionException(StatusCodes.Status409Conflict, "This request was already used for a different comment.");
                }

                return (new CommentCreatedResponse(existing.Id, existing.Status == CommentStatus.Pending), false);
            }

            var parent = Parent(connection, transaction, thread.Id, request.ParentId);
            var id = Guid.NewGuid().ToString();
            var status = _options.Moderated ? CommentStatus.Pending : CommentStatus.Visible;
            connection.Execute("""
                INSERT INTO comments (id, thread, owner, actor, name, profile, content, published, status, request, replyto, parentid)
                VALUES (@id, @thread, @owner, @actor, @Name, @Profile, @content, @published, @status, @Request, @replyTo, @parentId)
                """,
                new
                {
                    id,
                    thread = thread.Id,
                    owner = user.Id,
                    actor = documents.ActorUrl(user.Id),
                    user.Name,
                    user.Profile,
                    content,
                    published = database.Time.GetUtcNow().ToString("O"),
                    status,
                    request.Request,
                    replyTo = parent is null ? thread.Legacy : parent.Remote ?? documents.NoteUrl(parent.Id),
                    parentId = parent?.Id,
                },
                transaction);
            if (!_options.Moderated)
            {
                Database.Queue(connection, transaction, "comment", id);
                Database.Queue(connection, transaction, "announce", id);
            }

            return (new CommentCreatedResponse(id, _options.Moderated), true);
        });
    }

    /// <inheritdoc/>
    public async Task DeleteAsync(UserRow user, string commentId, CancellationToken cancellationToken)
    {
        if (TryMastodonServer(user, out var server))
        {
            using var connection = database.Open();
            var comment = connection.QuerySingleOrDefault<CommentRow>(
                """
                SELECT * FROM comments WHERE id=@commentId AND status<>'deleted'
                  AND (owner=@Id OR (owner IS NULL AND @RemoteActor IS NOT NULL AND actor=@RemoteActor))
                """,
                new { commentId, user.Id, user.RemoteActor })
                ?? throw new DiscussionException(StatusCodes.Status404NotFound, "Comment not found.");
            if (comment.Remote is null)
            {
                throw new DiscussionException(StatusCodes.Status409Conflict, "This comment cannot be deleted from Mastodon here. Delete it from your Mastodon account.");
            }

            var token = MastodonToken(user);
            try
            {
                var statusId = comment.RemoteId;
                if (string.IsNullOrWhiteSpace(statusId))
                {
                    var status = await ResolveMastodonStatusAsync(server, token, comment.Remote, cancellationToken);
                    if (status["account"]?["id"]?.GetValue<string>() != user.Subject)
                    {
                        throw new DiscussionException(StatusCodes.Status409Conflict, "Mastodon could not confirm that this post belongs to your account.");
                    }
                    statusId = status["id"]!.GetValue<string>();
                }
                using var request = new HttpRequestMessage(HttpMethod.Delete, $"{server}/api/v1/statuses/{Uri.EscapeDataString(statusId)}");
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                using var response = await http.CreateClient(PublicHttp.ClientName).SendPublicAsync(request, cancellationToken);
                if (!response.IsSuccessStatusCode && response.StatusCode != HttpStatusCode.NotFound)
                {
                    throw new HttpRequestException($"Mastodon returned HTTP {(int)response.StatusCode}.", null, response.StatusCode);
                }
            }
            catch (HttpRequestException exception)
            {
                logger.LogWarning(exception, "Could not delete Mastodon status for comment {CommentId}", commentId);
                throw new DiscussionException(StatusCodes.Status502BadGateway, "Could not delete your Mastodon post. Please try again.");
            }

            connection.Execute("UPDATE comments SET status='deleted', content='' WHERE id=@Id", comment);
            return;
        }

        database.Transaction((connection, transaction) =>
        {
            var comment = connection.QuerySingleOrDefault<CommentRow>(
                "SELECT * FROM comments WHERE id=@commentId AND owner=@Id AND status<>'deleted'",
                new { commentId, user.Id }, transaction)
                ?? throw new DiscussionException(StatusCodes.Status404NotFound, "Comment not found.");
            if (comment.Status == CommentStatus.Visible)
            {
                Database.Queue(connection, transaction, "delete", comment.Id);
            }

            connection.Execute("UPDATE comments SET status='deleted', content='' WHERE id=@Id", comment, transaction);
        });
    }

    /// <inheritdoc/>
    public async Task LikeAsync(UserRow user, string threadId, bool liked, CancellationToken cancellationToken)
    {
        var thread = Thread(threadId);
        var actor = LikeActor(user);
        if (TryMastodonServer(user, out var server))
        {
            await _mastodonWriteLock.WaitAsync(cancellationToken);
            try
            {
                await LikeViaMastodonAsync(user, thread, liked, actor, server, cancellationToken);
            }
            finally
            {
                _mastodonWriteLock.Release();
            }
            return;
        }

        database.Transaction((connection, transaction) =>
        {
            var existing = connection.QuerySingleOrDefault<(string Activity, string? Target)>(
                "SELECT activity, target FROM likes WHERE thread=@Id AND actor=@actor", new { thread.Id, actor }, transaction);
            if (liked && existing.Activity is null)
            {
                var activity = $"{actor}#like-{Guid.NewGuid()}";
                connection.Execute("INSERT INTO likes (thread, actor, activity, target) VALUES (@Id, @actor, @activity, @Legacy)", new { thread.Id, actor, activity, thread.Legacy }, transaction);
                Database.Queue(connection, transaction, "like", Payload(user, thread, activity, thread.Legacy));
            }
            else if (!liked && existing.Activity is not null)
            {
                connection.Execute("DELETE FROM likes WHERE thread=@Id AND actor=@actor", new { thread.Id, actor }, transaction);
                Database.Queue(connection, transaction, "unlike", Payload(user, thread, existing.Activity, existing.Target ?? documents.RootUrl(thread.Id)));
            }
        });
    }

    /// <inheritdoc/>
    public async Task<long> LikeCommentAsync(UserRow user, string commentId, bool liked, CancellationToken cancellationToken)
    {
        var actor = LikeActor(user);
        if (TryMastodonServer(user, out var server))
        {
            await _mastodonWriteLock.WaitAsync(cancellationToken);
            try
            {
                await LikeCommentViaMastodonAsync(user, commentId, liked, actor, server, cancellationToken);
            }
            finally
            {
                _mastodonWriteLock.Release();
            }
        }
        else
        {
            database.Transaction((connection, transaction) =>
            {
                var comment = connection.QuerySingleOrDefault<CommentRow>(
                "SELECT * FROM comments WHERE id=@commentId AND status='visible'", new { commentId }, transaction)
                ?? throw new DiscussionException(StatusCodes.Status404NotFound, "Comment not found.");
                var existing = connection.QuerySingleOrDefault<(string Activity, string Target)>(
                "SELECT activity, target FROM comment_likes WHERE comment=@commentId AND actor=@actor", new { commentId, actor }, transaction);
                if (liked && existing.Activity is null)
                {
                    var target = comment.Remote ?? documents.NoteUrl(comment.Id);
                    var activity = $"{actor}#like-{Guid.NewGuid()}";
                    connection.Execute("INSERT INTO comment_likes(comment, actor, activity, target) VALUES (@commentId, @actor, @activity, @target)",
                        new { commentId, actor, activity, target }, transaction);
                    Database.Queue(connection, transaction, "like", CommentLikePayload(user, comment, activity, target));
                }
                else if (!liked && existing.Activity is not null)
                {
                    connection.Execute("DELETE FROM comment_likes WHERE comment=@commentId AND actor=@actor", new { commentId, actor }, transaction);
                    Database.Queue(connection, transaction, "unlike", CommentLikePayload(user, comment, existing.Activity, existing.Target));
                }
            });
        }

        using var countConnection = database.Open();
        return countConnection.ExecuteScalar<long>("SELECT COUNT(*) FROM comment_likes WHERE comment=@commentId", new { commentId });
    }

    private async Task LikeCommentViaMastodonAsync(
        UserRow user, string commentId, bool liked, string actor, string server, CancellationToken cancellationToken)
    {
        CommentRow comment;
        (string Activity, string? RemoteId) existing;
        using (var connection = database.Open())
        {
            comment = connection.QuerySingleOrDefault<CommentRow>(
                "SELECT * FROM comments WHERE id=@commentId AND status='visible'", new { commentId })
                ?? throw new DiscussionException(StatusCodes.Status404NotFound, "Comment not found.");
            existing = connection.QuerySingleOrDefault<(string Activity, string? RemoteId)>(
                "SELECT activity, remoteid FROM comment_likes WHERE comment=@commentId AND actor=@actor", new { commentId, actor });
        }

        if (liked == (existing.Activity is not null))
        {
            return;
        }

        var token = MastodonToken(user);
        var target = comment.Remote ?? documents.NoteUrl(comment.Id);
        string statusId;
        try
        {
            statusId = existing.RemoteId ?? (await ResolveMastodonStatusAsync(server, token, target, cancellationToken))["id"]!.GetValue<string>();
        }
        catch (HttpRequestException exception)
        {
            logger.LogWarning(exception, "Could not resolve comment {CommentId} on Mastodon", commentId);
            throw new DiscussionException(StatusCodes.Status502BadGateway, "Could not find this comment on your Mastodon server. Please try again.");
        }
        await MastodonFavouriteAsync(server, token, statusId, liked, cancellationToken);
        database.Transaction((connection, transaction) =>
        {
            if (liked)
            {
                var activity = $"{actor}#mastodon-like-{Guid.NewGuid()}";
                connection.Execute("""
                    INSERT INTO comment_likes(comment, actor, activity, target, remoteid)
                    VALUES (@commentId, @actor, @activity, @target, @statusId)
                    ON CONFLICT(comment, actor) DO UPDATE SET remoteid=excluded.remoteid
                    """, new { commentId, actor, activity, target, statusId }, transaction);
            }
            else
            {
                connection.Execute("DELETE FROM comment_likes WHERE comment=@commentId AND actor=@actor", new { commentId, actor }, transaction);
            }
        });
    }

    private async Task<(CommentCreatedResponse Comment, bool Created)> CommentViaMastodonAsync(
        UserRow user,
        ThreadRow thread,
        CreateCommentRequest request,
        string content,
        string server,
        CancellationToken cancellationToken)
    {
        await _mastodonWriteLock.WaitAsync(cancellationToken);
        try
        {
            return await CommentViaMastodonLockedAsync(user, thread, request, content, server, cancellationToken);
        }
        finally
        {
            _mastodonWriteLock.Release();
        }
    }

    private async Task<(CommentCreatedResponse Comment, bool Created)> CommentViaMastodonLockedAsync(
        UserRow user,
        ThreadRow thread,
        CreateCommentRequest request,
        string content,
        string server,
        CancellationToken cancellationToken)
    {
        var existing = database.Transaction((connection, transaction) =>
            connection.QuerySingleOrDefault<CommentRow>(
                "SELECT * FROM comments WHERE owner=@owner AND request=@Request",
                new { owner = user.Id, request.Request },
                transaction));
        if (existing is not null)
        {
            if (existing.Thread != thread.Id || existing.Content != content || existing.ParentId != request.ParentId)
            {
                throw new DiscussionException(StatusCodes.Status409Conflict, "This request was already used for a different comment.");
            }

            return (new CommentCreatedResponse(existing.Id, existing.Status == CommentStatus.Pending, existing.Remote), false);
        }

        CommentRow? parent;
        using (var connection = database.Open())
        {
            parent = Parent(connection, null, thread.Id, request.ParentId);
        }
        var targetUrl = parent is null ? thread.Legacy : parent.Remote ?? documents.NoteUrl(parent.Id);
        var token = MastodonToken(user);
        var target = await ResolveMastodonStatusAsync(server, token, targetUrl, cancellationToken);
        var mentions = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { MastodonMention(target, server) };
        if (parent is not null)
        {
            var blog = await ResolveMastodonStatusAsync(server, token, thread.Legacy, cancellationToken);
            mentions.Add(MastodonMention(blog, server));
        }
        var text = request.Content.Trim();
        foreach (var mention in mentions)
        {
            if (!Regex.IsMatch(text, $@"(?<!\w)@{Regex.Escape(mention)}(?![\w@.-])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            {
                text = $"@{mention} {text}";
            }
        }

        var (remote, remoteId, remoteActor) = await PublishMastodonReplyAsync(
            user, server, token, target["id"]!.GetValue<string>(), text, Database.Hash($"{user.Id}:{request.Request}"), cancellationToken);

        return database.Transaction((connection, transaction) =>
        {
            var duplicate = connection.QuerySingleOrDefault<CommentRow>(
                "SELECT * FROM comments WHERE owner=@owner AND request=@Request",
                new { owner = user.Id, request.Request },
                transaction);
            if (duplicate is not null)
            {
                if (duplicate.Thread != thread.Id || duplicate.Content != content || duplicate.ParentId != request.ParentId)
                {
                    throw new DiscussionException(StatusCodes.Status409Conflict, "This request was already used for a different comment.");
                }

                return (new CommentCreatedResponse(duplicate.Id, duplicate.Status == CommentStatus.Pending, duplicate.Remote), false);
            }

            var imported = connection.QuerySingleOrDefault<CommentRow>(
                "SELECT * FROM comments WHERE remote=@remote", new { remote }, transaction);
            if (imported is not null)
            {
                if (imported.Thread != thread.Id || imported.Actor != remoteActor || imported.Status == CommentStatus.Deleted ||
                    (imported.Owner is not null && imported.Owner != user.Id))
                {
                    throw new DiscussionException(StatusCodes.Status409Conflict, "The Mastodon post could not be linked to this conversation.");
                }

                connection.Execute("""
                    UPDATE comments SET owner=@owner, request=@request, remoteid=@remoteId, parentid=@parentId, replyto=@targetUrl WHERE id=@Id
                    """, new { owner = user.Id, request = request.Request, remoteId, imported.Id, parentId = parent?.Id, targetUrl }, transaction);
                return (new CommentCreatedResponse(imported.Id, imported.Status == CommentStatus.Pending, remote), true);
            }

            var id = Guid.NewGuid().ToString();
            var status = _options.Moderated ? CommentStatus.Pending : CommentStatus.Visible;
            connection.Execute("""
                INSERT INTO comments (id, thread, owner, actor, name, profile, content, published, status, remote, remoteid, request, replyto, parentid)
                VALUES (@id, @thread, @owner, @actor, @Name, @Profile, @content, @published, @status, @remote, @remoteId, @Request, @replyTo, @parentId)
                """,
                new
                {
                    id,
                    thread = thread.Id,
                    owner = user.Id,
                    actor = remoteActor,
                    user.Name,
                    user.Profile,
                    content,
                    published = database.Time.GetUtcNow().ToString("O"),
                    status,
                    remote,
                    remoteId,
                    request.Request,
                    replyTo = targetUrl,
                    parentId = parent?.Id,
                },
                transaction);
            if (!_options.Moderated)
            {
                Database.Queue(connection, transaction, "announce", id);
            }

            return (new CommentCreatedResponse(id, status == CommentStatus.Pending, remote), true);
        });
    }

    private static CommentRow? Parent(IDbConnection connection, IDbTransaction? transaction, string threadId, string? parentId)
    {
        if (parentId is null) return null;
        return connection.QuerySingleOrDefault<CommentRow>("""
            SELECT * FROM comments WHERE id=@parentId AND thread=@threadId
              AND parentid IS NULL AND status='visible'
            """, new { parentId, threadId }, transaction)
            ?? throw new DiscussionException(StatusCodes.Status404NotFound, "This comment is not available for replies.");
    }

    private static string MastodonMention(JsonObject status, string server)
    {
        var account = status["account"]?["acct"]?.GetValue<string>();
        if (account is null || !Regex.IsMatch(account, @"^[A-Za-z0-9_]+(?:@[A-Za-z0-9.-]+)?$"))
        {
            throw new DiscussionException(StatusCodes.Status502BadGateway, "Could not identify the Mastodon account for this reply.");
        }
        return account.Contains('@') ? account : $"{account}@{new Uri(server).Host}";
    }

    private async Task LikeViaMastodonAsync(
        UserRow user,
        ThreadRow thread,
        bool liked,
        string actor,
        string server,
        CancellationToken cancellationToken)
    {
        var token = MastodonToken(user);
        var existing = database.Transaction((connection, transaction) =>
            connection.QuerySingleOrDefault<(string Activity, string? Target)>(
                "SELECT activity, target FROM likes WHERE thread=@Id AND actor=@actor",
                new { thread.Id, actor },
                transaction));
        if (liked && existing.Activity is null)
        {
            var statusId = (await ResolveMastodonStatusAsync(server, token, thread.Legacy, cancellationToken))["id"]!.GetValue<string>();
            await MastodonFavouriteAsync(server, token, statusId, true, cancellationToken);
            database.Transaction((connection, transaction) =>
            {
                var activity = $"{actor}#mastodon-like-{statusId}";
                connection.Execute(
                    "INSERT INTO likes (thread, actor, activity, target) VALUES (@Id, @actor, @activity, @target)",
                    new { thread.Id, actor, activity, target = statusId },
                    transaction);
            });
        }
        else if (!liked && existing.Activity is not null)
        {
            var statusId = existing.Target ?? (await ResolveMastodonStatusAsync(server, token, thread.Legacy, cancellationToken))["id"]!.GetValue<string>();
            await MastodonFavouriteAsync(server, token, statusId, false, cancellationToken);
            database.Transaction((connection, transaction) =>
            {
                connection.Execute("DELETE FROM likes WHERE thread=@Id AND actor=@actor", new { thread.Id, actor }, transaction);
            });
        }
    }

    private async Task<JsonObject> ResolveMastodonStatusAsync(
        string server,
        string token,
        string url,
        CancellationToken cancellationToken)
    {
        var client = http.CreateClient(PublicHttp.ClientName);
        var search = await client.GetJsonAsync(
            $"{server}/api/v2/search?type=statuses&resolve=true&limit=1&q={Uri.EscapeDataString(url)}",
            token,
            cancellationToken);
        var status = search["statuses"]?.AsArray().FirstOrDefault() as JsonObject;
        var id = status?["id"]?.GetValue<string>();
        var uri = status?["uri"]?.GetValue<string>();
        var webUrl = status?["url"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(id) ||
            (!string.Equals(uri, url, StringComparison.Ordinal) && !string.Equals(webUrl, url, StringComparison.Ordinal)))
        {
            throw new DiscussionException(
                StatusCodes.Status502BadGateway,
                "Could not find this post on your Mastodon server. Open the post there and try again.");
        }

        return status!;
    }

    private async Task<(string Url, string Id, string Actor)> PublishMastodonReplyAsync(
        UserRow user,
        string server,
        string token,
        string replyToId,
        string text,
        string idempotencyKey,
        CancellationToken cancellationToken)
    {
        Dictionary<string, string> form = new()
        {
            ["status"] = text,
            ["in_reply_to_id"] = replyToId,
            ["visibility"] = "public",
        };
        var result = await MastodonPostAsync(server, token, "/api/v1/statuses", form, cancellationToken, idempotencyKey);
        var url = result["uri"]?.GetValue<string>() ?? result["url"]?.GetValue<string>();
        var id = result["id"]?.GetValue<string>();
        var account = result["account"] as JsonObject;
        var accountId = account?["id"]?.GetValue<string>();
        var actor = account?["uri"]?.GetValue<string>() ?? user.RemoteActor ?? user.Profile;
        if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(id))
        {
            throw new DiscussionException(StatusCodes.Status502BadGateway, "Mastodon did not return the posted comment's ID and URL.");
        }

        if (actor is null || (accountId is not null && accountId != user.Subject))
        {
            throw new DiscussionException(StatusCodes.Status502BadGateway, "Mastodon returned a post from an unexpected account.");
        }

        return (PublicHttp.RequireHttps(url).AbsoluteUri, id, PublicHttp.RequireHttps(actor).AbsoluteUri);
    }

    private async Task MastodonFavouriteAsync(
        string server,
        string token,
        string statusId,
        bool liked,
        CancellationToken cancellationToken) =>
        await MastodonPostAsync(
            server,
            token,
            liked ? $"/api/v1/statuses/{Uri.EscapeDataString(statusId)}/favourite" : $"/api/v1/statuses/{Uri.EscapeDataString(statusId)}/unfavourite",
            null,
            cancellationToken);

    private async Task<JsonObject> MastodonPostAsync(
        string server,
        string token,
        string path,
        Dictionary<string, string>? form,
        CancellationToken cancellationToken,
        string? idempotencyKey = null)
    {
        var client = http.CreateClient(PublicHttp.ClientName);
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{server}{path}");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (idempotencyKey is not null)
        {
            request.Headers.Add("Idempotency-Key", idempotencyKey);
        }
        if (form is not null)
        {
            request.Content = new FormUrlEncodedContent(form);
        }

        try
        {
            using var response = await client.SendPublicAsync(request, cancellationToken);
            return await PublicHttp.ReadJsonAsync(response, cancellationToken);
        }
        catch (HttpRequestException exception)
        {
            logger.LogWarning(exception, "Mastodon API call failed for {Path}", path);
            throw new DiscussionException(StatusCodes.Status502BadGateway, "Mastodon rejected this action. Please try again.");
        }
    }

    private string LikeActor(UserRow user) =>
        TryMastodonServer(user, out _) ? user.RemoteActor ?? user.Profile ?? documents.ActorUrl(user.Id) : documents.ActorUrl(user.Id);

    private static bool TryMastodonServer(UserRow user, out string server)
    {
        const string prefix = "mastodon:";
        if (!user.Provider.StartsWith(prefix, StringComparison.Ordinal))
        {
            server = "";
            return false;
        }

        server = user.Provider[prefix.Length..];
        return Uri.TryCreate(server, UriKind.Absolute, out _);
    }

    private string MastodonToken(UserRow user) =>
        database.GetTemporary<string>(MastodonTokenKind, user.Id)
        ?? throw new DiscussionException(StatusCodes.Status401Unauthorized, "Your Mastodon session expired. Please sign in again.");

    /// <inheritdoc/>
    public async Task<bool> ImportAsync(string threadId, CancellationToken cancellationToken)
    {
        var thread = Thread(threadId);
        if (thread.Kind != "blog")
        {
            throw new DiscussionException(StatusCodes.Status400BadRequest,
                "Checking earlier replies is currently available only for blog articles.");
        }
        await _importLock.WaitAsync(cancellationToken);
        try
        {
            if (database.GetTemporary<bool>("imported", thread.Id))
            {
                return false;
            }

            await federation.ImportLegacyAsync(thread, cancellationToken);
            database.SetTemporary("imported", thread.Id, true, TimeSpan.FromMinutes(1));
            using var connection = database.Open();
            connection.Execute("UPDATE threads SET replies_checked=@now WHERE id=@Id", new { now = database.Now, thread.Id });
            return true;
        }
        catch (Exception exception) when (exception is not OperationCanceledException and not DiscussionException)
        {
            logger.LogError(exception, "Could not import earlier Fediverse replies for {Thread}", thread.Id);
            throw new DiscussionException(StatusCodes.Status502BadGateway, "Earlier replies could not be loaded. Please try again later.");
        }
        finally
        {
            _importLock.Release();
        }
    }

    /// <summary>Validates the generated article manifest and stores its articles.</summary>
    /// <param name="database">The database.</param>
    /// <param name="blogOrigin">The blog origin every article must use.</param>
    /// <param name="manifest">The manifest JSON.</param>
    /// <exception cref="InvalidOperationException">Thrown when the manifest is invalid.</exception>
    /// <returns>The number of articles stored.</returns>
    public static int LoadPosts(Database database, string blogOrigin, string manifest)
    {
        var posts = JsonSerializer.Deserialize<ManifestPost[]>(manifest, new JsonSerializerOptions(JsonSerializerDefaults.Web))
            ?? throw new InvalidOperationException("Post manifest must be an array.");
        database.Transaction((connection, transaction) =>
        {
            foreach (var post in posts)
            {
                if (post.Id is null || !System.Text.RegularExpressions.Regex.IsMatch(post.Id, "^[a-f0-9]{32}$") ||
                    !Uri.TryCreate(post.Url, UriKind.Absolute, out var url) ||
                    url.GetLeftPart(UriPartial.Authority) != blogOrigin || url.Query.Length > 0 || url.Fragment.Length > 0 ||
                    url.UserInfo.Length > 0 || post.Legacy != $"{blogOrigin}/socialweb/notes/{post.Id}" ||
                    string.IsNullOrWhiteSpace(post.Title) || !DateTimeOffset.TryParse(post.Published, out var published))
                {
                    throw new InvalidOperationException($"Post manifest contains an invalid article: {post.Id}.");
                }

                var tags = post.Tags is { Length: > 0 }
                    ? JsonSerializer.Serialize(post.Tags
                        .Where(tag => !string.IsNullOrWhiteSpace(tag.Name) &&
                            Uri.TryCreate(tag.Url, UriKind.Absolute, out var tagUrl) &&
                            tagUrl.GetLeftPart(UriPartial.Authority) == blogOrigin)
                        .Select(tag => new TagLink(tag.Name!.Trim(), tag.Url!)))
                    : null;
                var cover = Uri.TryCreate(post.Cover, UriKind.Absolute, out var coverUrl) && coverUrl.Scheme == Uri.UriSchemeHttps
                    ? coverUrl.AbsoluteUri
                    : null;
                var summary = string.IsNullOrWhiteSpace(post.Summary) ? null : post.Summary.Trim();
                connection.Execute("""
                    INSERT INTO threads (id, url, title, published, legacy, summary, cover, tags)
                    VALUES (@Id, @Url, @Title, @published, @Legacy, @summary, @cover, @tags)
                    ON CONFLICT(id) DO UPDATE SET url=excluded.url, title=excluded.title,
                      published=excluded.published, legacy=excluded.legacy, summary=excluded.summary,
                      cover=excluded.cover, tags=excluded.tags
                    """,
                    new
                    {
                        post.Id,
                        post.Url,
                        post.Title,
                        published = published.ToUniversalTime().ToString("O"),
                        post.Legacy,
                        summary = summary?.Length > 500 ? summary[..500] : summary,
                        cover,
                        tags,
                    },
                    transaction);
            }
        });
        return posts.Length;
    }

    private static string Payload(UserRow user, ThreadRow thread, string activity, string target) =>
        JsonSerializer.Serialize(new { owner = user.Id, thread = thread.Id, activity, target });

    private static string CommentLikePayload(UserRow user, CommentRow comment, string activity, string target) =>
        JsonSerializer.Serialize(new { owner = user.Id, thread = comment.Thread, comment = comment.Id, recipient = comment.Actor, activity, target });

    private sealed record ManifestPost(
        string? Id,
        string? Url,
        string? Title,
        string? Published,
        string? Legacy,
        string? Summary = null,
        string? Cover = null,
        ManifestTag[]? Tags = null);

    private sealed record ManifestTag(string? Name, string? Url);
}
