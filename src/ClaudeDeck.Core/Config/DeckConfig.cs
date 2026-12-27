using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using ClaudeDeck.Core.Util;

namespace ClaudeDeck.Core.Config;

/// <summary>Configuration persistée dans <c>%APPDATA%\ClaudeDeck\config.json</c>. Ne contient aucun secret.</summary>
public sealed class DeckConfig
{
    public const int CurrentSchemaVersion = 4;

    /// <summary>Version du format, pour migrer les anciens fichiers.</summary>
    public int SchemaVersion { get; set; }

    /// <summary>Port HTTP local (127.0.0.1) sur lequel Claude Code envoie ses hooks.</summary>
    public int Port { get; set; } = 47777;

    /// <summary>Jeton partagé avec les hooks (en-tête X-ClaudeDeck-Token) : empêche une page web de forger des événements.</summary>
    public string Token { get; set; } = NewToken();

    public DisplayConfig Display { get; set; } = new();
    public DeviceConfig Device { get; set; } = new();
    public PlanUsageConfig PlanUsage { get; set; } = new();
    public ApiConfig Api { get; set; } = new();
    public StatusLineConfig StatusLine { get; set; } = new();

    public static string NewToken() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
}

public sealed class DisplayConfig
{
    /// <summary>Luminosité normale (0-100).</summary>
    public int Brightness { get; set; } = 70;
    /// <summary>Luminosité en veille (0-100).</summary>
    public int DimBrightness { get; set; } = 10;
    /// <summary>Minutes sans activité avant la veille. 0 = jamais.</summary>
    public int DimAfterMinutes { get; set; } = 15;
    /// <summary>Éteint l'écran quand la session Windows est verrouillée.</summary>
    public bool OffWhenLocked { get; set; } = true;
    /// <summary>Minutes après lesquelles une session « terminée » non consultée repasse au repos. 0 = jamais.</summary>
    public int DoneFadeMinutes { get; set; } = 30;
    /// <summary>Images par seconde de l'affichage (animations). Le Stream Deck saute des images s'il ne suit pas.</summary>
    public int AnimationFps { get; set; } = 12;

    /// <summary>
    /// Animation de l'état « travaille » : <c>dots</c> (trois points en vague de l'extension VS Code, défaut),
    /// <c>asterisk</c> (astérisque de Claude Code), <c>ring</c> (anneau vectoriel) ou <c>gif</c> (fichier <see cref="WorkingAnimationPath"/>).
    /// </summary>
    public string WorkingAnimation { get; set; } = WorkingAnimations.Dots;

    /// <summary>GIF animé personnel, utilisé quand <see cref="WorkingAnimation"/> vaut <c>gif</c>.</summary>
    public string? WorkingAnimationPath { get; set; }

    /// <summary>Joue l'animation de démarrage (moins de 2 s) à la première connexion du Stream Deck.</summary>
    public bool StartupAnimation { get; set; } = true;

    /// <summary>
    /// Contenu de la touche en bas à droite : <c>logo</c> (défaut) ou <c>api</c> (dépense via l'Admin API, qui exige
    /// un compte d'organisation Console).
    /// </summary>
    public string BottomRightKey { get; set; } = BottomRightKeys.Logo;

    /// <summary>Image personnelle (PNG, JPG…) affichée par la touche logo à la place du motif par défaut. Null = motif.</summary>
    public string? LogoImagePath { get; set; }

    /// <summary>Adresse ouverte par un appui sur la touche logo (http/https uniquement). Vide = aucune action.</summary>
    public string? LogoUrl { get; set; } = "https://claude.ai/new";

    /// <summary>
    /// Force une nouvelle fenêtre du navigateur par défaut (Firefox, Chrome, Edge, Brave, Vivaldi, Opera reconnus).
    /// Faux (défaut) : ouverture standard de Windows, en général un nouvel onglet.
    /// </summary>
    public bool LogoUrlNewWindow { get; set; } = false;
}

public static class WorkingAnimations
{
    public const string Dots = "dots";
    public const string Asterisk = "asterisk";
    public const string Ring = "ring";
    public const string Gif = "gif";
}

public static class BottomRightKeys
{
    public const string Logo = "logo";
    public const string Api = "api";
}

