using System.Text;

namespace Freeqy.Application.Abstractions.Data;

/// <summary>Sort order for public search endpoints.</summary>
public enum SearchSort
{
    Newest = 1,
    Relevant = 2
}

/// <summary>A full-text hit with its SQL Server relevance rank.</summary>
public sealed record FullTextHit(Guid Id, int Rank);

/// <summary>
/// Full-text search over projects, teams and openings. Backed by SQL Server Full-Text Search in Infrastructure so
/// Application handlers stay independent of EF Core's SQL Server provider.
/// </summary>
public interface IFullTextSearch
{
    IQueryable<FullTextHit> SearchProjects(string searchTerm, DateTime now);
    IQueryable<FullTextHit> SearchTeams(string searchTerm, DateTime now);
    IQueryable<FullTextHit> SearchOpenings(string searchTerm, DateTime now);
}

/// <summary>
/// Turns user input into a safe SQL Server CONTAINS prefix query (<c>"word1*" AND "word2*"</c>) and LIKE escape patterns.
/// Strips punctuation and quotes so user text can never break Full-Text syntax or inject operators.
/// </summary>
public static class FullTextQuery
{
    public const int MaxTokens = 10;

    public static IReadOnlyList<string> Tokenize(string? input)
    {
        if (string.IsNullOrWhiteSpace(input))
            return [];

        var tokens = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var current = new StringBuilder();

        foreach (var ch in input)
        {
            if (char.IsLetterOrDigit(ch))
            {
                current.Append(ch);
            }
            else if (current.Length > 0)
            {
                AddToken(current, tokens, seen);
                if (tokens.Count >= MaxTokens)
                    return tokens;
            }
        }

        if (current.Length > 0 && tokens.Count < MaxTokens)
            AddToken(current, tokens, seen);

        return tokens;
    }

    /// <summary>
    /// Returns a CONTAINS search condition where every token must match as a word prefix, or null if the input has no
    /// letters or digits.
    /// </summary>
    public static string? BuildContainsCondition(string? input)
    {
        var tokens = Tokenize(input);
        return tokens.Count == 0
            ? null
            : string.Join(" AND ", tokens.Select(t => $"\"{t}*\""));
    }

    /// <summary>Escapes SQL Server LIKE wildcards using <c>\</c> as the escape character.</summary>
    public static string EscapeLike(string input) =>
        input.Trim()
            .Replace(@"\", @"\\", StringComparison.Ordinal)
            .Replace("%", @"\%", StringComparison.Ordinal)
            .Replace("_", @"\_", StringComparison.Ordinal)
            .Replace("[", @"\[", StringComparison.Ordinal);

    private static void AddToken(StringBuilder buffer, List<string> tokens, HashSet<string> seen)
    {
        var token = buffer.ToString();
        buffer.Clear();
        if (seen.Add(token))
            tokens.Add(token);
    }
}
