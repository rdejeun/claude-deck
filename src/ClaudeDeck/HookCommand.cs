using System.Globalization;
using ClaudeDeck.Core.Config;
using ClaudeDeck.Core.Install;

namespace ClaudeDeck.App;

/// <summary>
/// <c>claude-deck.exe hook</c> : transmet au daemon le JSON d'un hook pour lequel Claude Code n'accepte pas le type
/// « http » (SessionStart). N'écrit rien : pour cet événement, toute sortie serait ajoutée au contexte de Claude.
/// </summary>
internal static class HookCommand
{
    public static int Run()
    {
        try
        {
            using var stdin = Console.OpenStandardInput();
            using var body = new MemoryStream();
            stdin.CopyTo(body);

            if (ConfigStore.ReadOnly(ConfigStore.DefaultDirectory()) is not { } cfg) return 0;

            using var http = new HttpClient { Timeout = TimeSpan.FromMilliseconds(1500) };
            using var req = new HttpRequestMessage(HttpMethod.Post, ClaudeSettingsInstaller.HookUrl(cfg.Port))
            {
                Content = new ByteArrayContent(body.ToArray()),
            };
            req.Headers.TryAddWithoutValidation(ClaudeSettingsInstaller.TokenHeader, cfg.Token);
            // La connexion vient de ce programme, qui disparaît aussitôt : le processus de la session est son parent
            // (lancé sans shell). 0 = inconnu.
            var parent = Native.SnapshotProcesses().TryGetValue(Environment.ProcessId, out var self) ? self.ParentPid : 0;
            req.Headers.TryAddWithoutValidation(ClaudeSettingsInstaller.ClientPidHeader, parent.ToString(CultureInfo.InvariantCulture));
            using var _ = http.Send(req);
        }
        catch
        {
            // Daemon arrêté : sans conséquence pour Claude Code.
        }
        return 0;
    }
}
