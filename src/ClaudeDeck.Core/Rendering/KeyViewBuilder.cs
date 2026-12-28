using System.Globalization;
using System.Text.RegularExpressions;
using ClaudeDeck.Core.Model;
using ClaudeDeck.Core.Usage;

namespace ClaudeDeck.Core.Rendering;

/// <summary>Traduit l'état métier (sessions, jauges) en <see cref="KeyView"/>. Sans dépendance au rendu : testable.</summary>
public sealed class KeyViewBuilder
{
    private static readonly CultureInfo Fr = CultureInfo.GetCultureInfo("fr-FR");

    private readonly TimeZoneInfo _zone;

    public KeyViewBuilder(TimeZoneInfo? zone = null) => _zone = zone ?? TimeZoneInfo.Local;

    public TimeSpan StaleAfter { get; set; } = TimeSpan.FromMinutes(30);

    // Palette (fond sombre : lisible sur les petits LCD, peu éblouissant).
    private static class C
    {
        public static readonly Rgb Black = Rgb.Hex(0x000000);
        // Au repos : gris neutre.
        public static readonly Rgb IdleBg = Rgb.Hex(0x1E1F23), IdleFg = Rgb.Hex(0xC9CBD0), IdleAccent = Rgb.Hex(0x9A9DA5), IdleMuted = Rgb.Hex(0x8A8D94);
        // Travaille : orange très sombre et saturé.
        public static readonly Rgb WorkBg = Rgb.Hex(0x3A1300), WorkFg = Rgb.Hex(0xFFE9DD), WorkAccent = Rgb.Hex(0xFF7A3D), WorkMuted = Rgb.Hex(0xFFB088);
        // En attente d'une réponse : bleu, clignotant (vif / sombre).
        public static readonly Rgb WaitOnBg = Rgb.Hex(0x1D5FE0), WaitOnFg = Rgb.Hex(0xFFFFFF);
        public static readonly Rgb WaitOffBg = Rgb.Hex(0x0B1F4A), WaitOffFg = Rgb.Hex(0xBFD4FF), WaitOffAccent = Rgb.Hex(0x60A5FA);
        public static readonly Rgb DoneBg = Rgb.Hex(0x0E3B23), DoneFg = Rgb.Hex(0xDCFCE7), DoneAccent = Rgb.Hex(0x4ADE80);
        public static readonly Rgb CompactBg = Rgb.Hex(0x2E1065), CompactFg = Rgb.Hex(0xEDE9FE), CompactAccent = Rgb.Hex(0xA78BFA);
        public static readonly Rgb ErrBg = Rgb.Hex(0x450A0A), ErrFg = Rgb.Hex(0xFEE2E2), ErrAccent = Rgb.Hex(0xF87171);
        // Limite du forfait atteinte : ambre, distinct d'une vraie panne.
        public static readonly Rgb LimitBg = Rgb.Hex(0x3A2600), LimitFg = Rgb.Hex(0xFEF3C7), LimitMuted = Rgb.Hex(0xFCD34D);
        public static readonly Rgb GaugeBg = Rgb.Hex(0x111318), GaugeFg = Rgb.Hex(0xF3F4F6), GaugeMuted = Rgb.Hex(0x9CA3AF);
        public static readonly Rgb StaleFg = Rgb.Hex(0x6B7280), StaleBar = Rgb.Hex(0x4B5563);
        public static readonly Rgb Green = Rgb.Hex(0x22C55E), Amber = Rgb.Hex(0xF59E0B), Red = Rgb.Hex(0xEF4444);
        public static readonly Rgb LowBalanceBg = Rgb.Hex(0x3B0A0A);
        public static readonly Rgb Orange = Rgb.Hex(0xF97316);
        public static readonly Rgb Blue = Rgb.Hex(0x3B82F6);
    }

    // ───────────────────────────── Sessions ─────────────────────────────

