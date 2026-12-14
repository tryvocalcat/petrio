using System.Text;

namespace Petrio;

/// <summary>HTML escaping for values placed inside markup.</summary>
public static class Html
{
    /// <summary>Escapes <c>&amp;</c>, <c>&lt;</c>, <c>&gt;</c>, and both quote characters.</summary>
    /// <param name="value">The raw text.</param>
    /// <returns>The escaped text.</returns>
    public static string Escape(string value)
    {
        var builder = new StringBuilder(value.Length);
        foreach (var character in value)
        {
            builder.Append(character switch
            {
                '&' => "&amp;",
                '<' => "&lt;",
                '>' => "&gt;",
                '"' => "&quot;",
                '\'' => "&#39;",
                _ => character.ToString(),
            });
        }

        return builder.ToString();
    }

    /// <summary>Converts plain comment text into a single escaped paragraph with line breaks.</summary>
    /// <param name="text">The trimmed comment text.</param>
    /// <returns>Safe HTML.</returns>
    public static string Paragraph(string text) =>
        $"<p>{Escape(text).ReplaceLineEndings("\n").Replace("\n", "<br>", StringComparison.Ordinal)}</p>";
}
