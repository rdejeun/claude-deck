using System.Text.Json;
using System.Text.RegularExpressions;
using ClaudeDeck.Core.Util;

namespace ClaudeDeck.Core.Engine;

/// <summary>Une entrée de <c>claude agents --json</c>.</summary>
/// <param name="Title">Nom choisi ou titre généré ; null tant que Claude Code n'affiche que son nom provisoire.</param>
public sealed record RunningSession(int? Pid, string? SessionId, string? Title)
{
    /// <summary>Lit la liste ; null si la sortie n'est pas celle attendue.</summary>
    public static IReadOnlyList<RunningSession>? Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return null;
            return doc.RootElement.EnumerateArray()
                .Select(e => new RunningSession((int?)e.Num("pid"), e.Str("sessionId"), RealTitle(e.Str("name"), e.Str("cwd"))))
                .ToList();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Écarte le nom provisoire « dossier-3f » (dossier et deux caractères), qui n'apprend rien.</summary>
    private static string? RealTitle(string? name, string? cwd)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        var folder = Simplify(cwd?.TrimEnd('/', '\\').Split('/', '\\')[^1] ?? "");
        return folder.Length > 0 && Regex.IsMatch(Simplify(name), $"^{Regex.Escape(folder)}-[0-9a-z]{{2}}$") ? null : name.Trim();
    }

    private static string Simplify(string s) => Regex.Replace(s.Trim().ToLowerInvariant(), "[^\\p{L}\\p{N}]+", "-").Trim('-');
}