    /// <summary>Durée du clignotement d'une touche en attente (permission, question).</summary>
    public static readonly TimeSpan BlinkDuration = TimeSpan.FromSeconds(10);

    /// <summary>Animation de l'état « travaille ». Null = dessin vectoriel : trois points ou anneau.</summary>
    public SpriteAnimation? WorkingAnimation { get; set; }

    /// <summary>Sans <see cref="WorkingAnimation"/> : trois points en vague plutôt que l'anneau.</summary>
    public bool WorkingDots { get; set; }

    /// <summary>Les points avancent comme dans l'extension VS Code : 10 pas de 144 ms.</summary>
    private const int DotSteps = 10, DotStepMs = 144;

    /// <summary>Durée d'un cycle de l'animation « travaille », en millisecondes.</summary>
    public int WorkingCycleMs => WorkingAnimation?.TotalMs ?? (WorkingDots ? DotSteps * DotStepMs : 1000);

    /// <summary>Heure à laquelle la limite du forfait épuisée se réinitialise, ou null si aucune ne l'est.</summary>
    public DateTimeOffset? LimitResetsAt { get; set; }

    /// <summary>Retient la fin de la limite épuisée (la plus tardive si les deux le sont).</summary>
    public void TrackLimits(PlanUsageSnapshot plan, DateTimeOffset now) =>
        LimitResetsAt = new[] { plan.FiveHour, plan.SevenDay }
            .Where(w => w is not null && w.UsedPercent >= 99 && !w.HasReset(now)).Max(w => w!.ResetsAt);

