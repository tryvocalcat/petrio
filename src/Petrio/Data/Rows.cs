namespace Petrio.Data;

/// <summary>A local reader identity created by social sign-in.</summary>
public sealed record UserRow
{
    public string Id { get; init; } = "";
    public string Provider { get; init; } = "";
    public string Subject { get; init; } = "";
    public string Name { get; init; } = "";
    public string? Profile { get; init; }
    public long Blocked { get; init; }
    public string? Handle { get; init; }
    public string? Username { get; init; }
    public string? RemoteActor { get; init; }

    internal string? MastodonHost => Provider.StartsWith("mastodon:", StringComparison.Ordinal)
        && Uri.TryCreate(Provider["mastodon:".Length..], UriKind.Absolute, out var server) ? server.Authority : null;

    /// <summary>Gets the sign-in provider's display name.</summary>
    public string Via => Provider switch
    {
        "github" => "GitHub",
        "linkedin" => "LinkedIn",
        "bluesky" => "Bluesky",
        _ => "Mastodon",
    };
}

/// <summary>An article that has a discussion.</summary>
public sealed record ThreadRow
{
    public string Id { get; init; } = "";
    public string Url { get; init; } = "";
    public string Title { get; init; } = "";
    public string Published { get; init; } = "";
    public string Legacy { get; init; } = "";
    public string? Summary { get; init; }
    public string? Cover { get; init; }
    public string? Tags { get; init; }
    public string Kind { get; init; } = "blog";
    public string? RootActor { get; init; }
    public string? RootText { get; init; }
    public long Comments { get; init; }
    public long Likes { get; init; }
    public long RepliesChecked { get; init; }
}

/// <summary>An article tag with its page on the blog.</summary>
/// <param name="Name">The tag name.</param>
/// <param name="Url">The tag page URL.</param>
public sealed record TagLink(string Name, string Url);

/// <summary>A local or remote comment.</summary>
public sealed record CommentRow
{
    public string Id { get; init; } = "";
    public string Thread { get; init; } = "";
    public string? Owner { get; init; }
    public string Actor { get; init; } = "";
    public string Name { get; init; } = "";
    public string? Profile { get; init; }
    public string Content { get; init; } = "";
    public string Published { get; init; } = "";
    public string Status { get; init; } = "";
    public string? Remote { get; init; }
    public string? RemoteId { get; init; }
    public string? Request { get; init; }
    public string? ReplyTo { get; init; }
    public string? ParentId { get; init; }
    public string? OwnerProvider { get; init; }
    public string? ThreadTitle { get; init; }
    public string? ThreadUrl { get; init; }
    public string? ThreadKind { get; init; }
    public long Likes { get; init; }
    public bool Liked { get; init; }
    public long ReplyCount { get; init; }

    /// <summary>Describes where the comment came from, for example <c>GitHub</c> or a Fediverse server.</summary>
    public string Via => OwnerProvider switch
    {
        "github" => "GitHub",
        "linkedin" => "LinkedIn",
        "bluesky" => "Bluesky",
        { } provider when provider.StartsWith("mastodon:", StringComparison.Ordinal) => "Mastodon",
        _ when Remote is not null && Uri.TryCreate(Actor, UriKind.Absolute, out var actor) => actor.Host,
        _ => "Fediverse",
    };
}

/// <summary>A publication job waiting to become deliveries.</summary>
public sealed record JobRow
{
    public long Id { get; init; }
    public string Kind { get; init; } = "";
    public string Object { get; init; } = "";
    public string? Error { get; init; }
    public long Attempts { get; init; }
    public long Next { get; init; }
}

/// <summary>A signed POST waiting to reach one remote inbox.</summary>
public sealed record DeliveryRow
{
    public long Id { get; init; }
    public string Activity { get; init; } = "";
    public string Signer { get; init; } = "";
    public string Inbox { get; init; } = "";
    public string Body { get; init; } = "";
    public long Attempts { get; init; }
    public long Next { get; init; }
    public long Failed { get; init; }
    public string? Error { get; init; }
    public long Created { get; init; }
}

/// <summary>A remote actor following a local actor.</summary>
public sealed record FollowerRow
{
    public string Target { get; init; } = "";
    public string Actor { get; init; } = "";
    public string Follow { get; init; } = "";
    public string Inbox { get; init; } = "";
}

/// <summary>Comment states.</summary>
public static class CommentStatus
{
    public const string Pending = "pending";
    public const string Visible = "visible";
    public const string Deleted = "deleted";
}
