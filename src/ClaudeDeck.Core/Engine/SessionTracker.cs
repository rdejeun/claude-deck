using System.Text.Json;
using ClaudeDeck.Core.Model;
using ClaudeDeck.Core.Util;

namespace ClaudeDeck.Core.Engine;

/// <summary>
/// Machine à états des sessions Claude Code, alimentée par les hooks HTTP et la status line.
/// Thread-safe : toutes les mutations passent par un verrou unique.
/// </summary>
public sealed class SessionTracker
{
    private readonly object _gate = new();
    private readonly Dictionary<string, Session> _sessions = new(StringComparer.Ordinal);
    private readonly TimeProvider _time;
    /// <summary>Taille de fenêtre de contexte observée par modèle (status line).</summary>
    private readonly Dictionary<string, long> _windowByModel = new(StringComparer.Ordinal);
    /// <summary>Sessions terminées (SessionEnd) : une status line tardive ne doit pas les recréer.</summary>
    private readonly Dictionary<string, DateTimeOffset> _ended = new(StringComparer.Ordinal);
    /// <summary>Sessions vues une première fois comme remplacées dans leur processus.</summary>
    private readonly HashSet<string> _replaced = new(StringComparer.Ordinal);

    /// <summary>Outils qui, par nature, attendent une réponse de l'utilisateur.</summary>
    private static readonly HashSet<string> UserFacingTools = new(StringComparer.Ordinal)
    {
        "AskUserQuestion",
        "ExitPlanMode",
    };

    public SessionTracker(TimeProvider? time = null) => _time = time ?? TimeProvider.System;

    private static bool IsQuestionTool(string? tool) => tool is not null && UserFacingTools.Contains(tool);

    private static bool MentionsQuestion(string? text) =>
        text is not null && (text.Contains("question", StringComparison.OrdinalIgnoreCase) ||
                             text.Contains("AskUserQuestion", StringComparison.Ordinal) ||
                             text.Contains("plan", StringComparison.OrdinalIgnoreCase) && text.Contains("approv", StringComparison.OrdinalIgnoreCase));

    /// <summary>Délai après lequel une session « terminée » non consultée redevient « au repos ». Zéro = jamais.</summary>
    public TimeSpan DoneFadeAfter { get; set; } = TimeSpan.FromMinutes(30);

    /// <summary>Délai sans aucun événement après lequel une session est oubliée.</summary>
    public TimeSpan ForgetAfter { get; set; } = TimeSpan.FromHours(12);

    /// <summary>Levé (hors verrou) à chaque changement visible.</summary>
    public event Action? Changed;

    public IReadOnlyList<SessionSnapshot> Snapshot()
    {
        List<SessionSnapshot> list;
        lock (_gate) list = _sessions.Values.Select(s => s.Snapshot()).ToList();

        // Plusieurs conversations dans le même dossier : leur titre les distingue mieux que le nom du dossier.
        foreach (var twins in list.GroupBy(s => s.DisplayName, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1).ToList())
            foreach (var s in twins)
                if (!string.IsNullOrWhiteSpace(s.Title)) list[list.IndexOf(s)] = s with { TileName = s.Title };
        return list;
    }

    /// <summary>Le nom affiché reste celui du dossier de départ, quels que soient les cd de Claude ou le worktree d'un sous-agent.</summary>
    private static void TrackDirectory(Session s, string? cwd, bool fromSubagent)
    {
        if (string.IsNullOrEmpty(cwd)) return;
        s.ProjectDir ??= ProjectDirectory.FromTranscript(cwd, s.TranscriptPath);
        if (s.Cwd is not null && (fromSubagent || !s.CwdProvisional)) return;
        s.Cwd = cwd;
        s.CwdProvisional = fromSubagent;
    }

    /// <summary>
    /// Complète les sessions avec la liste officielle <c>claude agents --json</c> : titre généré, et retrait des sessions
    /// fantômes (leur processus héberge désormais une autre conversation, deux lectures de suite).
    /// </summary>
    public void ApplyRunningSessions(IReadOnlyList<RunningSession> running)
    {
        var changed = false;
        lock (_gate)
        {
            var byId = running.Where(r => r.SessionId is not null).GroupBy(r => r.SessionId!).ToDictionary(g => g.Key, g => g.First());
            var pids = running.Where(r => r.Pid is not null && r.SessionId is not null).Select(r => r.Pid!.Value).ToHashSet();
            foreach (var s in _sessions.Values.ToList())
            {
                if (byId.TryGetValue(s.Id, out var match))
                {
                    _replaced.Remove(s.Id);
                    if (match.Title is null || match.Title == s.GeneratedTitle) continue;
                    s.GeneratedTitle = match.Title;
                    changed = true;
                }
                else if (s.Client is { } client && pids.Contains(client.Pid))
                {
                    if (_replaced.Add(s.Id)) continue;
                    _replaced.Remove(s.Id);
                    _sessions.Remove(s.Id);
                    Log.Info($"Session {s.Id} « {s.DisplayName} » retirée : le processus {client.Pid} héberge une autre conversation");
                    changed = true;
                }
                else
                {
                    _replaced.Remove(s.Id);
                }
            }
        }
        if (changed) Changed?.Invoke();
    }