    /// <param name="animMs">Horloge d'animation en millisecondes (clignotement, spinner, GIF).</param>
    /// <param name="phaseOffsetMs">Décalage propre à la touche, pour que plusieurs sessions ne s'animent pas en phase.</param>
    public KeyView Session(SessionSnapshot? s, DateTimeOffset now, long animMs, int hiddenCount = 0, int hiddenWaiting = 0, long phaseOffsetMs = 0)
    {
        KeyView view;
        if (s is null)
        {
            view = new KeyView { Background = C.Black, Foreground = Rgb.Hex(0x3F3F46), Muted = Rgb.Hex(0x3F3F46), Main = "·" };
        }
        else
        {
            var title = s.TileLabel;
            // Clignotement à 1 Hz pendant les 10 premières secondes d'une attente, puis bleu vif fixe.
            var blinkOn = now - s.StateSince >= BlinkDuration || animMs / 500 % 2 == 0;
            var phase = WorkingDots
                ? (animMs + phaseOffsetMs) / DotStepMs % DotSteps / (double)DotSteps
                : (animMs + phaseOffsetMs) % 1000 / 1000.0;
            var sprite = WorkingAnimation?.FrameAt(animMs + phaseOffsetMs);
            view = s.State switch
            {
                SessionState.Working => new KeyView
                {
                    Background = C.WorkBg, Foreground = C.WorkFg, Accent = C.WorkAccent, Muted = C.WorkMuted,
                    Title = title,
                    Icon = sprite is not null ? KeyIcon.None : WorkingDots ? KeyIcon.Dots : KeyIcon.Spinner,
                    SpinnerPhase = sprite is null ? phase : 0,
                    IconSprite = sprite,
                    IconSuffix = s.ActiveSubagents > 0 ? $"×{s.ActiveSubagents}" : null,
                    // Le modèle (graisse normale) pendant tout le travail ; l'activité et le chrono en dessous.
                    Main = s.Model ?? "Claude",
                    MainRegular = true,
                    Sub = s.TurnStartedAt is { } t ? Chrono(now - t) : null,
                    SubMono = true,
                },
                SessionState.BackgroundTask => new KeyView
                {
                    // Mêmes couleurs que le travail ; roue crantée lente (un tour en 8 s, par pas bien visibles de 1/24) ;
                    // la commande qui tourne.
                    Background = C.WorkBg, Foreground = C.WorkFg, Accent = C.WorkAccent, Muted = C.WorkMuted,
                    Title = title,
                    Icon = KeyIcon.Gear,
                    SpinnerPhase = Math.Floor((animMs + phaseOffsetMs) % 8000 / 8000.0 * 24) / 24,
                    Main = ShellLabel(s.ShellCommand), MainRegular = true,
                    Sub = s.TurnStartedAt is { } bt ? Chrono(now - bt) : null,
                    SubMono = true,
                },
                SessionState.Waiting => new KeyView
                {
                    Background = blinkOn ? C.WaitOnBg : C.WaitOffBg,
                    Foreground = blinkOn ? C.WaitOnFg : C.WaitOffFg,
                    Accent = blinkOn ? C.WaitOnFg : C.WaitOffAccent,
                    Muted = blinkOn ? C.WaitOnFg : C.WaitOffFg,
                    Title = title,
                    // Pas de légende : l'icône (triangle = permission, « ? » = question) suffit.
                    Icon = s.WaitReason == WaitReason.Question ? KeyIcon.Question : KeyIcon.Alert,
                    // Question : son titre ; autorisation : l'outil concerné.
                    Sub = s.WaitReason == WaitReason.Question
                        ? s.QuestionTitle
                        : s.CurrentTool is { } tool ? ToolLabel(tool) : Duration(now - s.StateSince),
                },
                SessionState.Done => new KeyView
                {
                    Background = C.DoneBg, Foreground = C.DoneFg, Accent = C.DoneAccent, Muted = Rgb.Hex(0x86EFAC),
                    Title = title, Icon = KeyIcon.Check,
                    Sub = Ago(now - s.StateSince),
                },
                SessionState.Compacting => new KeyView
                {
                    Background = C.CompactBg, Foreground = C.CompactFg, Accent = C.CompactAccent, Muted = Rgb.Hex(0xC4B5FD),
                    // Icône animée (cycle de 1,6 s), texte et chrono harmonisés avec la tuile de travail.
                    Title = title, Icon = KeyIcon.Compress,
                    SpinnerPhase = (animMs + phaseOffsetMs) % 1600 / 1600.0,
                    Main = "Compaction", MainRegular = true,
                    Sub = Chrono(now - s.StateSince), SubMono = true,
                },
                SessionState.Error when s.ErrorKind == "rate_limit" => new KeyView
                {
                    Background = C.LimitBg, Foreground = C.LimitFg, Accent = C.Amber, Muted = C.LimitMuted,
                    Title = title, Icon = KeyIcon.Clock, Main = "Limite", MainRegular = true,
                    // Heure de retour si une limite du forfait est épuisée ; sinon simple excès de débit passager.
                    Sub = LimitResetsAt is { } back ? "→ " + ResetLabel(back, now, weekly: false) : Ago(now - s.StateSince),
                },
                SessionState.Error => new KeyView
                {
                    Background = C.ErrBg, Foreground = C.ErrFg, Accent = C.ErrAccent, Muted = Rgb.Hex(0xFCA5A5),
                    Title = title, Icon = KeyIcon.Cross, Main = ErrorLabel(s.ErrorKind), MainRegular = true,
                    Sub = Ago(now - s.StateSince),
                },
                _ => new KeyView
                {
                    Background = C.IdleBg, Foreground = C.IdleFg, Accent = C.IdleAccent, Muted = C.IdleMuted,
                    Title = title, Icon = KeyIcon.Prompt,
                    Main = s.Model ?? "Claude", MainRegular = true,
                    // Heure depuis laquelle l'invite attend une commande.
                    Sub = TimeZoneInfo.ConvertTime(s.PromptSince ?? s.StateSince, _zone).ToString("HH:mm", CultureInfo.InvariantCulture),
                    SubMono = true,
                },
            };
            // Contexte consommé, à droite de la ligne du bas ; absent quand elle est déjà prise (outil, question, heure de retour).
            if (s.ContextUsedPercent is { } used && s.State != SessionState.Waiting && s.ErrorKind != "rate_limit")
            {
                var percent = (int)Math.Round(Math.Clamp(used, 0, 100));
                view = view with
                {
                    Percent = percent,
                    // Estompé par rapport au temps, plus important ; mêmes seuils d'alerte que les jauges.
                    PercentColor = percent >= 90 ? GaugeColor(percent) : Mix(view.Background, view.Muted, 0.6),
                    // « il y a 3 min » ne tiendrait pas à côté.
                    Sub = s.State is SessionState.Done or SessionState.Error ? ShortAgo(now - s.StateSince) : view.Sub,
                };
            }
        }

        if (hiddenCount > 0)
        {
            view = view with
            {
                Badge = $"+{hiddenCount}",
                BadgeColor = hiddenWaiting > 0 ? C.Blue : Rgb.Hex(0x4B5563),
                BottomStripe = hiddenWaiting > 0 ? C.Blue : null,
            };
        }
        return view;
    }

