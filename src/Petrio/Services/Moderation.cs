using Dapper;
using Petrio.Data;

namespace Petrio.Services;

/// <summary>The operator's command-line moderation tool; the dashboard at <c>/admin</c> does the same.</summary>
public static class Moderation
{
    /// <summary>The usage text.</summary>
    public const string Usage = "Usage: Petrio moderate [list | jobs | approve COMMENT_ID | delete COMMENT_ID | block COMMENT_ID]";

    /// <summary>Runs a moderation command.</summary>
    /// <param name="moderation">The moderation service.</param>
    /// <param name="database">The database, for queue diagnostics.</param>
    /// <param name="args">The command and its argument.</param>
    /// <param name="output">Where to write results.</param>
    /// <returns>The process exit code.</returns>
    public static int Run(IModerationService moderation, Database database, IReadOnlyList<string> args, TextWriter output)
    {
        var command = args.Count > 0 ? args[0] : "list";
        var id = args.Count > 1 ? args[1] : null;
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true };
        try
        {
            switch (command)
            {
                case "list":
                    output.WriteLine(JsonSerializer.Serialize(moderation.Comments(CommentStatus.Pending, 0).Comments, json));
                    return 0;
                case "jobs":
                    using (var connection = database.Open())
                    {
                        output.WriteLine(JsonSerializer.Serialize(new
                        {
                            jobs = connection.Query<JobRow>("SELECT * FROM jobs ORDER BY id"),
                            deliveries = connection.Query<DeliveryRow>(
                                "SELECT id, activity, signer, inbox, attempts, next, failed, error, created, '' AS body FROM deliveries ORDER BY id"),
                        }, json));
                    }

                    return 0;
                case "approve" when id is not null:
                    moderation.Approve(id);
                    break;
                case "delete" when id is not null:
                    moderation.Remove(id);
                    break;
                case "block" when id is not null:
                    moderation.Block(id);
                    break;
                default:
                    output.WriteLine(Usage);
                    return 1;
            }
        }
        catch (DiscussionException exception)
        {
            output.WriteLine(exception.Message);
            return 1;
        }

        output.WriteLine($"{command}: {id}");
        return 0;
    }
}