    public int Count
    {
        get { lock (_gate) return _sessions.Count; }
    }

    /// <summary>Traite le JSON d'entrée d'un hook Claude Code.</summary>
    public void HandleHook(JsonElement payload, ClientProcess? client = null)
    {
        var sessionId = payload.Str("session_id");
        var eventName = payload.Str("hook_event_name");
        if (string.IsNullOrEmpty(sessionId) || string.IsNullOrEmpty(eventName)) return;

        var now = _time.GetUtcNow();
        bool changed;
        lock (_gate)
        {
            if (eventName == "SessionEnd")
            {
                changed = _sessions.Remove(sessionId, out var ended);
                _ended[sessionId] = now;
                if (ended is not null)
                    Log.Info($"Fin de session {sessionId} « {ended.DisplayName} » ({payload.Str("reason") ?? "?"}) — sessions suivies : {_sessions.Count}");
            }
            else
            {
                var isNew = !_sessions.TryGetValue(sessionId, out var existing);
                var s = existing ?? new Session(sessionId, now);
                if (isNew) _sessions[sessionId] = s;

                _ended.Remove(sessionId);
                s.LastEventAt = now;
                var transcript = payload.Str("transcript_path");
                if (!string.IsNullOrEmpty(transcript)) s.TranscriptPath = transcript;
                TrackDirectory(s, payload.Str("cwd"), fromSubagent: !string.IsNullOrEmpty(payload.Str("agent_id")));
                if (client is not null && (s.Client is null || s.Client.Pid != client.Pid)) s.Client = client;
                if (isNew)
                    Log.Info($"Nouvelle session {sessionId} « {s.DisplayName} » ({eventName}" +
                             $"{(payload.Str("source") is { } src ? " " + src : "")}) cwd={s.Cwd} " +
                             $"processus={client?.Name ?? "?"}#{client?.Pid.ToString() ?? "?"} — sessions suivies : {_sessions.Count}");

                Apply(s, eventName, payload, now);
                changed = true;
            }
        }

        if (changed) Changed?.Invoke();
    }