    /// <summary>Bleu jusqu'à 90 %, orange jusqu'à 95 %, rouge au-delà.</summary>
    private static Rgb GaugeColor(double percent) => percent >= 95 ? C.Red : percent >= 90 ? C.Orange : C.Blue;

    private static Rgb Mix(Rgb a, Rgb b, double f)
    {
        byte Lerp(byte x, byte y) => (byte)Math.Round(x + (y - x) * f);
        return new Rgb(Lerp(a.R, b.R), Lerp(a.G, b.G), Lerp(a.B, b.B));
    }

    /// <summary>Nom d'outil court et lisible.</summary>
    public static string ToolLabel(string tool)
    {
        if (tool.StartsWith("mcp__", StringComparison.Ordinal))
        {
            var parts = tool.Split("__", StringSplitOptions.RemoveEmptyEntries);
            return parts.Length >= 2 ? Capitalize(parts[1]) : "MCP";
        }
        return tool switch
        {
            "Bash" or "BashOutput" or "KillShell" or "PowerShell" => "Terminal",
            "Read" => "Lecture",
            "Edit" or "MultiEdit" or "NotebookEdit" => "Édition",
            "Write" => "Écriture",
            "Grep" or "Glob" or "LS" => "Recherche",
            "WebFetch" => "Web",
            "WebSearch" => "Web",
            "Task" or "Agent" => "Agent",
            "TodoWrite" or "TaskCreate" or "TaskUpdate" => "Tâches",
            "AskUserQuestion" => "Question",
            "ExitPlanMode" => "Plan",
            "Skill" => "Skill",
            _ => tool,
        };
    }

    /// <summary>Cause d'une erreur (champ « error » de StopFailure), en un mot.</summary>
    public static string ErrorLabel(string? kind) => kind switch
    {
        "rate_limit" => "Limite",
        "server_error" => "Serveur",
        "authentication_failed" or "oauth_org_not_allowed" or "cloud_credential_error" => "Connexion",
        "account_on_hold" => "Compte",
        "billing_error" => "Paiement",
        "invalid_request" => "Requête",
        "model_not_found" => "Modèle",
        "max_output_tokens" => "Trop long",
        _ => "Erreur API",
    };

