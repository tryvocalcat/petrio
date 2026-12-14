using System.Data;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using AngleSharp.Dom;
using Dapper;
using Petrio.Data;
using Petrio.Network;
using Ganss.Xss;
using Microsoft.Extensions.Options;

namespace Petrio.Federation;

/// <summary>Receives, stores and sends ActivityPub activities.</summary>
public interface IFederationService
{
    /// <summary>Verifies and processes a signed inbox delivery.</summary>
    /// <param name="request">The inbound request.</param>
    /// <param name="cancellationToken">Token to cancel the operation.</param>
    /// <exception cref="FederationException">Thrown when the delivery is rejected.</exception>
    Task ReceiveAsync(HttpRequest request, CancellationToken cancellationToken);

    /// <summary>Stores a public remote reply in its article's conversation.</summary>
    /// <param name="note">The remote Note.</param>
    /// <param name="sender">The verified actor who sent or authored it.</param>
    /// <param name="author">The author's actor document.</param>
    /// <param name="updating">Whether this replaces an earlier version.</param>
    /// <exception cref="RemoteCommentRejectedException">Thrown when the Note cannot join a conversation.</exception>
    void Ingest(JsonObject note, string sender, JsonObject author, bool updating);

    /// <summary>Imports public replies from an article's static legacy reply collection.</summary>
    /// <param name="thread">The article.</param>
    /// <param name="cancellationToken">Token to cancel the operation.</param>
    Task ImportLegacyAsync(ThreadRow thread, CancellationToken cancellationToken);

    /// <summary>Turns queued jobs into deliveries, then attempts due deliveries.</summary>
    /// <param name="cancellationToken">Token to cancel the operation.</param>
    Task DrainAsync(CancellationToken cancellationToken);
}

/// <inheritdoc cref="IFederationService"/>
public sealed class FederationService : IFederationService
{
    private const int MaxInboxBytes = 256 * 1024;
    private const int MaxAttempts = 12;
    private static readonly int[] PermanentFailures = [400, 401, 403, 404, 405, 410, 422];
    private static readonly HashSet<string> PublicAudience =
        [ApJson.Public, "as:Public", "Public"];

    private readonly Database _database;
    private readonly IActivityPubDocuments _documents;
    private readonly ActorKey _key;
    private readonly IHttpClientFactory _http;
    private readonly ILogger<FederationService> _logger;
    private readonly PetrioOptions _options;
    private readonly HtmlSanitizer _sanitizer;

    /// <summary>Creates the service.</summary>
    /// <param name="database">The database.</param>
    /// <param name="documents">The local document builder.</param>
    /// <param name="key">The local actors' signing key.</param>
    /// <param name="http">The outbound client factory.</param>
    /// <param name="options">The service settings.</param>
    /// <param name="logger">The logger.</param>
    public FederationService(
        Database database,
        IActivityPubDocuments documents,
        ActorKey key,
        IHttpClientFactory http,
        IOptions<PetrioOptions> options,
        ILogger<FederationService> logger)
    {
        _database = database;
        _documents = documents;
        _key = key;
        _http = http;
        _logger = logger;
        _options = options.Value;
        _sanitizer = CreateSanitizer();
    }

    /// <inheritdoc/>
    public async Task ReceiveAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        if (request.ContentLength > MaxInboxBytes)
        {
            throw new FederationException(StatusCodes.Status413PayloadTooLarge, "Activity is too large.");
        }

        using var buffer = new MemoryStream();
        await request.Body.CopyToAsync(buffer, cancellationToken);
        if (buffer.Length > MaxInboxBytes)
        {
            throw new FederationException(StatusCodes.Status413PayloadTooLarge, "Activity is too large.");
        }

        var body = buffer.ToArray();
        var signature = HttpSignatures.Parse(request.Headers["Signature"]);
        var signingString = signature is null
            ? null
            : HttpSignatures.SigningString(request, signature, body, _database.Time.GetUtcNow());
        if (signature is null || signingString is null)
        {
            throw new FederationException(StatusCodes.Status401Unauthorized, "A valid HTTP signature is required.");
        }

        JsonObject activity;
        try
        {
            activity = JsonNode.Parse(body) as JsonObject
                ?? throw new FederationException(StatusCodes.Status400BadRequest, "Send an activity object.");
        }
        catch (System.Text.Json.JsonException)
        {
            throw new FederationException(StatusCodes.Status400BadRequest, "Send an activity object.");
        }

        var actorId = ApJson.Id(activity["actor"])
            ?? throw new FederationException(StatusCodes.Status400BadRequest, "The activity has no actor.");
        var actor = await VerifiedActorAsync(signature, signingString, cancellationToken);
        if (ApJson.Id(actor["id"]) != actorId)
        {
            throw new FederationException(StatusCodes.Status401Unauthorized, "The signature does not belong to the activity's actor.");
        }