    private void Apply(Session s, string eventName, JsonElement p, DateTimeOffset now)
    {
        // Champ agent_id : événement émis depuis un sous-agent.
        var agentId = p.Str("agent_id") is { Length: > 0 } a ? a : null;

        if (agentId is null)
        {
            // Modèle et fenêtre de contexte de l'agent principal (dans un sous-agent, ce sont ceux du sous-agent).
            if (eventName != "SessionStart" && ModelName.Format(p.Str("model")) is { } model)
            {
                s.Model = model;
                s.ModelFromHook = true;
            }
            if (p.Obj("context_window")?.Num("context_window_size") is { } size && size > 0)
            {
                s.ContextWindowSize = (long)size;
                if (s.Model is not null) _windowByModel[s.Model] = (long)size;
            }
            s.SessionName = p.Str("session_title") ?? s.SessionName;
        }
        else if (eventName is "Stop" or "StopFailure" or "Interrupt")
        {
            return; // ne concerne pas l'agent principal
        }

        // Fin d'un outil encore en vol au moment de l'interruption.
        if (s.Interrupted && eventName is "PostToolUse" or "PostToolUseFailure") return;

        if (agentId is not null && eventName is not ("SubagentStart" or "SubagentStop"))
        {
            var resting = s.State is SessionState.Done or SessionState.Idle or SessionState.BackgroundTask;
            if (p.Str("agent_type") == "web-fetch")
            {
                // Sous-agent intégré dont Claude Code ne signale ni le début ni la fin : le suivre laisserait la session
                // « au travail » pour toujours.
                if (resting && eventName != "PermissionRequest") return;
            }
            else
            {
                // Il travaille encore, même si l'agent principal a fini : retour « au travail », chrono du tour repris.
                s.RunningAgentIds.Add(agentId);
                if (resting)
                {
                    s.AwaitingBackgroundAgents = true;
                    s.TurnStartedAt ??= s.LastTurnStartedAt ?? now;
                    SetState(s, SessionState.Working, now);
                }
            }
        }

        switch (eventName)
        {
            case "SessionStart":
                s.Model = ModelName.Format(p.Str("model")) ?? s.Model;
                if (p.Str("source") == "compact")
                {
                    // Redémarrage qui conclut une compaction : on reprend là où l'on en était.
                    EndCompaction(s, now);
                    break;
                }
                // Ce hook passe par un programme lancé en arrière-plan : il peut arriver après le premier prompt.
                if (s.TurnStartedAt is { } started && now - started < LateSessionStart) break;
                // Une reprise ou un /clear repart au repos.
                s.CurrentTool = null;
                s.TurnStartedAt = null;
                s.Interrupted = false;
                ForgetAgentsAndWaits(s);
                SetState(s, SessionState.Idle, now);
                s.PromptSince = now;
                break;

            case "UserPromptSubmit":
                s.Interrupted = false;
                s.ExpiredWait = null;
                // Un agent d'arrière-plan peut attendre une réponse pendant que l'on parle à l'agent principal.
                if (s.AwaitingBackgroundAgents) s.Waits.RemoveAll(w => w.AgentId is null);
                else s.Waits.Clear();
                s.TurnStartedAt = now;
                s.CurrentTool = null;
                s.AwaitingBackgroundAgents = false;
                Settle(s, now);
                break;

            case "PreToolUse":
            {
                var tool = p.Str("tool_name");
                s.Interrupted = false;
                s.TurnStartedAt ??= now;
                if (tool is not null) s.LastTool = tool;
                // L'agent qui attendait passe à la suite : la demande est réglée (y compris refusée, ce qu'aucun
                // événement ne signale). Juste après la demande, c'est plutôt un outil lancé en parallèle.
                s.Waits.RemoveAll(w => w.Concerns(agentId) && (w.Tool is null || now - w.Since > ParallelTools));
                if (s.ExpiredWait?.Concerns(agentId) == true) s.ExpiredWait = null;
                if (IsQuestionTool(tool))
                    AddWait(s, agentId, tool, WaitReason.Question, QuestionTitleOf(tool, p.Obj("tool_input")), now);
                if (s.Waits.Count == 0) s.CurrentTool = tool;
                Settle(s, now, fromSubagent: agentId is not null);
                break;
            }

            case "PermissionRequest":
            {
                // Dans l'extension VS Code (et Claude Desktop), les questions passent aussi par le circuit des
                // permissions : un PermissionRequest pour AskUserQuestion / ExitPlanMode est une question.
                var tool = p.Str("tool_name");
                if (tool is not null) s.LastTool = tool;
                var question = IsQuestionTool(tool);
                AddWait(s, agentId, tool, question ? WaitReason.Question : WaitReason.Permission,
                    question ? QuestionTitleOf(tool, p.Obj("tool_input")) : null, now);
                Settle(s, now);
                break;
            }

            case "PostToolUse":
            case "PostToolUseFailure":
            case "PermissionDenied":
            {
                var tool = p.Str("tool_name");
                bool Answered(PendingWait w) => w.Concerns(agentId) && (w.Tool is null || tool is null || w.Tool == tool);
                s.Waits.RemoveAll(Answered);
                if (s.ExpiredWait is { } expired && Answered(expired)) s.ExpiredWait = null;
                if (s.Waits.Count == 0) s.CurrentTool = null;
                s.TurnStartedAt ??= now;
                Settle(s, now, fromSubagent: agentId is not null);
                break;
            }

            case "Notification":
                switch (p.Str("notification_type"))
                {
                    case "permission_prompt":
                        // Rappel envoyé ~6 s après une demande restée sans réponse. Il porte le type « permission » même
                        // pour une question : on garde ce que l'on sait déjà de l'attente.
                        if (s.Waits.Count == 0)
                        {
                            var isQuestion = IsQuestionTool(s.CurrentTool) ||
                                             MentionsQuestion(p.Str("message")) || MentionsQuestion(p.Str("title"));
                            s.Waits.Add(s.ExpiredWait ??
                                        new PendingWait(agentId, null, isQuestion ? WaitReason.Question : WaitReason.Permission, now));
                        }
                        s.ExpiredWait = null;
                        foreach (var w in s.Waits) w.Reminded = true;
                        Settle(s, now);
                        break;
                    case "elicitation_dialog":
                    case "elicitation_url_dialog":
                    case "agent_needs_input":
                        // Formulaire MCP : à défaut d'en-tête, le titre (ou le message) de la notification.
                        if (!s.Waits.Any(w => w.Reason == WaitReason.Question))
                            AddWait(s, agentId, null, WaitReason.Question, p.Str("title") ?? p.Str("message"), now);
                        Settle(s, now);
                        break;
                    case "elicitation_response":
                    case "elicitation_complete":
                        if (s.Waits.RemoveAll(w => w.Tool is null && w.Reason == WaitReason.Question) > 0) Settle(s, now);
                        break;
                    case "idle_prompt":
                        // Claude attend une saisie : si l'on croyait qu'il travaillait (ou attendait une réponse), le tour
                        // a été interrompu (Échap) sans événement Stop.
                        // Ce rappel n'est envoyé que lorsqu'aucun agent d'arrière-plan ne tourne plus.
                        if (s.AwaitingBackgroundAgents)
                        {
                            ForgetAgentsAndWaits(s);
                            EndTurn(s, now);
                            SetState(s, SessionState.Done, now);
                        }
                        else if (IsActive(s.State))
                        {
                            ForgetAgentsAndWaits(s);
                            EndTurn(s, now);
                            SetState(s, SessionState.Idle, now);
                        }
                        break;
                }
                break;

            case "Interrupt":
                // Échap, bouton d'arrêt, refus qui met fin au tour : aucun Stop ne suivra. Un agent d'arrière-plan
                // survivant ranimera la session à son prochain outil.
                if (!IsActive(s.State)) break;
                s.Interrupted = true;
                ForgetAgentsAndWaits(s);
                EndTurn(s, now);
                SetState(s, SessionState.Idle, now);
                break;

            case "Stop":
            {
                // « Stop » = l'agent principal a fini de répondre, pas forcément la fin du travail : des agents lancés
                // en arrière-plan peuvent continuer. La session reste alors « au travail » et le chrono continue.
                // La liste « background_tasks » fait foi ; si elle manque (versions anciennes), on se fie aux
                // sous-agents démarrés (SubagentStart) dont on n'a pas encore reçu le SubagentStop.
                // Sans agent restant mais avec une commande shell de fond : état « tâche de fond », chrono conservé.
                s.CurrentTool = null;
                s.ExpiredWait = null;
                s.Waits.RemoveAll(w => w.AgentId is null);
                var background = CountBackgroundAgents(p);
                s.BackgroundAgents = background ?? 0;
                ReadShells(s, p);
                if (background is null) s.BackgroundShells = 0;
                if (background == 0) s.RunningAgentIds.Clear();
                if (background > 0 || s.RunningAgentIds.Count > 0)
                {
                    s.AwaitingBackgroundAgents = true;
                    Settle(s, now);
                }
                else
                {
                    ForgetAgentsAndWaits(s);
                    FinishOrWaitForShells(s, now);
                }
                break;
            }

            case "StopFailure":
                s.Waits.Clear();
                s.ExpiredWait = null;
                s.ErrorKind = p.Str("error");
                EndTurn(s, now);
                SetState(s, SessionState.Error, now);
                break;

            case "PostModelSwitch":
                if (ModelName.Format(p.Str("to_model")) is { } switched)
                {
                    s.Model = switched;
                    s.ModelFromHook = true;
                    s.ContextWindowSize = null;
                }
                break;

            case "SubagentStart":
                if (agentId is not null) s.RunningAgentIds.Add(agentId);
                break;

            case "SubagentStop":
            {
                // Claude Code envoie aussi SubagentStop pour ses agents internes (suggestions, /btw) sans SubagentStart :
                // on ne retire que des agents connus, au lieu de décrémenter un compteur.
                if (agentId is not null)
                {
                    s.RunningAgentIds.Remove(agentId);
                    s.Waits.RemoveAll(w => w.AgentId == agentId);
                }

                // La compaction est menée par un agent interne (agent_type vide) : sa fin conclut la compaction,
                // même quand PostCompact n'est pas envoyé.
                if (s.State == SessionState.Compacting && string.IsNullOrEmpty(p.Str("agent_type"))) EndCompaction(s, now);

                // La liste « background_tasks » de ce SubagentStop contient encore l'agent qui s'arrête : on l'en retire.
                // (seulement pour un vrai sous-agent : les agents internes, sans type, ne figurent pas dans cette liste).
                var isRealSubagent = agentId is not null && !string.IsNullOrEmpty(p.Str("agent_type"));
                if (CountBackgroundAgents(p, excludeStoppingAgent: isRealSubagent ? agentId : null) is { } background)
                {
                    s.BackgroundAgents = background;
                    // L'agent principal a fini : plus aucun sous-agent ne peut tourner hors de cette liste.
                    if (background == 0 && s.AwaitingBackgroundAgents) s.RunningAgentIds.Clear();
                    ReadShells(s, p);
                }
                else if (s.RunningAgentIds.Count == 0)
                {
                    s.BackgroundAgents = 0;
                }

                if (s.AwaitingBackgroundAgents && s.BackgroundAgents == 0 && s.RunningAgentIds.Count == 0)
                {
                    ForgetAgentsAndWaits(s);
                    FinishOrWaitForShells(s, now);
                }
                else if (s.State == SessionState.BackgroundTask && s.BackgroundShells == 0)
                {
                    FinishOrWaitForShells(s, now);
                }
                else if (s.State == SessionState.Waiting)
                {
                    Settle(s, now);
                }
                break;
            }

            case "PreCompact":
                // Compaction du contexte d'un sous-agent : la session principale n'est pas concernée.
                if (agentId is not null) break;
                // Compaction d'une session au repos (souvent automatique) : rien à signaler, la tuile reste « > ».
                if (s.State == SessionState.Idle) break;
                if (s.State != SessionState.Compacting) s.StateBeforeCompact = s.State;
                SetState(s, SessionState.Compacting, now);
                break;

            case "PostCompact":
                if (agentId is null) EndCompaction(s, now);
                break;
        }
    }

