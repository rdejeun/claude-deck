namespace ClaudeDeck.Core.Model;

public enum SessionState
{
    /// <summary>Session ouverte, rien en cours.</summary>
    Idle,
    /// <summary>Claude travaille (prompt en cours, outil en cours).</summary>
    Working,
    /// <summary>Claude attend une action de l'utilisateur (permission, question).</summary>
    Waiting,
    /// <summary>Claude a terminé sa réponse (événement Stop), pas encore vu par l'utilisateur.</summary>
    Done,
    /// <summary>Compaction du contexte en cours.</summary>
    Compacting,
    /// <summary>Le tour s'est terminé sur une erreur API (StopFailure).</summary>
    Error,
    /// <summary>Tour de Claude terminé, mais une commande lancée en arrière-plan (shell) tourne encore.</summary>
    BackgroundTask,
}

public enum WaitReason
{
    None,
    Permission,
    Question,
}

/// <summary>Processus client (Claude Code) identifié à partir de la connexion TCP du hook.</summary>
public sealed record ClientProcess(int Pid, DateTime? StartTimeUtc, string? Name);

/// <summary>État d'une session Claude Code tel que vu par le daemon. Muté uniquement par <see cref="Engine.SessionTracker"/>.</summary>
public sealed class Session
{
    public Session(string id, DateTimeOffset now)
    {
        Id = id;
        CreatedAt = now;
        LastEventAt = now;
        StateSince = now;
        PromptSince = now;
    }

    public string Id { get; }
    public DateTimeOffset CreatedAt { get; }

    /// <summary>Premier dossier de travail connu de l'agent principal (figé : « cwd » suit ensuite les cd de Claude).</summary>
    public string? Cwd { get; set; }
    /// <summary><see cref="Cwd"/> vient d'un sous-agent, faute de mieux : à remplacer dès que possible.</summary>
    public bool CwdProvisional { get; set; }
    public string? ProjectDir { get; set; }
    /// <summary>Nom donné par l'utilisateur (/rename, --name).</summary>
    public string? SessionName { get; set; }
    /// <summary>Titre généré, lu dans <c>claude agents --json</c>.</summary>
    public string? GeneratedTitle { get; set; }
    public string? Model { get; set; }

    public SessionState State { get; set; } = SessionState.Idle;
    public DateTimeOffset StateSince { get; set; }
    /// <summary>
    /// Depuis quand l'invite attend une commande de l'utilisateur (fin du dernier tour ou ouverture de la session), ou null
    /// pendant un tour. Contrairement à <see cref="StateSince"/>, ne change pas quand « terminé » passe « au repos ».
    /// </summary>
    public DateTimeOffset? PromptSince { get; set; }
    public WaitReason WaitReason { get; set; }

    /// <summary>Demandes en attente de l'utilisateur ; la première est affichée.</summary>
    public List<PendingWait> Waits { get; } = [];
    /// <summary>Permission considérée comme accordée faute de rappel ; rétablie si le rappel arrive finalement.</summary>
    public PendingWait? ExpiredWait { get; set; }
    /// <summary>Le tour a été interrompu : les fins d'outils encore en vol ne doivent pas ranimer la session.</summary>
    public bool Interrupted { get; set; }
    /// <summary>Type d'erreur de StopFailure (« rate_limit », « server_error »…).</summary>
    public string? ErrorKind { get; set; }

    /// <summary>Outil en cours d'exécution (PreToolUse sans PostToolUse).</summary>
    public string? CurrentTool { get; set; }
    public string? LastTool { get; set; }

    /// <summary>Début du tour courant (UserPromptSubmit).</summary>
    public DateTimeOffset? TurnStartedAt { get; set; }
    /// <summary>Durée du dernier tour terminé.</summary>
    public TimeSpan? LastTurnDuration { get; set; }

    /// <summary>Sous-agents lancés (SubagentStart) et pas encore terminés, par agent_id.</summary>
    public HashSet<string> RunningAgentIds { get; } = new(StringComparer.Ordinal);

    /// <summary>Agents encore en cours en arrière-plan d'après le dernier Stop / SubagentStop (« background_tasks »).</summary>
    public int BackgroundAgents { get; set; }

    /// <summary>État avant la compaction en cours, rétabli à sa fin.</summary>
    public SessionState StateBeforeCompact { get; set; } = SessionState.Idle;

