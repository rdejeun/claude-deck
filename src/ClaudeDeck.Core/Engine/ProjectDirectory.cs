namespace ClaudeDeck.Core.Engine;

/// <summary>
/// Retrouve le dossier où la session a été lancée. Le champ <c>cwd</c> des hooks suit Claude (cd, worktree d'un
/// sous-agent), alors que le transcript reste rangé dans <c>projects/&lt;dossier de départ, encodé&gt;/</c>.
/// </summary>
public static class ProjectDirectory
{
    /// <summary>Dossier parent de <paramref name="cwd"/> (ou lui-même) qui correspond au rangement du transcript, ou null.</summary>
    public static string? FromTranscript(string? cwd, string? transcriptPath)
    {
        if (string.IsNullOrEmpty(cwd) || string.IsNullOrEmpty(transcriptPath)) return null;
        var segments = transcriptPath.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length < 2) return null;
        var encoded = segments[^2];

        var dir = cwd.TrimEnd('/', '\\');
        while (dir.Length > 0)
        {
            if (Encode(dir).Equals(encoded, StringComparison.OrdinalIgnoreCase)) return dir;
            var cut = dir.LastIndexOfAny(['/', '\\']);
            if (cut <= 0) return null;
            dir = dir[..cut];
        }
        return null;
    }

    /// <summary>Claude Code remplace tout caractère autre qu'une lettre ou un chiffre ASCII par « - ».</summary>
    private static string Encode(string path) =>
        string.Create(path.Length, path, (span, p) =>
        {
            for (var i = 0; i < p.Length; i++) span[i] = char.IsAsciiLetterOrDigit(p[i]) ? p[i] : '-';
        });
}