    /// <summary>
    /// Délai après lequel une permission sans rappel est considérée comme accordée : Claude Code n'envoie aucun événement
    /// quand l'utilisateur accepte, mais rappelle au bout de ~6 s une demande restée sans réponse.
    /// </summary>
    public TimeSpan PermissionReminderDelay { get; set; } = TimeSpan.FromSeconds(8);

    /// <summary>Un autre outil du même agent dans ce délai a été lancé en parallèle de celui qui attend.</summary>
    private static readonly TimeSpan ParallelTools = TimeSpan.FromSeconds(3);

    /// <summary>Retard toléré du hook SessionStart sur le premier prompt.</summary>
    private static readonly TimeSpan LateSessionStart = TimeSpan.FromSeconds(10);

    private static bool IsActive(SessionState state) =>
        state is SessionState.Working or SessionState.Waiting or SessionState.Compacting;

    private static void AddWait(Session s, string? agentId, string? tool, WaitReason reason, string? title, DateTimeOffset now)
    {
        s.ExpiredWait = null;
        var known = s.Waits.Find(w => w.AgentId == agentId && w.Tool == tool);
        if (known is null)
        {
            known = new PendingWait(agentId, tool, reason, now);
            s.Waits.Add(known);
        }
        else if (reason == WaitReason.Permission)
        {
            known.Since = now; // nouvelle demande pour le même outil
            known.Reminded = false;
        }
        known.Title = title ?? known.Title;
    }