    /// <summary>
    /// Partie parlante d'une ligne de commande : « cd app &amp;&amp; npm run dev -- --port 3000 | tee log » → « npm run dev ».
    /// </summary>
    public static string ShellLabel(string? command)
    {
        const string fallback = "Shell";
        if (string.IsNullOrWhiteSpace(command)) return fallback;
        foreach (var part in Regex.Split(command, @"&&|\|\|?|;|\r?\n"))
        {
            var words = Regex.Matches(part, "\"[^\"]*\"|'[^']*'|\\S+").Select(m => m.Value.Trim('"', '\'')).ToList();
            // Variables d'environnement, « & » de PowerShell et enveloppes qui n'apprennent rien.
            while (words.Count > 0)
            {
                if (Regex.IsMatch(words[0], @"^\w+=") || words[0] is "&" or "nohup" or "exec" or "time" or "sudo" or "npx") words.RemoveAt(0);
                else if (words[0] == "timeout") words.RemoveRange(0, Math.Min(2, words.Count));
                else break;
            }
            if (words.Count == 0 || words[0].StartsWith('#') || words[0].StartsWith('$') ||
                words[0] is "cd" or "pushd" or "export" or "set" or "source" or "." or "sleep" or "echo" or "mkdir" or "Set-Location") continue;

            var program = words[0].Split('/', '\\')[^1];
            if (program.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) program = program[..^4];
            if (program.Length == 0) continue;
            // Sous-commande et cible, jusqu'à la première option, redirection ou chemin.
            var rest = words.Skip(1).TakeWhile(w => Regex.IsMatch(w, @"^[\p{L}\p{N}_][\p{L}\p{N}_.:-]*$")).Take(2);
            var label = string.Join(' ', rest.Prepend(program));
            return label;
        }
        return fallback;
    }

    private static string Capitalize(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];

    /// <summary>Durée compacte : « 42 s », « 4:12 », « 1 h 05 ».</summary>
    public static string Duration(TimeSpan d)
    {
        if (d < TimeSpan.Zero) d = TimeSpan.Zero;
        if (d.TotalSeconds < 60) return $"{(int)d.TotalSeconds} s";
        if (d.TotalHours < 1) return $"{(int)d.TotalMinutes}:{d.Seconds:00}";
        return $"{(int)d.TotalHours} h {d.Minutes:00}";
    }

    /// <summary>Chrono du travail : « mm:ss », ou « h:mm:ss » au-delà d'une heure.</summary>
    public static string Chrono(TimeSpan d)
    {
        if (d < TimeSpan.Zero) d = TimeSpan.Zero;
        var h = (int)d.TotalHours;
        return h > 0 ? $"{h}:{d.Minutes:00}:{d.Seconds:00}" : $"{d.Minutes:00}:{d.Seconds:00}";
    }

    /// <summary>« à l'instant », « il y a 3 min », « il y a 2 h ».</summary>
    public static string Ago(TimeSpan d)
    {
        if (d.TotalSeconds < 45) return "à l'instant";
        if (d.TotalMinutes < 60) return $"il y a {Math.Max(1, (int)Math.Round(d.TotalMinutes))} min";
        if (d.TotalHours < 48) return $"il y a {(int)d.TotalHours} h";
        return $"il y a {(int)d.TotalDays} j";
    }

    /// <summary>Ancienneté sans « il y a » : « &lt; 1 min », « 3 min », « 2 h ».</summary>
    public static string ShortAgo(TimeSpan d) =>
        d.TotalSeconds < 45 ? "< 1 min" : Ago(d)["il y a ".Length..];

    // ───────────────────────────── Jauges forfait ─────────────────────────────

    public KeyView PlanWindow(string title, RateWindow? w, DateTimeOffset now, bool weekly)
    {
        var baseView = new KeyView
        {
            Background = C.GaugeBg, Foreground = C.GaugeFg, Muted = C.GaugeMuted, Title = title,
        };

        if (w is null)
            return baseView with { Main = "—", Bar = 0, BarColor = C.StaleBar, Sub = "en attente", Foreground = C.StaleFg };

        if (w.HasReset(now))
            return baseView with { Main = "—", Bar = 0, BarColor = C.StaleBar, Sub = "réinitialisé", Foreground = C.StaleFg };

        var stale = now - w.ObservedAt > StaleAfter;
        var pct = w.UsedPercent;
        // Bleu jusqu'à 90 %, orange jusqu'à 95 %, rouge au-delà.
        var color = stale ? C.StaleBar : GaugeColor(pct);
        return baseView with
        {
            Main = $"{(stale ? "~" : "")}{pct:0} %",
            Bar = Math.Clamp(pct / 100.0, 0, 1),
            BarColor = color,
            Foreground = stale ? C.StaleFg : C.GaugeFg,
            Sub = w.ResetsAt is { } r ? "→ " + ResetLabel(r, now, weekly) : null,
            Pace = w.ResetsAt is { } end && !stale ? Elapsed(end, now, weekly ? TimeSpan.FromDays(7) : TimeSpan.FromHours(5)) : null,
        };
    }