public sealed class DeviceConfig
{
    /// <summary>Identifiants produit USB acceptés (Vendor Elgato 0x0FD9). 0x0063 = Mini, 0x0090 = Mini MK.2.</summary>
    public List<string> ProductIds { get; set; } = ["0x0063", "0x0090"];

    /// <summary>
    /// Transformation appliquée avant l'envoi au périphérique (rotation anti-horaire en degrés puis miroirs),
    /// identique à la bibliothèque python-elgato-streamdeck. À ajuster si la mire de test apparaît tournée.
    /// </summary>
    public int Rotation { get; set; } = 90;
    public bool FlipHorizontal { get; set; } = false;
    public bool FlipVertical { get; set; } = true;

    [JsonIgnore]
    public IReadOnlyList<int> ParsedProductIds =>
        ProductIds.Select(p => p.Trim())
            .Select(p => p.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                ? Convert.ToInt32(p[2..], 16)
                : int.Parse(p, System.Globalization.CultureInfo.InvariantCulture))
            .ToList();
}

public sealed class PlanUsageConfig
{
    /// <summary>
    /// Interroge en plus l'endpoint OAuth NON DOCUMENTÉ utilisé par Claude Code (/api/oauth/usage) : jauges même sans
    /// session CLI (extension VS Code), crédits d'utilisation, réinitialisations vues aussitôt. Activé par défaut depuis v3.
    /// </summary>
    public bool OAuthFallback { get; set; } = true;
    public int OAuthPollMinutes { get; set; } = 5;
    /// <summary>Âge (minutes) au-delà duquel une jauge est affichée grisée comme « ancienne ».</summary>
    public int StaleAfterMinutes { get; set; } = 30;
}

public sealed class ApiConfig
{
    public int PollMinutes { get; set; } = 15;
    /// <summary>Solde saisi par l'utilisateur (USD), ou null.</summary>
    public decimal? BalanceUsd { get; set; }
    /// <summary>Instant de la saisie du solde.</summary>
    public DateTimeOffset? BalanceSetAt { get; set; }
    /// <summary>Dépense déjà comptée pour la journée UTC de la saisie, au moment de la saisie.</summary>
    public decimal BalanceBaselineUsd { get; set; }
    /// <summary>Seuil d'alerte (rouge) du solde estimé.</summary>
    public decimal LowBalanceUsd { get; set; } = 5m;
}

public sealed class StatusLineConfig
{
    /// <summary>Commande de status line préexistante, exécutée et affichée à la place du texte par défaut.</summary>
    public string? ChainCommand { get; set; }
    /// <summary>Objet statusLine d'origine (JSON brut), restauré à la désinstallation.</summary>
    public string? OriginalStatusLineJson { get; set; }
}

public static class ConfigJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };
}

/// <summary>Chargement / sauvegarde atomique de la configuration.</summary>
public sealed class ConfigStore
{
    private readonly object _gate = new();

    public ConfigStore(string directory)
    {
        Directory = directory;
        System.IO.Directory.CreateDirectory(directory);
        Path = System.IO.Path.Combine(directory, "config.json");
        Current = Load();
    }

    public string Directory { get; }
    public string Path { get; }
    public DeckConfig Current { get; private set; }

    public event Action<DeckConfig>? Saved;

    /// <summary>Dossier par défaut : %APPDATA%\ClaudeDeck (Windows) ou ~/.config/ClaudeDeck.</summary>
    public static string DefaultDirectory() =>
        System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ClaudeDeck");

    private DeckConfig Load()
    {
        if (!File.Exists(Path))
        {
            var fresh = new DeckConfig { SchemaVersion = DeckConfig.CurrentSchemaVersion };
            Save(fresh);
            return fresh;
        }

        var cfg = Read(Path, attempts: 20, out var text, out var error);
        if (cfg is not null)
        {
            var generated = string.IsNullOrWhiteSpace(cfg.Token);
            if (generated) cfg.Token = DeckConfig.NewToken();
            if (Migrate(cfg) || generated) Save(cfg);
            return cfg;
        }

        // Fichier présent mais illisible (verrouillé, ou erreur de syntaxe après une modification à la main) : on n'y
        // touche pas. Le remplacer changerait le jeton, et tous les hooks installés seraient refusés.
        Log.Error($"Configuration illisible ({Path}) : réglages par défaut utilisés en attendant, fichier conservé. {error}");
        var fallback = new DeckConfig { SchemaVersion = DeckConfig.CurrentSchemaVersion };
        if (text is not null)
        {
            try { File.Copy(Path, Path + ".invalide", overwrite: true); } catch { /* ignoré */ }
            // Jeton et port restent en général lisibles : l'intégration continue de fonctionner.
            if (Regex.Match(text, "\"token\"\\s*:\\s*\"([^\"]+)\"") is { Success: true } t) fallback.Token = t.Groups[1].Value;
            if (Regex.Match(text, "\"port\"\\s*:\\s*(\\d+)") is { Success: true } m && int.TryParse(m.Groups[1].Value, out var port)) fallback.Port = port;
        }
        return fallback;
    }