    private static void ForgetAgentsAndWaits(Session s)
    {
        s.Waits.Clear();
        s.ExpiredWait = null;
        s.RunningAgentIds.Clear();
        s.BackgroundAgents = 0;
        s.AwaitingBackgroundAgents = false;
    }

    /// <summary>État d'un tour en cours : en attente tant qu'une demande n'a pas de réponse, sinon au travail.</summary>
    /// <param name="fromSubagent">L'activité d'un sous-agent n'interrompt pas la compaction de l'agent principal.</param>
    private static void Settle(Session s, DateTimeOffset now, bool fromSubagent = false)
    {
        if (s.Waits.Count > 0)
        {
            var shown = s.Waits[0];
            if (shown.Tool is not null) s.CurrentTool = shown.Tool;
            SetState(s, SessionState.Waiting, now, shown.Reason);
            if (shown.Reason == WaitReason.Question) s.QuestionTitle = shown.Title;
            return;
        }
        if (fromSubagent && s.State == SessionState.Compacting) return;
        s.TurnStartedAt ??= now;
        SetState(s, SessionState.Working, now);
    }

    /// <summary>Commandes shell d'arrière-plan : nombre et ligne de commande, si la liste est fournie.</summary>
    private static void ReadShells(Session s, JsonElement p)
    {
        if (CountBackgroundShells(p) is not { } shells) return;
        s.BackgroundShells = shells;
        s.ShellCommand = shells == 0 ? null : p.GetProperty("background_tasks").EnumerateArray().Where(IsRunningShell)
            .Select(t => t.Str("command") ?? t.Str("description")).FirstOrDefault(c => !string.IsNullOrWhiteSpace(c));
    }

