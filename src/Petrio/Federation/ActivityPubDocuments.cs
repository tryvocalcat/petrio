using System.Text.Json.Nodes;
using Dapper;
using Petrio.Data;
using Microsoft.Extensions.Options;

namespace Petrio.Federation;

/// <summary>Builds the ActivityPub documents this service publishes.</summary>
public interface IActivityPubDocuments
{
    /// <summary>Gets the actor URL for a local identifier.</summary>
    /// <param name="identifier"><c>blog</c> or a reader's user ID.</param>
    /// <returns>The actor URL.</returns>
    string ActorUrl(string identifier);

    /// <summary>Gets the URL of a local Note.</summary>
    /// <param name="id">The comment ID, or <c>thread-</c> followed by an article ID.</param>
    /// <returns>The note URL.</returns>
    string NoteUrl(string id);

    /// <summary>Gets the URL of an article's discussion root Note.</summary>
    /// <param name="threadId">The article ID.</param>
    /// <returns>The root URL.</returns>
    string RootUrl(string threadId);

    /// <summary>Builds an actor document.</summary>
    /// <param name="identifier">The local identifier.</param>
    /// <returns>The actor, or <see langword="null"/> when unknown.</returns>
    JsonObject? Actor(string identifier);

    /// <summary>Gets a reader's imported profile image.</summary>
    /// <param name="identifier">The local identifier.</param>
    /// <returns>The image and media type, or <see langword="null"/>.</returns>
    (byte[] Image, string MediaType)? Avatar(string identifier);

    /// <summary>Builds a Note, or a Tombstone for deleted comments.</summary>
    /// <param name="id">The comment ID or <c>thread-</c> root ID.</param>
    /// <returns>The document, or <see langword="null"/> when absent or pending review.</returns>
    JsonObject? Note(string id);

    /// <summary>Builds an article's public replies collection.</summary>
    /// <param name="thread">The article.</param>
    /// <returns>The collection.</returns>
    JsonObject Replies(ThreadRow thread);

    /// <summary>Builds an actor's outbox or one of its pages.</summary>
    /// <param name="identifier">The local identifier.</param>
    /// <param name="page">The zero-based page, or <see langword="null"/> for the collection.</param>
    /// <returns>The collection, or <see langword="null"/> when the actor is unknown.</returns>
    JsonObject? Outbox(string identifier, int? page);

    /// <summary>Builds an actor's followers collection, exposing only its size.</summary>
    /// <param name="identifier">The local identifier.</param>
    /// <returns>The collection, or <see langword="null"/> when the actor is unknown.</returns>
    JsonObject? Followers(string identifier);

    /// <summary>Resolves a WebFinger resource.</summary>
    /// <param name="resource">An <c>acct:</c> URI or actor URL.</param>
    /// <returns>The JRD document, or <see langword="null"/> when unknown.</returns>
    JsonObject? WebFinger(string? resource);

    /// <summary>Finds the article a URI belongs to.</summary>
    /// <param name="uri">An article, legacy note, root note or comment URI.</param>
    /// <returns>The article, or <see langword="null"/>.</returns>
    ThreadRow? ThreadFor(string? uri);

    /// <summary>Finds an article by ID.</summary>
    /// <param name="id">The article ID.</param>
    /// <returns>The article, or <see langword="null"/>.</returns>
    ThreadRow? Thread(string id);
}