    /// <summary>Début du dernier tour terminé (pour reprendre le chrono si un sous-agent se manifeste après la fin du tour).</summary>
    public DateTimeOffset? LastTurnStartedAt { get; set; }

    /// <summary>L'agent principal a fini son tour (Stop) mais des agents travaillent encore en arrière-plan.</summary>
    public bool AwaitingBackgroundAgents { get; set; }

    /// <summary>Commandes shell d'arrière-plan en cours d'après la dernière liste « background_tasks ».</summary>
    public int BackgroundShells { get; set; }
    /// <summary>Ligne de commande de la première d'entre elles.</summary>
    public string? ShellCommand { get; set; }

    public int ActiveSubagents => Math.Max(RunningAgentIds.Count, BackgroundAgents);
    public double? ContextUsedPercent { get; set; }
    /// <summary>Taille de la fenêtre du modèle annoncée par les hooks (Claude Code ≥ 2.1.345).</summary>
    public long? ContextWindowSize { get; set; }
    /// <summary>Le modèle vient d'un hook : plus à jour que la dernière réponse du transcript.</summary>
    public bool ModelFromHook { get; set; }
    /// <summary>Le % de contexte est estimé (taille de fenêtre supposée) et non fourni par la status line.</summary>
    public bool ContextEstimated { get; set; }
    /// <summary>Dernière valeur de contexte fournie par la status line (prioritaire sur le transcript).</summary>
    public DateTimeOffset? ContextFromStatusLineAt { get; set; }
    public double? CostUsd { get; set; }

    public DateTimeOffset LastEventAt { get; set; }
    public ClientProcess? Client { get; set; }

    /// <summary>Titre court de la question en attente (champ « header » d'AskUserQuestion), ou null.</summary>
    public string? QuestionTitle { get; set; }

    /// <summary>Transcript JSONL de la session (champ transcript_path des hooks).</summary>
    public string? TranscriptPath { get; set; }

    /// <summary>Dernière lecture du modèle dans le transcript.</summary>
    public DateTimeOffset? ModelProbedAt { get; set; }

    /// <summary>Nom court affiché sur la touche.</summary>
    public string DisplayName
    {
        get
        {
            var dir = ProjectDir ?? Cwd;
            if (!string.IsNullOrWhiteSpace(dir))
            {
                var trimmed = dir.TrimEnd('/', '\\');
                var idx = trimmed.LastIndexOfAny(['/', '\\']);
                var name = idx >= 0 ? trimmed[(idx + 1)..] : trimmed;
                if (!string.IsNullOrWhiteSpace(name)) return name;
            }
            return Id.Length > 6 ? Id[..6] : Id;
        }
    }

    public SessionSnapshot Snapshot() => new(
        Id, DisplayName, Cwd, SessionName, Model, State, StateSince, WaitReason, CurrentTool, LastTool,
        TurnStartedAt, LastTurnDuration, ActiveSubagents, ContextUsedPercent, CostUsd, LastEventAt, Client, ContextEstimated,
        QuestionTitle, SessionName ?? GeneratedTitle, ErrorKind, ShellCommand, PromptSince: PromptSince);
}

/// <summary>Copie immuable d'une session, partagée avec le rendu et l'API web.</summary>
public sealed record SessionSnapshot(
    string Id,
    string DisplayName,
    string? Cwd,
    string? SessionName,
    string? Model,
    SessionState State,
    DateTimeOffset StateSince,
    WaitReason WaitReason,
    string? CurrentTool,
    string? LastTool,
    DateTimeOffset? TurnStartedAt,
    TimeSpan? LastTurnDuration,
    int ActiveSubagents,
    double? ContextUsedPercent,
    double? CostUsd,
    DateTimeOffset LastEventAt,
    ClientProcess? Client,
    bool ContextEstimated = false,
    string? QuestionTitle = null,
    string? Title = null,
    string? ErrorKind = null,
    string? ShellCommand = null,
    string? TileName = null,
    DateTimeOffset? PromptSince = null)
{
    /// <summary>Texte du haut de la touche : le dossier, ou le titre quand plusieurs conversations partagent ce dossier.</summary>
    public string TileLabel => TileName ?? DisplayName;
}