    /// <summary>Fin du travail de Claude : « tâche de fond » si une commande shell tourne encore, sinon « Terminé ».</summary>
    private static void FinishOrWaitForShells(Session s, DateTimeOffset now)
    {
        if (s.BackgroundShells > 0)
        {
            s.CurrentTool = null;
            s.TurnStartedAt ??= s.LastTurnStartedAt ?? now; // le chrono continue
            SetState(s, SessionState.BackgroundTask, now);
            return;
        }
        EndTurn(s, now);
        SetState(s, SessionState.Done, now);
    }

    /// <summary>Commandes shell d'arrière-plan en cours d'après « background_tasks », ou null si la liste est absente.</summary>
    internal static int? CountBackgroundShells(JsonElement p)
    {
        if (!p.TryGetProperty("background_tasks", out var tasks) || tasks.ValueKind != JsonValueKind.Array) return null;
        return tasks.EnumerateArray().Count(IsRunningShell);
    }

    private static bool IsRunningShell(JsonElement t) =>
        t.Str("type") is "shell" or "local_bash" &&
        t.Str("status") is not ("completed" or "failed" or "killed" or "cancelled");

    /// <summary>Fin de compaction : au travail si un tour est en cours, sinon l'état d'avant (terminé, erreur) ou au repos.</summary>
    private static void EndCompaction(Session s, DateTimeOffset now)
    {
        if (s.State != SessionState.Compacting) return;
        if (s.Waits.Count > 0)
        {
            Settle(s, now);
            return;
        }
        var next = s.StateBeforeCompact == SessionState.BackgroundTask ? SessionState.BackgroundTask
            : s.TurnStartedAt is not null || s.AwaitingBackgroundAgents ? SessionState.Working
            : s.StateBeforeCompact is SessionState.Done or SessionState.Error ? s.StateBeforeCompact
            : SessionState.Idle;
        SetState(s, next, now);
    }

    /// <summary>Une compaction sans nouvelles depuis ce délai est considérée terminée (filet de sécurité).</summary>
    public TimeSpan CompactionTimeout { get; set; } = TimeSpan.FromMinutes(3);