/// <inheritdoc cref="IActivityPubDocuments"/>
public sealed class ActivityPubDocuments(Database database, IOptions<PetrioOptions> options, ActorKey key)
    : IActivityPubDocuments
{
    private const int PageSize = 20;
    private readonly PetrioOptions _options = options.Value;

    /// <inheritdoc/>
    public string ActorUrl(string identifier) => $"{_options.Origin}/ap/users/{identifier}";

    /// <inheritdoc/>
    public string NoteUrl(string id) => $"{_options.Origin}/ap/notes/{id}";

    /// <inheritdoc/>
    public string RootUrl(string threadId) => NoteUrl($"thread-{threadId}");

    /// <inheritdoc/>
    public JsonObject? Actor(string identifier)
    {
        var owner = Owner(identifier);
        if (owner is null)
        {
            return null;
        }

        var actor = ActorUrl(identifier);
        var provider = Html.Escape(owner.Via);
        if (identifier is not ("blog" or "global") &&
            Uri.TryCreate(owner.Profile, UriKind.Absolute, out var profile) &&
            profile.Scheme == Uri.UriSchemeHttps && profile.UserInfo.Length == 0)
        {
            provider = $"<a href=\"{Html.Escape(profile.AbsoluteUri)}\" rel=\"nofollow noopener noreferrer\">{provider}</a>";
        }
        var document = new JsonObject
        {
            ["@context"] = ApJson.ActorContext(),
            ["id"] = actor,
            ["type"] = "Person",
            ["preferredUsername"] = owner.Username ?? identifier,
            ["name"] = identifier is "blog" or "global" ? owner.Name : $"{owner.Name} ({owner.MastodonHost ?? owner.Via})",
            ["summary"] = identifier == "global"
                ? $"<p>Public discussions started by readers and powered by <a href=\"{Html.Escape(_options.Origin)}\">Petrio</a>.</p>"
                : identifier == "blog"
                ? $"<p>Conversations about posts on <a href=\"{Html.Escape(_options.BlogOrigin)}\">{Html.Escape(_options.BlogName)}</a>. Reply to any post here and your reply shows up under the article.</p>"
                : $"<p>A reader commenting on <a href=\"{Html.Escape(_options.BlogOrigin)}\">{Html.Escape(_options.BlogName)}</a>, signed in with {provider}. Powered by <a href=\"{Html.Escape(_options.Origin)}\">Petrio</a>.</p>",
            ["inbox"] = $"{actor}/inbox",
            ["outbox"] = $"{actor}/outbox",
            ["followers"] = $"{actor}/followers",
            ["endpoints"] = new JsonObject { ["sharedInbox"] = $"{_options.Origin}/ap/inbox" },
            ["url"] = identifier == "global" ? _options.Origin : owner.Profile ?? _options.BlogOrigin,
            ["manuallyApprovesFollowers"] = false,
            ["discoverable"] = identifier is "blog" or "global",
            ["publicKey"] = new JsonObject
            {
                ["id"] = $"{actor}#main-key",
                ["owner"] = actor,
                ["publicKeyPem"] = key.PublicKeyPem,
            },
        };
        if (identifier == "blog" && !string.IsNullOrWhiteSpace(_options.BlogIcon))
        {
            document["icon"] = new JsonObject { ["type"] = "Image", ["url"] = _options.BlogIcon };
        }
        else if (identifier is not ("blog" or "global"))
        {
            using var connection = database.Open();
            var digest = connection.ExecuteScalar<string?>("SELECT digest FROM avatars WHERE owner=@identifier", new { identifier });
            var avatar = digest is not null ? $"{actor}/avatar?v={digest}"
                : owner.Provider == "github" && owner.Subject.Length is > 0 and <= 20 && owner.Subject.All(char.IsAsciiDigit)
                    ? $"https://avatars.githubusercontent.com/u/{owner.Subject}?v=4" : null;
            if (avatar is not null)
            {
                document["icon"] = new JsonObject { ["type"] = "Image", ["url"] = avatar };
            }
        }

        return document;
    }

    /// <inheritdoc/>
    public (byte[] Image, string MediaType)? Avatar(string identifier)
    {
        if (Owner(identifier) is null || identifier is "blog" or "global")
        {
            return null;
        }

        using var connection = database.Open();
        var image = connection.QuerySingleOrDefault<(byte[] Image, string MediaType)>(
            "SELECT image AS Image, media_type AS MediaType FROM avatars WHERE owner=@identifier", new { identifier });
        return image.Image is null ? null : image;
    }

    /// <inheritdoc/>
    public JsonObject? Note(string id)
    {
        using var connection = database.Open();
        if (id.StartsWith("thread-", StringComparison.Ordinal))
        {
            var rootThread = Thread(id["thread-".Length..]);
            return rootThread is null || rootThread.Kind == "remote" ? null : Root(rootThread);
        }

        var comment = connection.QuerySingleOrDefault<CommentRow>(
            "SELECT * FROM comments WHERE id=@id AND owner IS NOT NULL AND remote IS NULL", new { id });
        if (comment is null || comment.Status == CommentStatus.Pending)
        {
            return null;
        }

        if (comment.Status == CommentStatus.Deleted)
        {
            return new JsonObject
            {
                ["@context"] = "https://www.w3.org/ns/activitystreams",
                ["id"] = NoteUrl(id),
                ["type"] = "Tombstone",
                ["formerType"] = "Note",
            };
        }

        var thread = Thread(comment.Thread)!;
        var rootActor = thread.Kind == "blog"
            ? comment.ReplyTo is null ? ActorUrl("blog") : _options.BlogActor
            : thread.RootActor;
        var cc = new JsonArray(rootActor, $"{ActorUrl(comment.Owner!)}/followers");
        if (comment.ParentId is not null)
        {
            var parentActor = connection.ExecuteScalar<string>("SELECT actor FROM comments WHERE id=@ParentId", comment);
            if (parentActor is not null && parentActor != comment.Actor && parentActor != rootActor)
            {
                cc.Add(parentActor);
            }
        }
        return new JsonObject
        {
            ["@context"] = "https://www.w3.org/ns/activitystreams",
            ["id"] = NoteUrl(id),
            ["type"] = "Note",
            ["attributedTo"] = comment.Actor,
            ["to"] = new JsonArray(ApJson.Public),
            ["cc"] = cc,
            ["inReplyTo"] = comment.ReplyTo ?? RootUrl(comment.Thread),
            ["content"] = comment.Content,
            ["published"] = comment.Published,
            ["url"] = $"{_options.Origin}/comments/{Uri.EscapeDataString(comment.Id)}",
        };
    }

    /// <inheritdoc/>
    public JsonObject Replies(ThreadRow thread)
    {
        using var connection = database.Open();
        var items = connection.Query<CommentRow>(
                "SELECT id, remote FROM comments WHERE thread=@Id AND parentid IS NULL AND status='visible' ORDER BY published, id", thread)
            .Select(row => (JsonNode?)(row.Remote ?? NoteUrl(row.Id)))
            .ToArray();
        return new JsonObject
        {
            ["@context"] = "https://www.w3.org/ns/activitystreams",
            ["id"] = $"{_options.Origin}/ap/replies/{thread.Id}",
            ["type"] = "OrderedCollection",
            ["totalItems"] = items.Length,
            ["orderedItems"] = new JsonArray(items),
        };
    }

    /// <inheritdoc/>
    public JsonObject? Outbox(string identifier, int? page)
    {
        if (Owner(identifier) is null)
        {
            return null;
        }

        var outbox = $"{ActorUrl(identifier)}/outbox";
        using var connection = database.Open();
        var blog = identifier == "blog";
        var global = identifier == "global";
        if (page is null)
        {
            var total = blog ? 0 : global
                ? connection.ExecuteScalar<long>("SELECT COUNT(*) FROM threads WHERE kind='global'")
                : connection.ExecuteScalar<long>(
                    "SELECT COUNT(*) FROM comments WHERE owner=@identifier AND status='visible'", new { identifier });
            return new JsonObject
            {
                ["@context"] = "https://www.w3.org/ns/activitystreams",
                ["id"] = outbox,
                ["type"] = "OrderedCollection",
                ["totalItems"] = total,
                ["first"] = $"{outbox}?page=0",
            };
        }

        var offset = page.Value * PageSize;
        var ids = blog ? [] : global
            ? connection.Query<string>("SELECT 'thread-' || id FROM threads WHERE kind='global' ORDER BY published DESC, id LIMIT @PageSize OFFSET @offset",
                new { PageSize, offset })
            : connection.Query<string>(
                "SELECT id FROM comments WHERE owner=@identifier AND status='visible' ORDER BY published DESC LIMIT @PageSize OFFSET @offset",
                new { identifier, PageSize, offset });
        var items = ids.Select(id => Note(id)).OfType<JsonObject>().Select(note =>
        {
            note.Remove("@context");
            return (JsonNode?)new JsonObject
            {
                ["id"] = $"{note["id"]}#create",
                ["type"] = "Create",
                ["actor"] = ActorUrl(identifier),
                ["to"] = new JsonArray(ApJson.Public),
                ["object"] = note,
            };
        }).ToArray();
        var result = new JsonObject
        {
            ["@context"] = "https://www.w3.org/ns/activitystreams",
            ["id"] = $"{outbox}?page={page}",
            ["type"] = "OrderedCollectionPage",
            ["partOf"] = outbox,
            ["orderedItems"] = new JsonArray(items),
        };
        if (items.Length == PageSize)
        {
            result["next"] = $"{outbox}?page={page + 1}";
        }

        return result;
    }

    /// <inheritdoc/>
    public JsonObject? Followers(string identifier)
    {
        if (Owner(identifier) is null)
        {
            return null;
        }

        using var connection = database.Open();
        return new JsonObject
        {
            ["@context"] = "https://www.w3.org/ns/activitystreams",
            ["id"] = $"{ActorUrl(identifier)}/followers",
            ["type"] = "OrderedCollection",
            ["totalItems"] = connection.ExecuteScalar<long>(
                "SELECT COUNT(*) FROM followers WHERE target=@identifier", new { identifier }),
        };
    }

    /// <inheritdoc/>
    public JsonObject? WebFinger(string? resource)
    {
        if (string.IsNullOrEmpty(resource))
        {
            return null;
        }

        var host = new Uri(_options.Origin).Authority;
        string? identifier = null;
        if (resource.StartsWith("acct:", StringComparison.OrdinalIgnoreCase))
        {
            var account = resource[5..].TrimStart('@');
            var at = account.LastIndexOf('@');
            if (at > 0 && account[(at + 1)..].Equals(host, StringComparison.OrdinalIgnoreCase))
            {
                identifier = account[..at];
            }
        }
        else if (resource.StartsWith($"{_options.Origin}/ap/users/", StringComparison.Ordinal))
        {
            identifier = resource[$"{_options.Origin}/ap/users/".Length..];
        }

        if (identifier is null)
        {
            return null;
        }

        var owner = Owner(identifier);
        if (owner is null && resource.StartsWith("acct:", StringComparison.OrdinalIgnoreCase))
        {
            using var connection = database.Open();
            owner = connection.QuerySingleOrDefault<UserRow>(
                "SELECT * FROM users WHERE username=@identifier AND provider NOT LIKE 'mastodon:%'",
                new { identifier });
        }
        if (owner is null)
        {
            return null;
        }
        var actor = ActorUrl(owner.Id);
        return new JsonObject
        {
            ["subject"] = $"acct:{owner.Username ?? owner.Id}@{host}",
            ["aliases"] = new JsonArray(actor),
            ["links"] = new JsonArray(
                new JsonObject { ["rel"] = "self", ["type"] = ApJson.MediaType, ["href"] = actor },
                new JsonObject
                {
                    ["rel"] = "http://webfinger.net/rel/profile-page",
                    ["type"] = "text/html",
                    ["href"] = owner.Id == "global" ? _options.Origin : _options.BlogOrigin,
                }),
        };
    }

    /// <inheritdoc/>
    public ThreadRow? ThreadFor(string? uri)
    {
        if (string.IsNullOrEmpty(uri))
        {
            return null;
        }

        using var connection = database.Open();
        var thread = connection.QuerySingleOrDefault<ThreadRow>(
            "SELECT * FROM threads WHERE legacy=@uri OR url=@uri OR id=(SELECT thread FROM thread_aliases WHERE url=@uri)", new { uri });
        if (thread is not null)
        {
            return thread;
        }

        var notes = $"{_options.Origin}/ap/notes/";
        if (!uri.StartsWith(notes, StringComparison.Ordinal))
        {
            return connection.QuerySingleOrDefault<ThreadRow>(
                "SELECT t.* FROM comments c JOIN threads t ON t.id=c.thread WHERE c.remote=@uri", new { uri });
        }

        var id = uri[notes.Length..];
        return id.StartsWith("thread-", StringComparison.Ordinal)
            ? connection.QuerySingleOrDefault<ThreadRow>(
                "SELECT * FROM threads WHERE id=@id AND kind<>'remote'", new { id = id["thread-".Length..] })
            : connection.QuerySingleOrDefault<ThreadRow>(
                "SELECT t.* FROM comments c JOIN threads t ON t.id=c.thread WHERE c.id=@id AND c.owner IS NOT NULL",
                new { id });
    }

    /// <inheritdoc/>
    public ThreadRow? Thread(string id)
    {
        using var connection = database.Open();
        return connection.QuerySingleOrDefault<ThreadRow>("SELECT * FROM threads WHERE id=@id", new { id });
    }

    private JsonObject Root(ThreadRow thread)
    {
        var tags = string.IsNullOrEmpty(thread.Tags)
            ? []
            : JsonSerializer.Deserialize<TagLink[]>(thread.Tags, new JsonSerializerOptions(JsonSerializerDefaults.Web)) ?? [];
        var hashtags = tags
            .Select(tag => (tag.Url, Name: new string(tag.Name.Where(char.IsLetterOrDigit).ToArray())))
            .Where(tag => tag.Name.Length > 0)
            .ToList();
        var content = new System.Text.StringBuilder();
        content.Append($"<p><strong>{Html.Escape(thread.Title)}</strong></p>");
        if (!string.IsNullOrWhiteSpace(thread.Summary))
        {
            content.Append($"<p>{Html.Escape(thread.Summary)}</p>");
        }

        if (thread.Kind == "global")
        {
            content.Append($"<p>Discussion about <a href=\"{Html.Escape(thread.Url)}\">{Html.Escape(thread.Url)}</a>.</p>")
                .Append($"<p>Powered by <a href=\"{Html.Escape(_options.Origin)}\">Petrio</a>.</p>");
        }
        else
        {
            content.Append($"<p>💬 Reply here to join the conversation. Replies appear under the post. ")
                .Append($"<a href=\"{Html.Escape(thread.Url)}\">Read the full post</a></p>");
        }
        if (hashtags.Count > 0)
        {
            content.Append("<p>")
                .AppendJoin(' ', hashtags.Select(tag =>
                    $"<a href=\"{Html.Escape(tag.Url)}\" class=\"mention hashtag\" rel=\"tag\">#<span>{Html.Escape(tag.Name)}</span></a>"))
                .Append("</p>");
        }

        var owner = thread.Kind == "global" ? "global" : "blog";
        var note = new JsonObject
        {
            ["@context"] = "https://www.w3.org/ns/activitystreams",
            ["id"] = RootUrl(thread.Id),
            ["type"] = "Note",
            ["attributedTo"] = ActorUrl(owner),
            ["to"] = new JsonArray(ApJson.Public),
            ["cc"] = new JsonArray($"{ActorUrl(owner)}/followers"),
            ["content"] = content.ToString(),
            ["url"] = thread.Kind == "global" ? $"{_options.Origin}/embed?post={Uri.EscapeDataString(thread.Id)}" : thread.Url,
            ["published"] = thread.Published,
            ["replies"] = $"{_options.Origin}/ap/replies/{thread.Id}",
            ["tag"] = new JsonArray([.. hashtags.Select(tag => (JsonNode?)new JsonObject
            {
                ["type"] = "Hashtag",
                ["href"] = tag.Url,
                ["name"] = $"#{tag.Name}",
            })]),
        };
        if (thread.Cover is not null)
        {
            note["attachment"] = new JsonArray(new JsonObject
            {
                ["type"] = "Image",
                ["mediaType"] = MediaType(thread.Cover),
                ["url"] = thread.Cover,
                ["name"] = thread.Title,
            });
        }

        return note;
    }

    private static string MediaType(string url) => Path.GetExtension(new Uri(url).AbsolutePath).ToLowerInvariant() switch
    {
        ".jpg" or ".jpeg" => "image/jpeg",
        ".gif" => "image/gif",
        ".webp" => "image/webp",
        ".avif" => "image/avif",
        _ => "image/png",
    };

    private UserRow? Owner(string identifier)
    {
        if (identifier == "blog")
        {
            return new UserRow { Id = "blog", Name = _options.BlogName };
        }
        if (identifier == "global")
        {
            return new UserRow { Id = "global", Name = "Petrio discussions" };
        }

        if (!Guid.TryParse(identifier, out _))
        {
            return null;
        }

        using var connection = database.Open();
        var owner = connection.QuerySingleOrDefault<UserRow>("SELECT * FROM users WHERE id=@identifier", new { identifier });
        return owner is { Provider: var provider } && provider.StartsWith("mastodon:", StringComparison.Ordinal)
            ? null
            : owner;
    }
}
