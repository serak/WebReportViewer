using System.Collections;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace WebReportViewer.RptFormat;

/// <summary>
/// Turns the text of a SQL command with <c>{?name}</c> placeholders into SQL a driver can run,
/// with every value written as a number, written as a quoted text literal, or passed as a
/// query parameter.
/// </summary>
/// <remarks>
/// A number (a number value, or digits in a string inside quotes) is written into the text as
/// it is: <c>fetch first {?count} rows only</c>. Text placed outside quotes is written as a
/// quoted literal, its quotes doubled: <c>right(code,4)={?branch}</c> with "00001001" becomes
/// <c>right(code,4)='00001001'</c>, a text comparison, as Crystal's server runs it (written
/// bare, Db2 would turn every code into a number and fail on one with a letter). Doubling
/// the quotes keeps the value inside its literal; text with a backslash or NUL, which some
/// databases read as an escape, is passed as a parameter instead. Anything else becomes a
/// parameter marker: in place of the placeholder, in place of a quoted literal that is only
/// the placeholder, or joined into a longer literal with <c>||</c> (<c>'%{?name}%'</c> becomes
/// <c>'%' || ? || '%'</c>). A list of values becomes <c>(..., ...)</c>, the way Crystal writes a
/// multi-value parameter.
/// </remarks>
public static partial class RptCommandText
{
    /// <summary>The SQL to run and the values for its parameter markers, in order.</summary>
    /// <param name="Sql">The command text with the placeholders replaced.</param>
    /// <param name="Values">The values, in the order their markers appear.</param>
    public sealed record Bound(string Sql, IReadOnlyList<object?> Values);

    /// <summary>The names of the parameters the text refers to, in order of first use.</summary>
    public static IReadOnlyList<string> ParameterNames(string commandText) =>
        Placeholder().Matches(commandText).Select(m => m.Groups[1].Value).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>Replaces every placeholder.</summary>
    /// <param name="commandText">The command text.</param>
    /// <param name="values">The value of each parameter by name (case-insensitive). A list is a multi-value parameter.</param>
    /// <param name="marker">Writes the marker for the n-th value (0-based): "?" for ODBC, "@p0" for SQL Server.</param>
    /// <exception cref="KeyNotFoundException">The text refers to a parameter that has no value.</exception>
    public static Bound Bind(string commandText, IReadOnlyDictionary<string, object?> values, Func<int, string> marker)
    {
        var lookup = new Dictionary<string, object?>(values, StringComparer.OrdinalIgnoreCase);
        var sql = new StringBuilder(commandText.Length);
        var bound = new List<object?>();
        int position = 0;
        while (position < commandText.Length)
        {
            char c = commandText[position];
            if (c == '\'')
            {
                position = AppendLiteral(commandText, position, sql, bound, lookup, marker);
            }
            else if (c == '-' && At(commandText, position, "--"))
            {
                position = AppendComment(commandText, position, "\n", sql);
            }
            else if (c == '/' && At(commandText, position, "/*"))
            {
                position = AppendComment(commandText, position, "*/", sql);
            }
            else if (c == '{' && Placeholder().Match(commandText, position) is { Success: true } match && match.Index == position)
            {
                sql.Append(Value(Lookup(lookup, match.Groups[1].Value), bound, marker));
                position += match.Length;
            }
            else
            {
                sql.Append(c);
                position++;
            }
        }

        return new Bound(sql.ToString(), bound);
    }

    /// <summary>
    /// The SQL for a value outside quotes: a number as it is, text as a quoted literal, else a
    /// marker (or a list of them).
    /// </summary>
    private static string Value(object? value, List<object?> bound, Func<int, string> marker)
    {
        if (value is not string && value is IEnumerable list)
        {
            var parts = list.Cast<object?>().Select(item => Value(item, bound, marker)).ToList();
            return parts.Count == 0 ? "(NULL)" : "(" + string.Join(", ", parts) + ")";
        }

        if (value is string text && !text.Contains('\\') && !text.Contains('\0'))
        {
            return "'" + text.Replace("'", "''", StringComparison.Ordinal) + "'";
        }

        if (value is not string && PlainNumber(value) is { } number)
        {
            // A sign in parentheses: "x-{?n}" with -5 must not become the comment "x--5".
            return number[0] is '-' or '+' ? "(" + number + ")" : number;
        }

        bound.Add(value);
        return marker(bound.Count - 1);
    }

    /// <summary>
    /// Copies a quoted literal, binding the placeholders inside it. Returns the position after
    /// the closing quote.
    /// </summary>
    private static int AppendLiteral(string text, int start, StringBuilder sql, List<object?> bound, Dictionary<string, object?> values, Func<int, string> marker)
    {
        // Find the end: a quote not followed by another quote ('' is an escaped quote).
        int end = start + 1;
        while (end < text.Length && !(text[end] == '\'' && !At(text, end, "''")))
        {
            end += At(text, end, "''") ? 2 : 1;
        }

        string body = text[(start + 1)..Math.Min(end, text.Length)];
        MatchCollection matches = Placeholder().Matches(body);
        if (matches.Count == 0)
        {
            sql.Append(text, start, Math.Min(end + 1, text.Length) - start);
            return end + 1;
        }

        // Split the literal into its text pieces and placeholders, then join them with ||.
        var pieces = new List<string>();
        int last = 0;
        foreach (Match match in matches)
        {
            if (match.Index > last)
            {
                pieces.Add("'" + body[last..match.Index] + "'");
            }

            object? value = Lookup(values, match.Groups[1].Value);
            if (PlainNumber(value) is { } number)
            {
                // Digits are safe inside quotes too; keep them in the literal like Crystal.
                pieces.Add("'" + number + "'");
            }
            else
            {
                bound.Add(value is not string && value is IEnumerable list ? string.Join(",", list.Cast<object?>()) : value);
                pieces.Add(marker(bound.Count - 1));
            }

            last = match.Index + match.Length;
        }

        if (last < body.Length)
        {
            pieces.Add("'" + body[last..] + "'");
        }

        sql.Append(pieces.Count == 1 ? pieces[0] : string.Join(" || ", pieces));
        return end + 1;
    }

    private static int AppendComment(string text, int start, string terminator, StringBuilder sql)
    {
        int end = text.IndexOf(terminator, start + 2, StringComparison.Ordinal);
        end = end < 0 ? text.Length : end + terminator.Length;
        sql.Append(text, start, end - start);
        return end;
    }

    private static bool At(string text, int position, string token) =>
        string.CompareOrdinal(text, position, token, 0, token.Length) == 0;

    private static object? Lookup(Dictionary<string, object?> values, string name) =>
        values.TryGetValue(name, out object? value)
            ? value
            : throw new KeyNotFoundException($"The command refers to parameter '{name}', which has no value.");

    /// <summary>The value as SQL number text, when it is a plain number and nothing else.</summary>
    private static string? PlainNumber(object? value) => value switch
    {
        null or bool => null,
        string s => Number().IsMatch(s) ? s.Trim() : null,
        sbyte or byte or short or ushort or int or uint or long or ulong or decimal => ((IFormattable)value).ToString(null, CultureInfo.InvariantCulture),
        double d when double.IsFinite(d) => d.ToString("R", CultureInfo.InvariantCulture),
        float f when float.IsFinite(f) => f.ToString("R", CultureInfo.InvariantCulture),
        _ => null,
    };

    [GeneratedRegex(@"\{\?([^{}]+)\}")]
    private static partial Regex Placeholder();

    [GeneratedRegex(@"^\s*[+-]?(\d+(\.\d*)?|\.\d+)\s*$")]
    private static partial Regex Number();
}
