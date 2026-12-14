using System.Data;
using Dapper;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;
using Petrio.Contracts;
using Petrio.Data;

namespace Petrio.Services;

/// <summary>Reviews comments and blocks authors.</summary>
public interface IModerationService
{
    /// <summary>Counts comments, blocks and federation health.</summary>
    /// <returns>The summary.</returns>
    ModerationSummaryResponse Summary();

    /// <summary>Lists comments by status, newest first.</summary>
    /// <param name="status"><c>pending</c> or <c>visible</c>.</param>
    /// <param name="offset">The number of comments to skip.</param>
    /// <returns>A page of comments.</returns>
    ModerationCommentListResponse Comments(string status, int offset);

    /// <summary>Publishes a pending comment and queues its federation.</summary>
    /// <param name="id">The comment ID.</param>
    /// <exception cref="DiscussionException">Thrown when the comment is missing or not pending.</exception>
    void Approve(string id);

    /// <summary>Removes a comment and queues a federated deletion for local ones.</summary>
    /// <param name="id">The comment ID.</param>
    /// <exception cref="DiscussionException">Thrown when the comment is missing.</exception>
    void Remove(string id);

    /// <summary>Removes all of an author's comments, likes and follows and rejects future ones.</summary>
    /// <param name="id">A comment by the author.</param>
    /// <exception cref="DiscussionException">Thrown when the comment is missing.</exception>
    void Block(string id);

    /// <summary>Lists blocked authors.</summary>
    /// <returns>The blocked authors.</returns>
    IReadOnlyList<BlockedAuthorResponse> Blocked();

    /// <summary>Allows a blocked author to participate again.</summary>
    /// <param name="actor">The author's actor URL.</param>
    void Unblock(string actor);
}

/// <inheritdoc cref="IModerationService"/>
public sealed class ModerationService(Database database, IOptions<PetrioOptions> options) : IModerationService
{
    private const int PageSize = 30;

    /// <inheritdoc/>
    public ModerationSummaryResponse Summary()
    {
        using var connection = database.Open();
        return connection.QuerySingle<ModerationSummaryResponse>("""
            SELECT
              (SELECT COUNT(*) FROM comments WHERE status='pending') AS Pending,
              (SELECT COUNT(*) FROM comments WHERE status='visible') AS Published,
              (SELECT COUNT(*) FROM blocked_actors) AS Blocked,
              (SELECT COUNT(*) FROM threads) AS Articles,
              (SELECT COUNT(*) FROM jobs) + (SELECT COUNT(*) FROM deliveries WHERE failed=0) AS Queued,
              (SELECT COUNT(*) FROM deliveries WHERE failed=1) AS Failed
            """);
    }

    /// <inheritdoc/>
    public ModerationCommentListResponse Comments(string status, int offset)
    {
        if (status is not (CommentStatus.Pending or CommentStatus.Visible) || offset is < 0 or > 100_000)
        {
            throw new DiscussionException(StatusCodes.Status400BadRequest, "Choose pending or published comments.");
        }

        using var connection = database.Open();
        var rows = connection.Query<CommentRow>("""
            SELECT c.*, u.provider AS OwnerProvider, t.title AS ThreadTitle, t.url AS ThreadUrl
            FROM comments c JOIN threads t ON t.id=c.thread LEFT JOIN users u ON u.id=c.owner
            WHERE c.status=@status ORDER BY c.published DESC, c.id LIMIT @limit OFFSET @offset
            """, new { status, limit = PageSize + 1, offset }).ToList();
        return new ModerationCommentListResponse(
            [.. rows.Take(PageSize).Select(row => new ModerationCommentResponse(
                row.Id,
                row.Name,
                row.Profile,
                row.Via,
                row.Content,
                DateTimeOffset.Parse(row.Published),
                row.Status,
                row.ThreadTitle ?? "",
                row.ThreadUrl ?? options.Value.BlogOrigin,
                row.Remote ?? (row.Status == CommentStatus.Visible ? $"{options.Value.Origin}/ap/notes/{row.Id}" : null)))],
            rows.Count > PageSize ? offset + PageSize : null);
    }