    /// <summary>
    /// Part écoulée de la fenêtre : une barre qui dépasse ce repère annonce une limite atteinte avant la réinitialisation.
    /// </summary>
    private static double Elapsed(DateTimeOffset end, DateTimeOffset now, TimeSpan length) =>
        // Arrondi au pixel (64 px de barre) : l'image n'est pas renvoyée au Stream Deck sans changement visible.
        Math.Round(Math.Clamp(1 - (end - now) / length, 0, 1) * 64) / 64;

    /// <summary>
    /// Tuiles « SESSION » et « SEMAINE » : comme <see cref="PlanWindow"/>, sauf quand la limite est épuisée (100 %) et que
    /// les crédits d'utilisation sont activés : la tuile affiche alors le solde de crédits (reste jusqu'au plafond mensuel).
    /// </summary>
    public KeyView SessionWindow(RateWindow? w, UsageCredits? credits, DateTimeOffset now) =>
        WindowOrCredits(PlanWindow("SESSION", w, now, weekly: false), w, credits, now);

    /// <inheritdoc cref="SessionWindow"/>
    public KeyView WeekWindow(RateWindow? w, UsageCredits? credits, DateTimeOffset now) =>
        WindowOrCredits(PlanWindow("SEMAINE", w, now, weekly: true), w, credits, now);

    private KeyView WindowOrCredits(KeyView plain, RateWindow? w, UsageCredits? credits, DateTimeOffset now)
    {
        if (w is null || w.HasReset(now) || w.UsedPercent < 100 || credits is not { Enabled: true } c) return plain;

        var stale = now - c.ObservedAt > StaleAfter;
        // Solde : crédits prépayés si connus, sinon reste jusqu'au plafond mensuel, sinon dépense du mois.
        var amount = c.Balance ?? c.Remaining ?? c.Used ?? 0;
        var view = plain with
        {
            Main = (stale ? "~" : "") + Money(amount, c.Currency),
            MainMoney = true,
            Sub = plain.Sub, // « → 18:43 » : retour au forfait
            Pace = null,
        };

        if (c.MonthlyLimit is not null)
        {
            // Plafond mensuel fixé : la jauge montre la part du plafond dépensée.
            var pct = c.UsedPercent ?? 0;
            return view with
            {
                Bar = Math.Clamp(pct / 100.0, 0, 1),
                BarColor = stale ? C.StaleBar : GaugeColor(pct),
            };
        }

        // Pas de plafond : avec la recharge automatique, avertissement à la place de la jauge ;
        // sans, jauge pleine en rouge jusqu'à la réinitialisation de la session.
        return c.AutoReload == true
            ? view with { Bar = 0, BarText = "RECHARGE AUTO", BarTextColor = C.Amber, BarColor = C.Amber }
            : view with { Bar = 1, BarColor = stale ? C.StaleBar : C.Red };
    }

    /// <summary>Montant dans une devise : « 37,60 € », « 37,60 $ », « 12,00 CHF ».</summary>
    public static string Money(decimal amount, string currency)
    {
        var symbol = currency.ToUpperInvariant() switch
        {
            "EUR" => "€",
            "USD" => "$",
            "GBP" => "£",
            var other => other,
        };
        if (amount < 0) return "−" + Money(-amount, currency);
        return (amount >= 1000 ? amount.ToString("0", Fr) : amount.ToString("0.00", Fr)) + " " + symbol;
    }