    /// <summary>
    /// Lecture seule, sans jamais créer ni modifier le fichier : pour les commandes lancées par Claude Code
    /// (<c>statusline</c>, <c>hook</c>). Null si la configuration est absente ou illisible.
    /// </summary>
    public static DeckConfig? ReadOnly(string directory) =>
        Read(System.IO.Path.Combine(directory, "config.json"), attempts: 4, out _, out _);

    /// <summary>Lit le fichier, en réessayant s'il est momentanément verrouillé (antivirus, écriture en cours).</summary>
    private static DeckConfig? Read(string path, int attempts, out string? text, out string? error)
    {
        text = null;
        error = null;
        for (var attempt = 0; attempt < attempts; attempt++)
        {
            if (attempt > 0) Thread.Sleep(50);
            try
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(fs);
                text = reader.ReadToEnd();
                return JsonSerializer.Deserialize<DeckConfig>(text, ConfigJson.Options);
            }
            catch (JsonException ex)
            {
                error = ex.Message;
                return null;
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                return null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                error = ex.Message;
            }
        }
        return null;
    }

    /// <summary>
    /// Reprend le fichier tel qu'il est sur le disque : un autre processus (<c>claude-deck.exe install</c>) ou une
    /// modification à la main a pu le changer. Sans effet s'il est illisible.
    /// </summary>
    public void Reload()
    {
        lock (_gate)
        {
            if (Read(Path, attempts: 10, out _, out _) is not { } disk || string.IsNullOrWhiteSpace(disk.Token)) return;
            Migrate(disk);
            Current = disk;
        }
    }

    /// <summary>Met à niveau une configuration écrite par une version précédente. Retourne vrai si elle a changé.</summary>
    internal static bool Migrate(DeckConfig cfg)
    {
        if (cfg.SchemaVersion >= DeckConfig.CurrentSchemaVersion) return false;
        // v1 → v2 : animations fluides (l'ancienne valeur par défaut, 4 i/s, était trop lente pour l'astérisque).
        if (cfg.SchemaVersion < 2 && cfg.Display.AnimationFps == 4) cfg.Display.AnimationFps = 12;
        // v2 → v3 : la source OAuth fournit les crédits d'utilisation et les réinitialisations immédiates.
        if (cfg.SchemaVersion < 3) cfg.PlanUsage.OAuthFallback = true;
        // v3 → v4 : nouvelle animation de Claude Code ; un anneau ou un GIF choisi par l'utilisateur est conservé.
        if (cfg.SchemaVersion < 4 && cfg.Display.WorkingAnimation == WorkingAnimations.Asterisk) cfg.Display.WorkingAnimation = WorkingAnimations.Dots;
        cfg.SchemaVersion = DeckConfig.CurrentSchemaVersion;
        return true;
    }

    public void Update(Action<DeckConfig> mutate)
    {
        DeckConfig snapshot;
        lock (_gate)
        {
            Reload();
            mutate(Current);
            snapshot = Current;
            Save(snapshot);
        }
        Saved?.Invoke(snapshot);
    }

    private void Save(DeckConfig cfg)
    {
        lock (_gate)
        {
            Current = cfg;
            var tmp = $"{Path}.{Environment.ProcessId}.tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(cfg, ConfigJson.Options));
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    File.Move(tmp, Path, overwrite: true);
                    return;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < 20)
                {
                    Thread.Sleep(50); // fichier lu au même moment par un autre processus
                }
            }
        }
    }
}