    /// <inheritdoc/>
    public void Approve(string id) => database.Transaction((connection, transaction) =>
    {
        var comment = Find(connection, transaction, id);
        if (comment.Status != CommentStatus.Pending)
        {
            throw new DiscussionException(StatusCodes.Status409Conflict, "Only comments waiting for review can be approved.");
        }

        connection.Execute("UPDATE comments SET status='visible' WHERE id=@Id", comment, transaction);
        if (comment.Owner is not null && comment.Remote is null)
        {
            Database.Queue(connection, transaction, "comment", comment.Id);
        }

        Database.Queue(connection, transaction, "announce", comment.Id);
    });

    /// <inheritdoc/>
    public void Remove(string id) => database.Transaction((connection, transaction) =>
        Delete(connection, transaction, [Find(connection, transaction, id)]));

    /// <inheritdoc/>
    public void Block(string id) => database.Transaction((connection, transaction) =>
    {
        var comment = Find(connection, transaction, id);
        Delete(connection, transaction, connection.Query<CommentRow>(
            "SELECT * FROM comments WHERE actor=@Actor AND status<>'deleted'", comment, transaction));
        connection.Execute("INSERT OR IGNORE INTO blocked_actors VALUES (@Actor)", comment, transaction);
        connection.Execute("DELETE FROM likes WHERE actor=@Actor", comment, transaction);
        connection.Execute("DELETE FROM comment_likes WHERE actor=@Actor", comment, transaction);
        connection.Execute("DELETE FROM followers WHERE actor=@Actor", comment, transaction);
        connection.Execute("UPDATE users SET blocked=1 WHERE remoteactor=@Actor", comment, transaction);
        if (comment.Owner is not null)
        {
            connection.Execute("UPDATE users SET blocked=1 WHERE id=@Owner", comment, transaction);
        }
    });

    /// <inheritdoc/>
    public IReadOnlyList<BlockedAuthorResponse> Blocked()
    {
        using var connection = database.Open();
        return [.. connection.Query<BlockedAuthorResponse>("""
            SELECT b.actor AS Actor,
              COALESCE((SELECT name FROM comments WHERE actor=b.actor ORDER BY published DESC LIMIT 1), b.actor) AS Name
            FROM blocked_actors b ORDER BY Name
            """)];
    }

    /// <inheritdoc/>
    public void Unblock(string actor) => database.Transaction((connection, transaction) =>
    {
        connection.Execute("DELETE FROM blocked_actors WHERE actor=@actor", new { actor }, transaction);
        var prefix = $"{options.Value.Origin}/ap/users/";
        if (actor.StartsWith(prefix, StringComparison.Ordinal))
        {
            connection.Execute("UPDATE users SET blocked=0 WHERE id=@id", new { id = actor[prefix.Length..] }, transaction);
        }

        connection.Execute("""
            UPDATE users SET blocked=0
            WHERE remoteactor=@actor OR id IN (SELECT owner FROM comments WHERE actor=@actor AND owner IS NOT NULL)
            """, new { actor }, transaction);
    });

    private static CommentRow Find(SqliteConnection connection, IDbTransaction transaction, string id) =>
        connection.QuerySingleOrDefault<CommentRow>("SELECT * FROM comments WHERE id=@id AND status<>'deleted'", new { id }, transaction)
        ?? throw new DiscussionException(StatusCodes.Status404NotFound, "Comment not found.");

    private static void Delete(SqliteConnection connection, IDbTransaction transaction, IEnumerable<CommentRow> comments)
    {
        foreach (var comment in comments)
        {
            if (comment.Owner is not null && comment.Remote is null && comment.Status == CommentStatus.Visible)
            {
                Database.Queue(connection, transaction, "delete", comment.Id);
            }

            connection.Execute("UPDATE comments SET status='deleted', content='' WHERE id=@Id", comment, transaction);
        }
    }
}
