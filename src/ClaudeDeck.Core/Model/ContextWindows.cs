using System.Globalization;

namespace ClaudeDeck.Core.Model;

/// <summary>
/// Taille utile du contexte : ce qui compte pour l'utilisateur est la distance à la compaction automatique, pas la limite
/// du modèle. Les modèles à fenêtre native de 1 M compactent par défaut vers 400 000 jetons, les autres à leur limite.
/// </summary>
public static class ContextWindows
{
    public const long Standard = 200_000;
    public const long Extended = 1_000_000;
    public const long AutoCompactExtended = 400_000;

    /// <summary>Modèles à fenêtre native de 1 M : Fable, Sonnet ≥ 5, Haiku ≥ 5.5, Opus ≥ 4.7.</summary>
    /// <param name="modelName">Nom lisible (« Opus 5.5 »), voir <see cref="ModelName.Format"/>.</param>
    public static bool IsNativeExtended(string? modelName)
    {
        if (modelName is null) return false;
        var parts = modelName.Split(' ', 2);
        if (parts[0].Equals("Fable", StringComparison.OrdinalIgnoreCase)) return true;
        if (parts.Length < 2 || !Version(parts[1], out var major, out var minor)) return false;
        var v = major * 100 + minor;
        return parts[0].ToLowerInvariant() switch
        {
            "opus" => v >= 407,
            "sonnet" => v >= 500,
            "haiku" => v >= 505,
            _ => false,
        };
    }

    /// <summary>Fenêtre à laquelle rapporter les jetons consommés.</summary>
    /// <param name="knownSize">Taille annoncée par Claude Code, ou null (supposée d'après le modèle).</param>
    public static long Usable(string? modelName, long? knownSize, long tokens)
    {
        var native = IsNativeExtended(modelName);
        var size = knownSize ?? (native ? Extended : Standard);
        var usable = native && size >= Extended ? AutoCompactExtended : size;
        // Déjà au-delà : la compaction a été réglée plus loin (/autocompact 1m, variante [1m]…).
        if (tokens > usable) usable = Math.Max(size, tokens > Standard ? Extended : Standard);
        return usable;
    }

    private static bool Version(string text, out int major, out int minor)
    {
        minor = 0;
        var parts = text.Split('.', 2);
        return int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out major) &&
               (parts.Length < 2 || int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out minor));
    }
}
