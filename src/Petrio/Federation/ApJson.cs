using System.Text.Json.Nodes;

namespace Petrio.Federation;

/// <summary>Helpers for reading loosely-typed ActivityStreams JSON.</summary>
public static class ApJson
{
    /// <summary>The ActivityStreams public collection.</summary>
    public const string Public = "https://www.w3.org/ns/activitystreams#Public";

    /// <summary>The ActivityPub media type.</summary>
    public const string MediaType = "application/activity+json";

    /// <summary>The JSON-LD context for actors.</summary>
    public static JsonArray ActorContext() =>
        ["https://www.w3.org/ns/activitystreams", "https://w3id.org/security/v1"];

    /// <summary>Returns whether an <c>Accept</c> header asks for ActivityPub JSON.</summary>
    /// <param name="accept">The header value.</param>
    /// <returns><see langword="true"/> for ActivityPub clients.</returns>
    public static bool Wants(string? accept) =>
        accept is not null && (accept.Contains(MediaType, StringComparison.OrdinalIgnoreCase) ||
            accept.Contains("application/ld+json", StringComparison.OrdinalIgnoreCase));

    /// <summary>Reads a string value.</summary>
    /// <param name="node">The node.</param>
    /// <returns>The string, or <see langword="null"/>.</returns>
    public static string? String(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    /// <summary>Reads an ID from a string or an object with <c>id</c>.</summary>
    /// <param name="node">The node.</param>
    /// <returns>The ID, or <see langword="null"/>.</returns>
    public static string? Id(JsonNode? node) => node switch
    {
        JsonValue => String(node),
        JsonObject obj => String(obj["id"]),
        _ => null,
    };

    /// <summary>Reads IDs from a value or an array of values.</summary>
    /// <param name="node">The node.</param>
    /// <returns>The IDs.</returns>
    public static IEnumerable<string> Ids(JsonNode? node) => node is JsonArray array
        ? array.Select(Id).OfType<string>()
        : Id(node) is { } id ? [id] : [];

    /// <summary>Returns whether a node's <c>type</c> equals or contains a value.</summary>
    /// <param name="obj">The object.</param>
    /// <param name="type">The type name.</param>
    /// <returns><see langword="true"/> when the type matches.</returns>
    public static bool IsType(JsonObject? obj, string type) => obj is not null && Ids(obj["type"]).Contains(type);

    /// <summary>Returns whether two absolute URLs share scheme, host and port.</summary>
    /// <param name="first">The first URL.</param>
    /// <param name="second">The second URL.</param>
    /// <returns><see langword="true"/> for the same origin.</returns>
    public static bool SameOrigin(string? first, string? second) =>
        Uri.TryCreate(first, UriKind.Absolute, out var a) && Uri.TryCreate(second, UriKind.Absolute, out var b) &&
        Uri.Compare(a, b, UriComponents.SchemeAndServer, UriFormat.UriEscaped, StringComparison.OrdinalIgnoreCase) == 0;
}