    /// <summary>
    /// Types de tâches d'arrière-plan qui sont du travail d'agent. Les tâches « shell » (serveur lancé en fond…),
    /// « monitor » et « MCP task » peuvent tourner indéfiniment : elles ne gardent pas la session « au travail ».
    /// </summary>
    private static readonly HashSet<string> AgentTaskTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "subagent", "workflow", "teammate", "cloud session",
        // Noms internes, quand Claude Code ne connaît pas de libellé.
        "local_agent", "local_workflow", "in_process_teammate", "remote_agent",
    };

    /// <summary>Nombre d'agents en cours d'après « background_tasks », ou null si le champ est absent.</summary>
    /// <param name="excludeStoppingAgent">
    /// Pour un SubagentStop : identifiant de l'agent qui s'arrête, encore listé « running ». L'entrée de même id est
    /// ignorée ; à défaut de correspondance, une entrée « subagent » est retirée du compte.
    /// </param>
    internal static int? CountBackgroundAgents(JsonElement p, string? excludeStoppingAgent = null)
    {
        if (!p.TryGetProperty("background_tasks", out var tasks) || tasks.ValueKind != JsonValueKind.Array) return null;
        var count = 0;
        var selfExcluded = false;
        foreach (var t in tasks.EnumerateArray())
        {
            var type = t.Str("type");
            var status = t.Str("status");
            var finished = status is not null &&
                           (status.Equals("completed", StringComparison.OrdinalIgnoreCase) ||
                            status.Equals("failed", StringComparison.OrdinalIgnoreCase) ||
                            status.Equals("killed", StringComparison.OrdinalIgnoreCase) ||
                            status.Equals("cancelled", StringComparison.OrdinalIgnoreCase));
            if (type is null || !AgentTaskTypes.Contains(type) || finished) continue;
            var id = t.Str("id");
            if (!selfExcluded && !string.IsNullOrEmpty(excludeStoppingAgent) && id is not null &&
                (id == excludeStoppingAgent || id.Contains(excludeStoppingAgent, StringComparison.Ordinal)))
            {
                selfExcluded = true;
                continue;
            }
            count++;
        }
        if (excludeStoppingAgent is not null && !selfExcluded && count > 0 && IsSubagentListed(tasks)) count--;
        return count;
    }

    private static bool IsSubagentListed(JsonElement tasks) =>
        tasks.EnumerateArray().Any(t => t.Str("type") is "subagent" or "local_agent");

    private static void EndTurn(Session s, DateTimeOffset now)
    {
        if (s.TurnStartedAt is { } start)
        {
            s.LastTurnDuration = now - start;
            s.LastTurnStartedAt = start;
        }
        s.TurnStartedAt = null;
        s.CurrentTool = null;
    }

    private static void SetState(Session s, SessionState state, DateTimeOffset now, WaitReason reason = WaitReason.None)
    {
        if (s.State != state || s.WaitReason != reason) s.StateSince = now;
        s.State = state;
        if (state is SessionState.Working or SessionState.Waiting) s.PromptSince = null;
        else if (state != SessionState.Compacting) s.PromptSince ??= now;
        s.WaitReason = state == SessionState.Waiting ? reason : WaitReason.None;
        if (s.WaitReason != WaitReason.Question) s.QuestionTitle = null;
        if (state != SessionState.Error) s.ErrorKind = null;
    }

    /// <summary>
    /// Titre court d'une question : « header » de la première question d'AskUserQuestion (≤ 12 caractères, conçu pour
    /// une étiquette), sinon le début de son texte ; « Plan » pour la validation d'un plan.
    /// </summary>
    internal static string? QuestionTitleOf(string? tool, JsonElement? input)
    {
        if (tool == "ExitPlanMode") return "Plan";
        if (input is not { } i || !i.TryGetProperty("questions", out var qs) || qs.ValueKind != JsonValueKind.Array) return null;
        foreach (var q in qs.EnumerateArray())
        {
            var header = q.Str("header");
            if (!string.IsNullOrWhiteSpace(header)) return header.Trim();
            var text = q.Str("question");
            if (!string.IsNullOrWhiteSpace(text)) return text.Trim();
        }
        return null;
    }

    /// <summary>Met à jour une session à partir du JSON reçu par la status line (modèle, contexte, coût).</summary>
    public void HandleStatusLine(JsonElement payload)
    {
        var sessionId = payload.Str("session_id");
        if (string.IsNullOrEmpty(sessionId)) return;
        var now = _time.GetUtcNow();
        lock (_gate)
        {
            if (!_sessions.TryGetValue(sessionId, out var s))
            {
                if (_ended.ContainsKey(sessionId)) return;
                // La status line peut précéder le premier hook (ex. : daemon démarré en cours de session).
                s = new Session(sessionId, now);
                _sessions[sessionId] = s;
            }

            var ws = payload.Obj("workspace");
            s.Cwd ??= ws?.Str("project_dir") ?? ws?.Str("current_dir") ?? payload.Str("cwd");
            s.ProjectDir = ws?.Str("project_dir") ?? s.ProjectDir;
            s.SessionName = payload.Str("session_name") ?? s.SessionName;
            // Même mise en forme que les autres sources, pour que le nom n'alterne pas de l'une à l'autre.
            s.Model = ModelName.Format(payload.Obj("model")?.Str("id")) ?? payload.Obj("model")?.Str("display_name") ?? s.Model;
            var ctxWindow = payload.Obj("context_window");
            if (ctxWindow?.Num("used_percentage") is { } pct)
            {
                s.ContextUsedPercent = pct;
                s.ContextEstimated = false;
                s.ContextFromStatusLineAt = now;
            }
            // Mémorise la taille de fenêtre par modèle, pour les sessions sans status line (extension VS Code).
            if (ctxWindow?.Num("context_window_size") is { } size && size > 0 &&
                ModelName.Format(payload.Obj("model")?.Str("id")) is { } key)
                _windowByModel[key] = (long)size;
            s.CostUsd = payload.Obj("cost")?.Num("total_cost_usd") ?? s.CostUsd;
        }
        Changed?.Invoke();
    }

    /// <summary>
    /// Met à jour modèle et remplissage du contexte à partir des transcripts (seule source pour l'extension VS Code) :
    /// après chaque nouvel événement (au plus toutes les 4 s), et toutes les 15 s pendant le travail.
    /// La lecture des fichiers se fait hors verrou.
    /// </summary>
    public void RefreshFromTranscripts(Func<string, TranscriptInfo?> read)
    {
        var now = _time.GetUtcNow();
        var minGap = TimeSpan.FromSeconds(4);
        List<(string Id, string Path)> due;
        lock (_gate)
        {
            due = _sessions.Values
                .Where(s => s.TranscriptPath is not null)
                .Where(s => s.ModelProbedAt is null
                    || (now - s.ModelProbedAt > minGap && (s.Model is null || s.LastEventAt > s.ModelProbedAt))
                    || (s.State is SessionState.Working && now - s.ModelProbedAt > TimeSpan.FromSeconds(15)))
                .Select(s => (s.Id, s.TranscriptPath!))
                .ToList();
            foreach (var (id, _) in due) _sessions[id].ModelProbedAt = now;
        }

        var changed = false;
        foreach (var (id, path) in due)
        {
            TranscriptInfo? info;
            try { info = read(path); }
            catch { continue; }
            if (info is null) continue;
            var model = ModelName.Format(info.ModelId);
            lock (_gate)
            {
                if (!_sessions.TryGetValue(id, out var s)) continue;
                if (model is not null && s.Model != model && !(s.ModelFromHook && s.Model is not null))
                {
                    s.Model = model;
                    changed = true;
                }

                // La status line (CLI) fait foi tant qu'elle est récente ; sinon, estimation depuis le transcript.
                var statusLineFresh = s.ContextFromStatusLineAt is { } at && now - at < TimeSpan.FromMinutes(2);
                if (!statusLineFresh && info.ContextTokens is { } tokens && tokens > 0)
                {
                    var key = s.Model ?? model;
                    var known = s.ContextWindowSize ?? (key is not null && _windowByModel.TryGetValue(key, out var w) ? w : (long?)null);
                    var window = ContextWindows.Usable(key, known, tokens);
                    var pct = Math.Min(100.0, tokens * 100.0 / window);
                    if (s.ContextUsedPercent != pct || s.ContextEstimated != (known is null))
                    {
                        s.ContextUsedPercent = pct;
                        s.ContextEstimated = known is null;
                        changed = true;
                    }
                }
            }
        }
        if (changed) Changed?.Invoke();
    }

    /// <summary>L'utilisateur a consulté la session (appui sur la touche) : « terminé » ou « erreur » repasse au repos.</summary>
    public void Acknowledge(string sessionId)
    {
        var now = _time.GetUtcNow();
        bool changed = false;
        lock (_gate)
        {
            if (_sessions.TryGetValue(sessionId, out var s) && s.State is SessionState.Done or SessionState.Error)
            {
                SetState(s, SessionState.Idle, now);
                changed = true;
            }
        }
        if (changed) Changed?.Invoke();
    }

    /// <summary>Maintenance périodique : estompage des sessions terminées, oubli des sessions mortes ou silencieuses.</summary>
    public void Sweep(Func<ClientProcess, bool>? isAlive = null)
    {
        var now = _time.GetUtcNow();
        bool changed = false;
        lock (_gate)
        {
            foreach (var (id, at) in _ended.ToList())
                if (now - at > TimeSpan.FromMinutes(10)) _ended.Remove(id);

            foreach (var s in _sessions.Values.ToList())
            {
                var dead = s.Client is not null && isAlive is not null && !isAlive(s.Client);
                if (dead || now - s.LastEventAt > ForgetAfter)
                {
                    _sessions.Remove(s.Id);
                    Log.Info($"Session {s.Id} « {s.DisplayName} » retirée : " +
                             (dead ? $"processus {s.Client?.Name}#{s.Client?.Pid} terminé" : "aucun événement depuis 12 h"));
                    changed = true;
                    continue;
                }

                // Permission sans rappel : l'utilisateur a répondu, l'outil est en cours.
                var granted = s.Waits.FindLast(w => w is { Reason: WaitReason.Permission, Tool: not null, Reminded: false } &&
                                                    now - w.Since > PermissionReminderDelay);
                if (granted is not null)
                {
                    s.Waits.Remove(granted);
                    s.ExpiredWait = granted;
                    if (s.State == SessionState.Waiting) Settle(s, now);
                    changed = true;
                }

                if (s.State == SessionState.Compacting && now - s.LastEventAt > CompactionTimeout)
                {
                    EndCompaction(s, now);
                    changed = true;
                }

                if (DoneFadeAfter > TimeSpan.Zero &&
                    s.State is SessionState.Done or SessionState.Error &&
                    now - s.StateSince > DoneFadeAfter)
                {
                    SetState(s, SessionState.Idle, now);
                    changed = true;
                }
            }
        }
        if (changed) Changed?.Invoke();
    }
}