    /// <summary>Heure locale de réinitialisation ; avec le jour si ce n'est pas aujourd'hui.</summary>
    public string ResetLabel(DateTimeOffset resetsAt, DateTimeOffset now, bool weekly)
    {
        var local = TimeZoneInfo.ConvertTime(resetsAt, _zone);
        var localNow = TimeZoneInfo.ConvertTime(now, _zone);
        var time = local.ToString("HH:mm", Fr);
        if (local.Date == localNow.Date && !weekly) return time;
        if (local.Date == localNow.Date) return $"auj. {time}";
        if (local.Date == localNow.Date.AddDays(1) && !weekly) return $"dem. {time}";
        var day = local.ToString("ddd", Fr); // « jeu. »
        return $"{day} {time}";
    }

    // ───────────────────────────── API ─────────────────────────────

    public KeyView Api(ApiSpendSnapshot api, decimal lowBalanceUsd, DateTimeOffset now)
    {
        var view = new KeyView { Background = C.GaugeBg, Foreground = C.GaugeFg, Muted = C.GaugeMuted, Title = "API · 7 J" };
        if (!api.Configured)
            return view with { Main = "—", Sub = "clé à saisir", Foreground = C.StaleFg };

        if (api.Spend7dUsd is null)
            return view with { Main = "…", Sub = api.Error ?? "chargement", Foreground = C.StaleFg };

        var stale = api.FetchedAt is { } f && now - f > StaleAfter + StaleAfter;
        var low = api.BalanceEstimateUsd is { } b && b <= lowBalanceUsd;
        string sub;
        if (api.Error is not null) sub = api.Error;
        else if (api.BalanceEstimateUsd is { } bal) sub = $"solde ≈ {Money(bal)}";
        else sub = $"auj. {Money(api.TodayUsd ?? 0)}";

        return view with
        {
            Main = Money(api.Spend7dUsd.Value),
            MainMoney = true,
            Sub = sub,
            Background = low ? C.LowBalanceBg : C.GaugeBg,
            Foreground = stale ? C.StaleFg : C.GaugeFg,
            Muted = low ? Rgb.Hex(0xFCA5A5) : C.GaugeMuted,
        };
    }

    /// <summary>Montant en dollars au format français : « 4,12 $ », « 128 $ », « 1,2 k$ ».</summary>
    public static string Money(decimal usd)
    {
        if (usd < 0) return "−" + Money(-usd);
        if (usd >= 10_000) return (usd / 1000m).ToString("0", Fr) + " k$";
        if (usd >= 1_000) return (usd / 1000m).ToString("0.0", Fr) + " k$";
        if (usd >= 100) return usd.ToString("0", Fr) + " $";
        return usd.ToString("0.00", Fr) + " $";
    }

    // ───────────────────────────── Divers ─────────────────────────────

    /// <summary>
    /// Touche logo : image personnelle si fournie, sinon le logo par défaut embarqué (assets/logo/default-logo.png),
    /// et en dernier recours un motif vectoriel.
    /// </summary>
    public static KeyView Logo(KeyImage? custom) => (custom ?? LogoImageCache.Default) is { } image
        ? new KeyView { Image = image }
        : new KeyView { Background = Rgb.Hex(0x111318), Accent = Rgb.Hex(0xFF6330), Icon = KeyIcon.Spark };

    public static KeyView TestPattern(int index) => new()
    {
        Background = Rgb.Hex(0x1E3A8A), Foreground = Rgb.Hex(0xFFFFFF), Muted = Rgb.Hex(0xBFDBFE),
        TestPatternIndex = index,
    };

    public static KeyView Message(string title, string main, string? sub = null) => new()
    {
        Background = C.GaugeBg, Foreground = C.GaugeFg, Muted = C.GaugeMuted, Title = title, Main = main, Sub = sub,
    };
}