        if (Blocked(actorId))
        {
            throw new FederationException(StatusCodes.Status403Forbidden, "This actor cannot participate.");
        }

        try
        {
            await DispatchAsync(activity, actorId, actor, cancellationToken);
        }
        catch (RemoteCommentRejectedException exception) when (!exception.Invalid)
        {
            _logger.LogInformation("Ignored activity {Activity} from {Actor}: {Reason}",
                ApJson.Id(activity["id"]), actorId, exception.Message);
        }
        catch (RemoteCommentRejectedException exception)
        {
            throw new FederationException(StatusCodes.Status400BadRequest, exception.Message);
        }
    }

    /// <inheritdoc/>
    public void Ingest(JsonObject note, string sender, JsonObject author, bool updating)
    {
        var noteId = ApJson.Id(note["id"]);
        if (noteId is null || !ApJson.IsType(note, "Note") ||
            ApJson.Ids(note["attributedTo"]).FirstOrDefault() != sender ||
            !ApJson.SameOrigin(noteId, sender) || ApJson.Id(author["id"]) != sender || Blocked(sender))
        {
            throw new RemoteCommentRejectedException("Rejected a remote comment with an invalid author or object.", invalid: true);
        }

        if (!ApJson.Ids(note["to"]).Concat(ApJson.Ids(note["cc"])).Any(PublicAudience.Contains))
        {
            throw new RemoteCommentRejectedException("Private comments cannot be published here.");
        }

        var replyTo = ApJson.Id(note["inReplyTo"]);
        var thread = _documents.ThreadFor(replyTo)
            ?? throw new RemoteCommentRejectedException("The remote comment does not belong to a blog discussion.");
        var raw = ApJson.String(note["content"]) ?? "";
        if (raw.Length > 20000 || string.IsNullOrWhiteSpace(raw))
        {
            throw new RemoteCommentRejectedException("Remote comment is empty or too long.", invalid: true);
        }

        var summary = ApJson.String(note["summary"]);
        var content = _sanitizer.Sanitize(
            (string.IsNullOrWhiteSpace(summary) ? "" : $"<p>{Html.Escape(summary)}</p>") + raw);
        var name = ApJson.String(author["name"]) is { Length: > 0 } display
            ? display
            : ApJson.String(author["preferredUsername"]) ?? "Fediverse reader";
        var status = _options.Moderated ? CommentStatus.Pending : CommentStatus.Visible;

        _database.Transaction((connection, transaction) =>
        {
            var existing = connection.QuerySingleOrDefault<CommentRow>(
                "SELECT * FROM comments WHERE remote=@noteId", new { noteId }, transaction);
            if (existing is not null)
            {
                if (updating && existing.Status != CommentStatus.Deleted && existing.Actor == sender && existing.Content != content)
                {
                    connection.Execute("UPDATE comments SET content=@content, status=@status WHERE id=@Id",
                        new { content, status, existing.Id }, transaction);
                }

                return;
            }

            var id = Database.Hash(noteId);
            var localPrefix = $"{_options.Origin}/ap/notes/";
            var localId = replyTo?.StartsWith(localPrefix, StringComparison.Ordinal) == true
                ? replyTo[localPrefix.Length..]
                : null;
            var parent = connection.QuerySingleOrDefault<CommentRow>("""
                SELECT * FROM comments WHERE thread=@thread AND
                  (remote=@replyTo OR (id=@localId AND owner IS NOT NULL))
                """, new { thread = thread.Id, replyTo, localId }, transaction);
            connection.Execute("""
                INSERT INTO comments (id, thread, actor, name, profile, content, published, status, remote, replyto, parentid)
                VALUES (@id, @thread, @sender, @name, @profile, @content, @published, @status, @noteId, @replyTo, @parentId)
                """,
                new
                {
                    id,
                    thread = thread.Id,
                    sender,
                    name = name.Length > 120 ? name[..120] : name,
                    profile = ProfileUrl(author, sender),
                    content,
                    published = DateTimeOffset.TryParse(
                        ApJson.String(note["published"]) ?? ApJson.String(note["updated"]),
                        CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeUniversal,
                        out var published)
                        ? published.ToString("O")
                        : _database.Time.GetUtcNow().ToString("O"),
                    status,
                    noteId,
                    replyTo,
                    parentId = parent?.ParentId ?? parent?.Id,
                },
                transaction);
            if (!_options.Moderated)
            {
                Database.Queue(connection, transaction, "announce", id);
            }
        });
    }

    /// <inheritdoc/>
    public async Task ImportLegacyAsync(ThreadRow thread, CancellationToken cancellationToken)
    {
        var client = Client();
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{_options.BlogOrigin}/socialweb/replies/{thread.Id}");
        request.Headers.Accept.ParseAdd("application/activity+json, application/json");
        using var response = await client.SendPublicAsync(request, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return;
        }

        var collection = await PublicHttp.ReadJsonAsync(response, cancellationToken);
        if (collection["items"] is not JsonArray items)
        {
            throw new InvalidOperationException("Earlier replies have an unsupported format.");
        }

        var failures = 0;
        foreach (var uri in items.Select(ApJson.Id).OfType<string>().Distinct())
        {
            if (uri.StartsWith($"{_options.Origin}/ap/notes/", StringComparison.Ordinal))
            {
                continue;
            }

            try
            {
                var note = await FetchObjectAsync(uri, cancellationToken);
                var author = ApJson.Ids(note["attributedTo"]).FirstOrDefault();
                if (!ApJson.IsType(note, "Note") || ApJson.Id(note["inReplyTo"]) != thread.Legacy || author is null)
                {
                    throw new InvalidOperationException("A reply could not be verified.");
                }

                if (!Blocked(author))
                {
                    Ingest(note, author, await GetActorAsync(author, false, cancellationToken), updating: true);
                }
            }
            catch (RemoteCommentRejectedException exception)
            {
                _logger.LogInformation("Ignored reply {Reply}: {Reason}", uri, exception.Message);
            }
            catch (HttpRequestException exception) when (exception.StatusCode == HttpStatusCode.Gone)
            {
                using var connection = _database.Open();
                connection.Execute("UPDATE comments SET status='deleted', content='' WHERE remote=@uri AND thread=@Id",
                    new { uri, thread.Id });
            }
            catch (Exception exception) when (exception is HttpRequestException or ArgumentException or InvalidOperationException or System.Text.Json.JsonException)
            {
                failures++;
                _logger.LogWarning(exception, "Could not import reply {Reply}", uri);
            }
        }

        if (failures > 0)
        {
            throw new InvalidOperationException($"{failures} replies could not be imported.");
        }
    }

    /// <inheritdoc/>
    public async Task DrainAsync(CancellationToken cancellationToken)
    {
        List<JobRow> jobs;
        using (var connection = _database.Open())
        {
            jobs = [.. connection.Query<JobRow>(
                "SELECT * FROM jobs WHERE next<=@now ORDER BY id LIMIT 20", new { now = _database.Now })];
        }

        foreach (var job in jobs)
        {
            try
            {
                await PublishAsync(job, cancellationToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                _logger.LogError(exception, "Federation job {Job} ({Kind}) could not be prepared", job.Id, job.Kind);
                using var connection = _database.Open();
                connection.Execute(
                    "UPDATE jobs SET attempts=attempts+1, error=@error, next=@next WHERE id=@Id",
                    new { error = exception.Message, next = _database.Now + Backoff(job.Attempts), job.Id });
            }
        }

        List<DeliveryRow> deliveries;
        using (var connection = _database.Open())
        {
            deliveries = [.. connection.Query<DeliveryRow>(
                "SELECT * FROM deliveries WHERE failed=0 AND next<=@now ORDER BY id LIMIT 50", new { now = _database.Now })];
        }

        foreach (var delivery in deliveries)
        {
            await DeliverAsync(delivery, cancellationToken);
        }
    }

    private async Task DispatchAsync(JsonObject activity, string actorId, JsonObject actor, CancellationToken cancellationToken)
    {
        var activityId = ApJson.Id(activity["id"]);
        var objectId = ApJson.Id(activity["object"]);
        switch (ApJson.Ids(activity["type"]).FirstOrDefault())
        {
            case "Follow":
                Follow(activity, activityId, objectId, actorId, actor);
                break;
            case "Create" or "Update":
                var updating = ApJson.IsType(activity, "Update");
                if (updating && objectId == actorId)
                {
                    _database.DeleteTemporary("actor", Database.Hash(actorId));
                    break;
                }

                var note = activity["object"] as JsonObject;
                if (note is null || !ApJson.SameOrigin(ApJson.Id(note["id"]), actorId))
                {
                    note = objectId is null ? null : await FetchObjectAsync(objectId, cancellationToken);
                }

                if (note is null || !ApJson.IsType(note, "Note"))
                {
                    throw new RemoteCommentRejectedException("Only Notes join a conversation.");
                }

                Ingest(note, actorId, actor, updating);
                break;
            case "Like":
                var thread = _documents.ThreadFor(objectId);
                if (activityId is null || objectId is null)
                {
                    throw new RemoteCommentRejectedException("The like does not target a blog discussion.");
                }

                using (var connection = _database.Open())
                {
                    if (thread is not null && new[] { thread.Legacy, thread.Url, _documents.RootUrl(thread.Id) }.Contains(objectId))
                    {
                        connection.Execute("INSERT OR IGNORE INTO likes (thread, actor, activity, target) VALUES (@Id, @actorId, @activityId, @objectId)",
                            new { thread.Id, actorId, activityId, objectId });
                    }
                    else
                    {
                        using var transaction = connection.BeginTransaction();
                        var comment = connection.QuerySingleOrDefault<string>("""
                            SELECT id FROM comments WHERE status='visible'
                            AND (remote=@objectId OR (remote IS NULL AND @prefix || id=@objectId)) LIMIT 1
                            """, new { objectId, prefix = $"{_options.Origin}/ap/notes/" }, transaction);
                        if (comment is null)
                        {
                            throw new RemoteCommentRejectedException("The like does not target a visible comment.");
                        }

                        connection.Execute("""
                            INSERT OR IGNORE INTO comment_likes(comment, actor, activity, target)
                            VALUES (@comment, @actorId, @activityId, @objectId);
                            UPDATE comment_likes SET activity=@activityId
                            WHERE comment=@comment AND actor=@actorId
                            AND NOT EXISTS (
                              SELECT 1 FROM comment_likes WHERE activity=@activityId AND (comment<>@comment OR actor<>@actorId)
                            );
                            """, new { comment, actorId, activityId, objectId }, transaction);
                        transaction.Commit();
                    }
                }

                break;
            case "Undo":
                using (var connection = _database.Open())
                {
                    connection.Execute("DELETE FROM likes WHERE actor=@actorId AND activity=@objectId", new { actorId, objectId });
                    connection.Execute("DELETE FROM comment_likes WHERE actor=@actorId AND activity=@objectId", new { actorId, objectId });
                    connection.Execute("DELETE FROM followers WHERE actor=@actorId AND follow=@objectId", new { actorId, objectId });
                }

                break;
            case "Delete":
                _database.Transaction((connection, transaction) =>
                {
                    if (objectId == actorId)
                    {
                        connection.Execute(
                            "UPDATE comments SET status='deleted', content='' WHERE actor=@actorId AND remote IS NOT NULL",
                            new { actorId }, transaction);
                        connection.Execute("DELETE FROM likes WHERE actor=@actorId", new { actorId }, transaction);
                        connection.Execute("DELETE FROM comment_likes WHERE actor=@actorId", new { actorId }, transaction);
                        connection.Execute("DELETE FROM followers WHERE actor=@actorId", new { actorId }, transaction);
                        return;
                    }

                    connection.Execute(
                        "UPDATE comments SET status='deleted', content='' WHERE actor=@actorId AND remote=@objectId",
                        new { actorId, objectId }, transaction);
                });
                break;
            default:
                _logger.LogDebug("Ignored {Type} activity from {Actor}", activity["type"], actorId);
                break;
        }
    }

    private void Follow(JsonObject activity, string? activityId, string? objectId, string actorId, JsonObject actor)
    {
        var prefix = $"{_options.Origin}/ap/users/";
        var identifier = objectId is not null && objectId.StartsWith(prefix, StringComparison.Ordinal)
            ? objectId[prefix.Length..]
            : null;
        if (identifier is null || activityId is null || _documents.Actor(identifier) is null)
        {
            throw new RemoteCommentRejectedException("Rejected follow request.", invalid: true);
        }

        var inbox = PublicHttp.RequireHttps(ApJson.String(actor["inbox"])).AbsoluteUri;
        var shared = (actor["endpoints"] as JsonObject)?["sharedInbox"] is { } sharedNode
            ? PublicHttp.RequireHttps(ApJson.String(sharedNode)).AbsoluteUri
            : inbox;
        var target = _documents.ActorUrl(identifier);
        var accept = new JsonObject
        {
            ["@context"] = "https://www.w3.org/ns/activitystreams",
            ["id"] = $"{target}#accept-{Database.Hash(activityId)}",
            ["type"] = "Accept",
            ["actor"] = target,
            ["object"] = activity.DeepClone(),
        };
        _database.Transaction((connection, transaction) =>
        {
            connection.Execute("INSERT OR REPLACE INTO followers VALUES (@identifier, @actorId, @activityId, @shared)",
                new { identifier, actorId, activityId, shared }, transaction);
            AddDelivery(connection, transaction, accept, identifier, inbox);
        });
    }

    private async Task PublishAsync(JobRow job, CancellationToken cancellationToken)
    {
        if (job.Kind == "root")
        {
            var root = _documents.Thread(job.Object);
            if (root is null || root.Kind != "global")
            {
                Complete(job, []);
                return;
            }
            var note = _documents.Note($"thread-{root.Id}")!;
            note.Remove("@context");
            var create = new JsonObject
            {
                ["@context"] = "https://www.w3.org/ns/activitystreams",
                ["id"] = $"{_documents.RootUrl(root.Id)}#create",
                ["type"] = "Create",
                ["actor"] = _documents.ActorUrl("global"),
                ["object"] = note,
                ["to"] = new JsonArray(ApJson.Public),
                ["cc"] = new JsonArray($"{_documents.ActorUrl("global")}/followers"),
                ["published"] = root.Published,
            };
            Complete(job, await RecipientsAsync("global", root.Id, cancellationToken), create, "global");
            return;
        }
        JsonObject activity;
        string signer;
        string threadId;
        var targetBlog = false;
        string? recipient = null;
        if (job.Kind is "comment" or "announce" or "delete")
        {
            CommentRow? comment;
            using (var connection = _database.Open())
            {
                comment = connection.QuerySingleOrDefault<CommentRow>("SELECT * FROM comments WHERE id=@Object", job);
                if (job.Kind == "comment" && comment?.ParentId is not null)
                {
                    recipient = connection.ExecuteScalar<string>(
                        "SELECT actor FROM comments WHERE id=@ParentId AND remote IS NOT NULL", comment);
                }
            }

            if (comment is null || (job.Kind != "delete" && comment.Status != CommentStatus.Visible))
            {
                Complete(job, []);
                return;
            }

            threadId = comment.Thread;
            var thread = _documents.Thread(threadId) ?? throw new InvalidOperationException("The discussion no longer exists.");
            if (job.Kind == "announce" && thread.Kind == "remote")
            {
                Complete(job, []);
                return;
            }
            targetBlog = job.Kind is "comment" or "delete" && comment.ReplyTo is not null;
            signer = job.Kind == "announce" ? thread.Kind == "global" ? "global" : "blog" : comment.Owner
                ?? throw new InvalidOperationException("A remote comment cannot be published as a local author.");
            var target = comment.Remote ?? _documents.NoteUrl(comment.Id);
            activity = job.Kind switch
            {
                "delete" => new JsonObject
                {
                    ["id"] = $"{target}#delete",
                    ["type"] = "Delete",
                    ["actor"] = comment.Actor,
                    ["object"] = new JsonObject { ["id"] = target, ["type"] = "Tombstone" },
                    ["to"] = new JsonArray(ApJson.Public),
                },
                "announce" => new JsonObject
                {
                    ["id"] = $"{_documents.ActorUrl(signer)}#announce-{comment.Id}",
                    ["type"] = "Announce",
                    ["actor"] = _documents.ActorUrl(signer),
                    ["object"] = target,
                    ["to"] = new JsonArray(ApJson.Public),
                    ["cc"] = new JsonArray($"{_documents.ActorUrl(signer)}/followers", comment.Actor),
                    ["published"] = _database.Time.GetUtcNow().ToString("O"),
                },
                _ => Create(comment),
            };
        }
        else
        {
            var payload = JsonNode.Parse(job.Object)!.AsObject();
            signer = ApJson.String(payload["owner"])!;
            threadId = ApJson.String(payload["thread"])!;
            var target = ApJson.Id(payload["target"]) ?? _documents.RootUrl(threadId);
            var commentId = ApJson.String(payload["comment"]);
            recipient = ApJson.String(payload["recipient"]);
            if (commentId is not null && job.Kind == "like")
            {
                using var connection = _database.Open();
                var likeId = ApJson.String(payload["activity"]);
                if (!connection.ExecuteScalar<bool>("""
                    SELECT EXISTS(SELECT 1 FROM comments c JOIN comment_likes l ON l.comment=c.id
                      WHERE c.id=@commentId AND c.status='visible' AND l.activity=@likeId)
                    """, new { commentId, likeId }))
                {
                    Complete(job, []);
                    return;
                }
            }

            targetBlog = commentId is null && target != _documents.RootUrl(threadId);
            var thread = _documents.Thread(threadId) ?? throw new InvalidOperationException("The discussion no longer exists.");
            var rootActor = thread.Kind == "blog"
                ? targetBlog ? _options.BlogActor : _documents.ActorUrl("blog")
                : thread.RootActor;
            var like = new JsonObject
            {
                ["id"] = ApJson.String(payload["activity"]),
                ["type"] = "Like",
                ["actor"] = _documents.ActorUrl(signer),
                ["object"] = target,
                ["to"] = new JsonArray(ApJson.Public),
                ["cc"] = new JsonArray(recipient ?? rootActor),
            };
            activity = job.Kind == "like" ? like : new JsonObject
            {
                ["id"] = $"{ApJson.String(payload["activity"])}#undo",
                ["type"] = "Undo",
                ["actor"] = _documents.ActorUrl(signer),
                ["object"] = like,
                ["to"] = new JsonArray(ApJson.Public),
                ["cc"] = new JsonArray(recipient ?? rootActor),
            };
        }

        activity["@context"] = "https://www.w3.org/ns/activitystreams";
        var recipients = await RecipientsAsync(signer, threadId, cancellationToken);
        var targetThread = _documents.Thread(threadId) ?? throw new InvalidOperationException("The discussion no longer exists.");
        var targetActor = targetThread.Kind == "blog" ? _options.BlogActor : targetThread.RootActor;
        if (targetBlog && targetActor is not null && !ApJson.SameOrigin(targetActor, _options.Origin) && !Blocked(targetActor))
        {
            var actor = await GetActorAsync(targetActor, false, cancellationToken);
            recipients.Add(PublicHttp.RequireHttps(ApJson.String(actor["inbox"])).AbsoluteUri);
        }
        if (recipient is not null && !recipient.StartsWith($"{_options.Origin}/ap/users/", StringComparison.Ordinal) && !Blocked(recipient))
        {
            var actor = await GetActorAsync(recipient, false, cancellationToken);
            var inbox = ApJson.String((actor["endpoints"] as JsonObject)?["sharedInbox"]) ?? ApJson.String(actor["inbox"]);
            recipients.Add(PublicHttp.RequireHttps(inbox).AbsoluteUri);
        }

        Complete(job, recipients, activity, signer);
    }

    private JsonObject Create(CommentRow comment)
    {
        var note = _documents.Note(comment.Id)!;
        note.Remove("@context");
        return new JsonObject
        {
            ["id"] = $"{note["id"]}#create",
            ["type"] = "Create",
            ["actor"] = comment.Actor,
            ["object"] = note,
            ["to"] = new JsonArray(ApJson.Public),
            ["cc"] = note["cc"]!.DeepClone(),
            ["published"] = comment.Published,
        };
    }

    private async Task<HashSet<string>> RecipientsAsync(string signer, string threadId, CancellationToken cancellationToken)
    {
        List<FollowerRow> followers;
        List<string> participants;
        using (var connection = _database.Open())
        {
            var blogThread = _documents.Thread(threadId)?.Kind == "blog";
            followers = [.. connection.Query<FollowerRow>("""
                SELECT * FROM followers WHERE (target=@signer OR (@blogThread AND target='blog'))
                AND actor NOT IN (SELECT actor FROM blocked_actors)
                """, new { signer, blogThread })];
            participants = [.. connection.Query<string>("""
                SELECT DISTINCT actor FROM comments WHERE thread=@threadId AND remote IS NOT NULL
                AND status='visible' AND actor NOT IN (SELECT actor FROM blocked_actors)
                """, new { threadId })];
        }

        HashSet<string> inboxes = [.. followers.Select(follower => follower.Inbox)];
        foreach (var participant in participants.Except(followers.Select(follower => follower.Actor)))
        {
            try
            {
                var actor = await GetActorAsync(participant, false, cancellationToken);
                var inbox = ApJson.String((actor["endpoints"] as JsonObject)?["sharedInbox"]) ?? ApJson.String(actor["inbox"]);
                inboxes.Add(PublicHttp.RequireHttps(inbox).AbsoluteUri);
            }
            catch (Exception exception) when (exception is HttpRequestException or ArgumentException or InvalidOperationException or TaskCanceledException)
            {
                _logger.LogWarning("Skipped conversation participant {Actor}: {Reason}", participant, exception.Message);
            }
        }

        inboxes.RemoveWhere(inbox => inbox.StartsWith(_options.Origin, StringComparison.Ordinal));
        return inboxes;
    }

    private void Complete(JobRow job, IEnumerable<string> inboxes, JsonObject? activity = null, string? signer = null) =>
        _database.Transaction((connection, transaction) =>
        {
            if (activity is not null && signer is not null)
            {
                foreach (var inbox in inboxes)
                {
                    AddDelivery(connection, transaction, activity, signer, inbox);
                }
            }

            connection.Execute("DELETE FROM jobs WHERE id=@Id", job, transaction);
        });

    private void AddDelivery(IDbConnection connection, IDbTransaction transaction, JsonObject activity, string signer, string inbox) =>
        connection.Execute("""
            INSERT OR IGNORE INTO deliveries (activity, signer, inbox, body, created, next)
            VALUES (@activity, @signer, @inbox, @body, @now, 0)
            """,
            new { activity = ApJson.Id(activity["id"]), signer, inbox, body = activity.ToJsonString(), now = _database.Now },
            transaction);

    private async Task DeliverAsync(DeliveryRow delivery, CancellationToken cancellationToken)
    {
        string? error;
        var permanent = false;
        try
        {
            var body = Encoding.UTF8.GetBytes(delivery.Body);
            using var request = new HttpRequestMessage(HttpMethod.Post, delivery.Inbox)
            {
                Content = new ByteArrayContent(body),
            };
            request.Content.Headers.ContentType = new("application/activity+json");
            using (var key = _key.Create())
            {
                HttpSignatures.Sign(request, $"{_documents.ActorUrl(delivery.Signer)}#main-key", key, body, _database.Time.GetUtcNow());
            }

            using var response = await Client().SendPublicAsync(request, cancellationToken);
            if (response.IsSuccessStatusCode)
            {
                using var connection = _database.Open();
                connection.Execute("DELETE FROM deliveries WHERE id=@Id", delivery);
                return;
            }

            error = $"HTTP {(int)response.StatusCode}";
            permanent = PermanentFailures.Contains((int)response.StatusCode);
        }
        catch (Exception exception) when (exception is HttpRequestException or ArgumentException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            error = exception.Message;
            permanent = exception is ArgumentException;
        }

        permanent |= delivery.Attempts + 1 >= MaxAttempts;
        _logger.LogWarning("Delivery of {Activity} to {Inbox} failed ({Error}); {Outcome}",
            delivery.Activity, delivery.Inbox, error, permanent ? "giving up" : "will retry");
        using (var connection = _database.Open())
        {
            connection.Execute(
                "UPDATE deliveries SET attempts=attempts+1, error=@error, failed=@failed, next=@next WHERE id=@Id",
                new { error, failed = permanent ? 1 : 0, next = _database.Now + Backoff(delivery.Attempts), delivery.Id });
        }
    }

    private async Task<JsonObject> VerifiedActorAsync(SignatureParameters signature, string signingString, CancellationToken cancellationToken)
    {
        foreach (var refresh in new[] { false, true })
        {
            KeyRecord key;
            try
            {
                key = await ResolveKeyAsync(signature.KeyId, refresh, cancellationToken);
            }
            catch (Exception exception) when (exception is HttpRequestException or ArgumentException or InvalidOperationException or TaskCanceledException or System.Text.Json.JsonException)
            {
                _logger.LogInformation("Could not resolve signing key {KeyId}: {Reason}", signature.KeyId, exception.Message);
                throw new FederationException(StatusCodes.Status401Unauthorized, "The signing key could not be verified.");
            }

            if (HttpSignatures.Verify(key.Pem, signingString, signature.Signature))
            {
                return await GetActorAsync(key.Owner, false, cancellationToken);
            }
        }

        throw new FederationException(StatusCodes.Status401Unauthorized, "The HTTP signature is invalid.");
    }

    private async Task<KeyRecord> ResolveKeyAsync(string keyId, bool refresh, CancellationToken cancellationToken)
    {
        var cacheKey = Database.Hash(keyId);
        if (!refresh && _database.GetTemporary<KeyRecord>("key", cacheKey) is { } cached)
        {
            return cached;
        }

        var location = PublicHttp.RequireHttps(keyId).GetLeftPart(UriPartial.Query);
        var document = await SignedGetAsync(location, cancellationToken);
        KeyRecord? record = null;
        var documentId = ApJson.Id(document["id"]);
        if (document["publicKey"] is { } keys)
        {
            var match = KeyEntries(keys).FirstOrDefault(entry => ApJson.Id(entry["id"]) == keyId);
            var owner = ApJson.Id(match?["owner"]) ?? documentId;
            if (match is not null && owner == documentId && documentId is not null &&
                ApJson.String(match["publicKeyPem"]) is { } pem)
            {
                record = new KeyRecord(documentId, pem);
                _database.SetTemporary("actor", Database.Hash(documentId), document.ToJsonString(), TimeSpan.FromDays(1));
            }
        }
        else if (ApJson.String(document["publicKeyPem"]) is { } pem && ApJson.Id(document["owner"]) is { } owner)
        {
            var actor = await GetActorAsync(owner, true, cancellationToken);
            if (KeyEntries(actor["publicKey"]).Any(entry => ApJson.Id(entry["id"]) == keyId && ApJson.String(entry["publicKeyPem"]) == pem))
            {
                record = new KeyRecord(owner, pem);
            }
        }

        if (record is null || !ApJson.SameOrigin(record.Owner, keyId))
        {
            throw new InvalidOperationException("The key is not published by its owner.");
        }

        _database.SetTemporary("key", cacheKey, record, TimeSpan.FromDays(1));
        return record;
    }

    private async Task<JsonObject> GetActorAsync(string actorId, bool refresh, CancellationToken cancellationToken)
    {
        var cacheKey = Database.Hash(actorId);
        if (!refresh && _database.GetTemporary<string>("actor", cacheKey) is { } cached)
        {
            return JsonNode.Parse(cached)!.AsObject();
        }

        var actor = await FetchObjectAsync(actorId, cancellationToken);
        if (ApJson.String(actor["inbox"]) is null)
        {
            throw new InvalidOperationException("The remote actor has no inbox.");
        }

        _database.SetTemporary("actor", cacheKey, actor.ToJsonString(), TimeSpan.FromDays(1));
        return actor;
    }

    private async Task<JsonObject> FetchObjectAsync(string uri, CancellationToken cancellationToken)
    {
        var document = await SignedGetAsync(PublicHttp.RequireHttps(uri).AbsoluteUri, cancellationToken);
        if (ApJson.Id(document["id"]) != uri)
        {
            throw new InvalidOperationException("The remote object's ID does not match its address.");
        }

        return document;
    }

    private async Task<JsonObject> SignedGetAsync(string url, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Accept.ParseAdd("application/activity+json, application/ld+json; profile=\"https://www.w3.org/ns/activitystreams\"");
        using (var key = _key.Create())
        {
            HttpSignatures.Sign(request, $"{_documents.ActorUrl("blog")}#main-key", key, null, _database.Time.GetUtcNow());
        }

        using var response = await Client().SendPublicAsync(request, cancellationToken);
        return await PublicHttp.ReadJsonAsync(response, cancellationToken);
    }

    private bool Blocked(string actor)
    {
        using var connection = _database.Open();
        return connection.ExecuteScalar<long>("SELECT COUNT(*) FROM blocked_actors WHERE actor=@actor", new { actor }) > 0;
    }

    private HttpClient Client() => _http.CreateClient(PublicHttp.ClientName);

    private static IEnumerable<JsonObject> KeyEntries(JsonNode? node) => node switch
    {
        JsonArray array => array.OfType<JsonObject>(),
        JsonObject single => [single],
        _ => [],
    };

    private static string ProfileUrl(JsonObject author, string sender)
    {
        var url = ApJson.Ids(author["url"]).FirstOrDefault();
        try
        {
            return PublicHttp.RequireHttps(url).AbsoluteUri;
        }
        catch (ArgumentException)
        {
            return sender;
        }
    }

    private static long Backoff(long attempts) =>
        (long)Math.Min(TimeSpan.FromHours(6).TotalMilliseconds, 30_000 * Math.Pow(2, Math.Min(attempts, 12)));

    private static HtmlSanitizer CreateSanitizer()
    {
        var sanitizer = new HtmlSanitizer { KeepChildNodes = true };
        sanitizer.AllowedTags.Clear();
        sanitizer.AllowedTags.UnionWith(["p", "br", "a", "strong", "em", "code", "pre", "blockquote", "ul", "ol", "li"]);
        sanitizer.AllowedAttributes.Clear();
        sanitizer.AllowedAttributes.Add("href");
        sanitizer.AllowedSchemes.Clear();
        sanitizer.AllowedSchemes.UnionWith(["http", "https"]);
        sanitizer.AllowedCssProperties.Clear();
        sanitizer.AllowedAtRules.Clear();
        sanitizer.AllowedClasses.Clear();
        sanitizer.UriAttributes.Clear();
        sanitizer.UriAttributes.Add("href");
        sanitizer.PostProcessNode += (_, args) =>
        {
            if (args.Node is IElement { TagName: "A" } link)
            {
                link.SetAttribute("rel", "nofollow noopener noreferrer");
                link.SetAttribute("target", "_blank");
            }
        };
        return sanitizer;
    }

    private sealed record KeyRecord(string Owner, string Pem);
}

/// <summary>An inbox delivery was rejected.</summary>
/// <param name="status">The HTTP status to return.</param>
/// <param name="message">A safe explanation.</param>
public sealed class FederationException(int status, string message) : Exception(message)
{
    /// <summary>Gets the HTTP status to return.</summary>
    public int Status { get; } = status;
}

/// <summary>A remote comment could not join a conversation.</summary>
/// <param name="message">A safe explanation.</param>
/// <param name="invalid">Whether the sender sent an invalid object, rather than an unrelated or private one.</param>
public sealed class RemoteCommentRejectedException(string message, bool invalid = false) : Exception(message)
{
    /// <summary>Gets a value indicating whether the object was invalid.</summary>
    public bool Invalid { get; } = invalid;
}
