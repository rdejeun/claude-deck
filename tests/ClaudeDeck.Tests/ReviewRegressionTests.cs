using System.Text.Json;
using ClaudeDeck.Core.Config;
using ClaudeDeck.Core.Engine;
using ClaudeDeck.Core.Model;
using ClaudeDeck.Core.Platform;
using ClaudeDeck.Core.Rendering;
using ClaudeDeck.Core.Usage;

namespace ClaudeDeck.Tests;

/// <summary>Défauts relevés par la revue de la v0.7.0.</summary>
public class ReviewSessionTests
{
    private readonly FakeTime _time = new();
    private readonly SessionTracker _t;
    private static readonly object NoTasks = new { background_tasks = Array.Empty<object>() };

    public ReviewSessionTests() => _t = new SessionTracker(_time);

    private SessionSnapshot One => Assert.Single(_t.Snapshot());
    private void Hook(string evt, object? extra = null, string id = "a") => _t.HandleHook(J.Hook(id, evt, extra));
    private void Wait(double seconds) { _time.Advance(TimeSpan.FromSeconds(seconds)); _t.Sweep(_ => true); }

    // ───── 1. Sous-agents dont la fin n'est pas signalée ─────

    [Fact]
    public void Web_fetch_agent_does_not_hold_the_session()
    {
        Hook("UserPromptSubmit");
        Hook("PreToolUse", new { tool_name = "WebFetch", agent_id = "w1", agent_type = "web-fetch" });
        Hook("PostToolUse", new { tool_name = "WebFetch", agent_id = "w1", agent_type = "web-fetch" });
        Hook("Stop"); // sans liste de tâches : seuls les agents suivis comptent
        Assert.Equal(SessionState.Done, One.State);
        Hook("PostToolUse", new { tool_name = "WebFetch", agent_id = "w1", agent_type = "web-fetch" });
        Assert.Equal(SessionState.Done, One.State); // ni réveil tardif
    }

    [Fact]
    public void Empty_task_list_overrides_agents_whose_stop_was_missed()
    {
        Hook("UserPromptSubmit");
        Hook("SubagentStart", new { agent_id = "s1", agent_type = "Explore" });
        Hook("Stop", NoTasks);
        Assert.Equal(SessionState.Done, One.State);
        Assert.Equal(0, One.ActiveSubagents);
    }

    // ───── 2. Interruption ─────

    [Fact]
    public void Interrupt_ends_the_turn_and_late_tool_results_do_not_revive_it()
    {
        Hook("UserPromptSubmit");
        Hook("PreToolUse", new { tool_name = "Bash" });
        Hook("Interrupt", new { source = "user", reason = "stop" });
        Assert.Equal(SessionState.Idle, One.State);
        Hook("PostToolUse", new { tool_name = "Bash" });
        Assert.Equal(SessionState.Idle, One.State);
        Hook("UserPromptSubmit");
        Hook("PreToolUse", new { tool_name = "Bash" });
        Hook("PostToolUse", new { tool_name = "Bash" });
        Assert.Equal(SessionState.Working, One.State);
    }

    [Theory]
    [InlineData("Interrupt")]
    [InlineData("Notification")]
    public void Escape_on_a_permission_clears_the_wait(string evt)
    {
        Hook("UserPromptSubmit");
        Hook("PermissionRequest", new { tool_name = "Bash" });
        Hook(evt, new { notification_type = "idle_prompt", reason = "permission_denied" });
        Assert.Equal(SessionState.Idle, One.State);
        Assert.Equal(WaitReason.None, One.WaitReason);
    }

    // ───── 3. Attentes effacées par une autre activité ─────

    [Fact]
    public void Subagent_activity_keeps_the_question_on_screen()
    {
        Hook("UserPromptSubmit");
        Hook("SubagentStart", new { agent_id = "s1", agent_type = "Explore" });
        Hook("PreToolUse", new { tool_name = "AskUserQuestion", tool_input = new { questions = new[] { new { header = "Base", question = "?" } } } });
        Wait(5);
        Hook("PreToolUse", new { tool_name = "Read", agent_id = "s1", agent_type = "Explore" });
        Hook("PostToolUse", new { tool_name = "Read", agent_id = "s1", agent_type = "Explore" });
        Hook("Notification", new { notification_type = "permission_prompt", message = "Claude needs your permission" });
        Assert.Equal((SessionState.Waiting, WaitReason.Question, "Base"), (One.State, One.WaitReason, One.QuestionTitle));
        Wait(3600); // une question n'expire pas
        Assert.Equal(SessionState.Waiting, One.State);
        Hook("PostToolUse", new { tool_name = "AskUserQuestion" });
        Assert.Equal(SessionState.Working, One.State);
    }

    [Fact]
    public void Parallel_tool_result_does_not_answer_the_permission()
    {
        Hook("UserPromptSubmit");
        Hook("PreToolUse", new { tool_name = "Read" });
        Hook("PermissionRequest", new { tool_name = "WebFetch" });
        Hook("PostToolUse", new { tool_name = "Read" });
        Assert.Equal((SessionState.Waiting, "WebFetch"), (One.State, One.CurrentTool));
        Hook("PostToolUse", new { tool_name = "WebFetch" });
        Assert.Equal(SessionState.Working, One.State);
    }

    [Fact]
    public void Two_waits_are_shown_one_after_the_other()
    {
        Hook("UserPromptSubmit");
        Hook("PermissionRequest", new { tool_name = "Bash", agent_id = "s1", agent_type = "x" });
        Hook("PermissionRequest", new { tool_name = "Edit", agent_id = "s2", agent_type = "x" });
        Assert.Equal("Bash", One.CurrentTool);
        Hook("PostToolUse", new { tool_name = "Bash", agent_id = "s1", agent_type = "x" });
        Assert.Equal((SessionState.Waiting, "Edit"), (One.State, One.CurrentTool));
        Hook("SubagentStop", new { agent_id = "s2", agent_type = "x" });
        Assert.Equal(SessionState.Working, One.State);
    }

    [Fact]
    public void Refused_permission_is_cleared_by_the_next_tool()
    {
        Hook("UserPromptSubmit");
        Hook("PermissionRequest", new { tool_name = "Bash" });
        Hook("Notification", new { notification_type = "permission_prompt" });
        Wait(20);
        Assert.Equal(SessionState.Waiting, One.State);
        Hook("PreToolUse", new { tool_name = "Read" });
        Assert.Equal((SessionState.Working, "Read"), (One.State, One.CurrentTool));
    }

    [Fact]
    public void Mcp_form_ends_with_its_response()
    {
        Hook("UserPromptSubmit");
        Hook("Notification", new { notification_type = "elicitation_dialog", title = "Compte" });
        Assert.Equal((WaitReason.Question, "Compte"), (One.WaitReason, One.QuestionTitle));
        Hook("Notification", new { notification_type = "elicitation_response" });
        Assert.Equal(SessionState.Working, One.State);
    }

    // ───── 4. Permission accordée, commande longue ─────

    [Fact]
    public void Granted_permission_without_reminder_goes_back_to_work()
    {
        Hook("UserPromptSubmit");
        Hook("PreToolUse", new { tool_name = "Bash" });
        Hook("PermissionRequest", new { tool_name = "Bash" });
        Wait(5);
        Assert.Equal(SessionState.Waiting, One.State);
        Wait(5);
        Assert.Equal(SessionState.Working, One.State);
        // Terminal : chaque frappe repousse le rappel, qui peut donc arriver après coup.
        Hook("Notification", new { notification_type = "permission_prompt" });
        Assert.Equal((SessionState.Waiting, WaitReason.Permission, "Bash"), (One.State, One.WaitReason, One.CurrentTool));
        Wait(600);
        Assert.Equal(SessionState.Waiting, One.State);
        Hook("PostToolUse", new { tool_name = "Bash" });
        Assert.Equal(SessionState.Working, One.State);
    }

    // ───── 5. Nom de la tuile ─────

    [Fact]
    public void Tile_name_survives_cd_and_subagent_worktrees()
    {
        void At(string cwd, string? agent = null) => _t.HandleHook(J.E(new
            { session_id = "a", hook_event_name = "PreToolUse", tool_name = "Bash", cwd, agent_id = agent, agent_type = agent }));
        At(@"C:\Dev\passavant\.claude\worktrees\agent-a1b2", agent: "s1"); // daemon démarré en cours de route
        At(@"C:\Dev\passavant");
        At(@"C:\Dev\passavant\src\api");
        At(@"C:\Dev\passavant\.claude\worktrees\agent-a1b2", agent: "s1");
        Assert.Equal("passavant", One.DisplayName);
    }

    [Theory]
    [InlineData(@"C:\Dev\passavant\src\api", @"C:\Users\x\.claude\projects\C--Dev-passavant\1.jsonl", @"C:\Dev\passavant")]
    [InlineData("/home/user/mon.projet/a", "/root/.claude/projects/-home-user-mon-projet/1.jsonl", "/home/user/mon.projet")]
    [InlineData("/ailleurs", "/root/.claude/projects/-home-user/1.jsonl", null)]
    [InlineData("/x", null, null)]
    public void Project_directory_is_deduced_from_the_transcript(string cwd, string? transcript, string? expected) =>
        Assert.Equal(expected, ProjectDirectory.FromTranscript(cwd, transcript));

    // ───── 6. Contexte et modèle ─────

    [Fact]
    public void Context_is_measured_against_the_compaction_threshold()
    {
        _t.HandleHook(J.E(new { session_id = "a", hook_event_name = "PreToolUse", cwd = "/x", transcript_path = "/t", tool_name = "Read",
            model = "claude-opus-5-5", context_window = new { context_window_size = 1_000_000 } }));
        // Modèle d'un sous-agent : ne remplace pas celui de la session.
        _t.HandleHook(J.E(new { session_id = "a", hook_event_name = "PreToolUse", tool_name = "Read", agent_id = "s", agent_type = "x",
            model = "claude-haiku-4-5", context_window = new { context_window_size = 200_000 } }));
        _t.RefreshFromTranscripts(_ => new TranscriptInfo("claude-opus-5-5", 150_000));
        Assert.Equal(("Opus 5.5", 37.5, false), (One.Model, One.ContextUsedPercent, One.ContextEstimated));
    }

    [Theory]
    [InlineData("Opus 5.5", 1_000_000L, 100_000, 400_000)]
    [InlineData("Opus 5.5", null, 100_000, 400_000)]
    [InlineData("Opus 4.6", null, 100_000, 200_000)]
    [InlineData("Opus 4.6", 1_000_000L, 100_000, 1_000_000)]
    [InlineData("Haiku 4.5", null, 100_000, 200_000)]
    [InlineData("Opus 5.5", 1_000_000L, 450_000, 1_000_000)] // compaction repoussée par l'utilisateur
    [InlineData(null, null, 250_000, 1_000_000)]
    public void Usable_window(string? model, long? known, long tokens, long expected) =>
        Assert.Equal(expected, ContextWindows.Usable(model, known, tokens));

    [Fact]
    public void Model_name_does_not_alternate_between_sources()
    {
        _t.HandleHook(J.E(new { session_id = "a", hook_event_name = "UserPromptSubmit", cwd = "/x", transcript_path = "/t" }));
        _t.HandleStatusLine(J.E(new { session_id = "a", model = new { id = "claude-opus-5-5", display_name = "Opus" } }));
        Assert.Equal("Opus 5.5", One.Model);
    }

    // ───── 7. Compaction d'un sous-agent ─────

    [Fact]
    public void Subagent_compaction_is_not_the_sessions()
    {
        Hook("UserPromptSubmit");
        Hook("PreCompact", new { trigger = "auto", agent_id = "s1", agent_type = "Explore" });
        Assert.Equal(SessionState.Working, One.State);
    }

    // ───── 8. SessionStart asynchrone ─────

    [Fact]
    public void Late_session_start_does_not_reset_a_running_turn()
    {
        Hook("UserPromptSubmit");
        _time.Advance(TimeSpan.FromSeconds(1));
        Hook("SessionStart", new { source = "startup", model = "claude-opus-5-5" });
        Assert.Equal((SessionState.Working, "Opus 5.5"), (One.State, One.Model));
        _time.Advance(TimeSpan.FromMinutes(1));
        Hook("SessionStart", new { source = "clear" });
        Assert.Equal(SessionState.Idle, One.State);
    }

    // ───── 9. Touches stables ─────

    [Fact]
    public void Four_busy_sessions_do_not_reshuffle_the_keys()
    {
        var slots = new SlotAllocator(3);
        string[] ids = ["s1", "s2", "s3", "s4"];
        foreach (var id in ids) Hook("UserPromptSubmit", id: id);
        var first = slots.Allocate(_t.Snapshot()).Slots.Select(s => s?.Id).ToList();
        for (var n = 0; n < 40; n++)
        {
            _time.Advance(TimeSpan.FromMilliseconds(500));
            Hook("PreToolUse", new { tool_name = "Read" }, ids[n % 4]);
            Assert.Equal(first, slots.Allocate(_t.Snapshot()).Slots.Select(s => s?.Id));
        }
        // Une session en attente prend toujours la place d'une session au travail.
        var hidden = ids.Single(i => !first.Contains(i));
        Hook("PermissionRequest", new { tool_name = "Bash" }, hidden);
        Assert.Contains(hidden, slots.Allocate(_t.Snapshot()).Slots.Select(s => s?.Id));
    }

    // ───── Sessions fantômes et titres ─────

    [Fact]
    public void Late_status_line_does_not_resurrect_an_ended_session()
    {
        Hook("UserPromptSubmit");
        Hook("SessionEnd", new { reason = "other" });
        _t.HandleStatusLine(J.E(new { session_id = "a", workspace = new { current_dir = "/x" } }));
        Assert.Empty(_t.Snapshot());
        Hook("SessionStart", new { source = "resume" }); // reprise : de nouveau suivie
        _t.HandleStatusLine(J.E(new { session_id = "a", cost = new { total_cost_usd = 1.0 } }));
        Assert.Single(_t.Snapshot());
    }

    [Fact]
    public void Titles_replace_the_folder_only_when_it_is_ambiguous()
    {
        void Start(string id, string cwd) => _t.HandleHook(J.E(new { session_id = id, hook_event_name = "UserPromptSubmit", cwd }));
        Start("a", "/dev/passavant");
        Start("b", "/dev/passavant");
        Start("c", "/dev/autre");
        _t.ApplyRunningSessions(RunningSession.Parse("""
            [{"pid":1,"sessionId":"a","cwd":"/dev/passavant","name":"Fiche-04 regroupement"},
             {"pid":2,"sessionId":"b","cwd":"/dev/passavant","name":"passavant-3f"},
             {"pid":3,"sessionId":"c","cwd":"/dev/autre","name":"Un titre"}]
            """)!);
        var labels = _t.Snapshot().ToDictionary(s => s.Id, s => s.TileLabel);
        Assert.Equal("Fiche-04 regroupement", labels["a"]);
        Assert.Equal("passavant", labels["b"]); // nom provisoire : sans intérêt
        Assert.Equal("autre", labels["c"]);
        Assert.Equal("Fiche-04 regroupement", new KeyViewBuilder(TimeZoneInfo.Utc)
            .Session(_t.Snapshot().Single(s => s.Id == "a"), _time.Now, 0).Title);
    }

    [Fact]
    public void Session_replaced_in_its_process_is_dropped_after_two_readings()
    {
        var client = new ClientProcess(1234, null, "claude");
        _t.HandleHook(J.Hook("ancien", "Stop"), client);
        _t.HandleHook(J.Hook("nouveau", "UserPromptSubmit"), client);
        _t.HandleHook(J.Hook("ailleurs", "UserPromptSubmit"), new ClientProcess(99, null, "claude"));
        var list = RunningSession.Parse("""[{"pid":1234,"sessionId":"nouveau","cwd":"/x","name":"T"}]""")!;
        _t.ApplyRunningSessions(list);
        Assert.Equal(3, _t.Count);
        _t.ApplyRunningSessions(list);
        Assert.Equal(new[] { "ailleurs", "nouveau" }, _t.Snapshot().Select(s => s.Id).Order());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Usage: claude [options]")]
    [InlineData("""{"error":"x"}""")]
    public void Unexpected_agents_output_is_ignored(string? output) => Assert.Null(RunningSession.Parse(output));
}

public class ReviewTileTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 13, 12, 0, 0, TimeSpan.Zero);
    private readonly KeyViewBuilder _b = new(TimeZoneInfo.Utc);

    private static SessionSnapshot After(string evt, object? extra)
    {
        var t = new SessionTracker(new FakeTime { Now = Now.AddMinutes(-3) });
        t.HandleHook(J.Hook("a", "UserPromptSubmit"));
        t.HandleHook(J.Hook("a", evt, extra));
        return t.Snapshot().Single();
    }

    [Theory]
    [InlineData("server_error", "Serveur")]
    [InlineData("authentication_failed", "Connexion")]
    [InlineData("billing_error", "Paiement")]
    [InlineData("unknown", "Erreur API")]
    [InlineData("nouveau_type", "Erreur API")]
    public void Error_tile_names_the_cause(string error, string label)
    {
        var v = _b.Session(After("StopFailure", new { error }), Now, 0);
        Assert.Equal((KeyIcon.Cross, label, "il y a 3 min"), (v.Icon, v.Main, v.Sub));
    }

    [Fact]
    public void Limit_tile_shows_when_the_plan_comes_back()
    {
        var s = After("StopFailure", new { error = "rate_limit" });
        Assert.Equal("il y a 3 min", _b.Session(s, Now, 0).Sub); // aucune limite du forfait connue
        _b.TrackLimits(new PlanUsageSnapshot(new RateWindow(100, Now.AddHours(2).AddMinutes(43), Now, "oauth"),
            new RateWindow(60, Now.AddDays(3), Now, "oauth"), null), Now);
        var v = _b.Session(s, Now, 0);
        Assert.Equal((KeyIcon.Clock, "Limite", "→ 14:43"), (v.Icon, v.Main, v.Sub));
    }

    [Theory]
    [InlineData("npm run dev", "npm run dev")]
    [InlineData("cd app && npm run dev -- --port 3000 2>&1 | tee log.txt", "npm run dev")]
    [InlineData("cd \"C:\\Mon projet\" && dotnet test tests/X --no-build", "dotnet test")]
    [InlineData("NODE_ENV=test npx vitest run", "vitest run")]
    [InlineData("timeout 600 ./gradlew build", "gradlew build")]
    [InlineData("sleep 5; curl -s http://localhost", "curl")]
    [InlineData("& 'C:\\Outils\\node.exe' serveur.js", "node serveur.js")]
    [InlineData("# commentaire\npytest -q", "pytest")]
    [InlineData("sleep 30", "Shell")]
    [InlineData("  ", "Shell")]
    [InlineData(null, "Shell")]
    public void Shell_label(string? command, string expected) => Assert.Equal(expected, KeyViewBuilder.ShellLabel(command));

    [Fact]
    public void Background_tile_names_the_running_command()
    {
        var s = After("Stop", new { background_tasks = new object[]
        {
            new { id = "0", type = "shell", status = "completed", command = "npm ci" },
            new { id = "1", type = "shell", status = "running", command = "npm run dev" },
        } });
        Assert.Equal("npm run dev", _b.Session(s, Now, 0).Main);
    }

    [Theory]
    [InlineData(SessionState.Working, true)]
    [InlineData(SessionState.BackgroundTask, true)]
    [InlineData(SessionState.Done, true)]
    [InlineData(SessionState.Idle, true)]
    [InlineData(SessionState.Compacting, true)]
    [InlineData(SessionState.Error, true)]
    [InlineData(SessionState.Waiting, false)] // ligne déjà prise par l'outil ou la question
    public void Context_percent_is_written_on_the_bottom_line(SessionState state, bool shown)
    {
        var s = After("PreToolUse", new { tool_name = "Read" }) with { State = state, ContextUsedPercent = 58.4, StateSince = Now.AddMinutes(-2) };
        var v = _b.Session(s, Now, 0);
        Assert.Equal(shown ? 58 : null, v.Percent);
        Assert.Null(_b.Session(s with { ContextUsedPercent = null }, Now, 0).Percent);
        if (state is SessionState.Done or SessionState.Error)
        {
            Assert.Equal("2 min", v.Sub);
            Assert.Equal("< 1 min", _b.Session(s with { StateSince = Now }, Now, 0).Sub);
            Assert.Equal("il y a 2 min", _b.Session(s with { ContextUsedPercent = null }, Now, 0).Sub);
        }
    }

    [Fact]
    public void Limit_tile_keeps_its_return_time_alone()
    {
        var s = After("PreToolUse", null) with { State = SessionState.Error, ErrorKind = "rate_limit", ContextUsedPercent = 58 };
        Assert.Null(_b.Session(s, Now, 0).Percent);
    }

    [Theory]
    [InlineData(89.4, 89)]
    [InlineData(90, 90)]
    [InlineData(95, 95)]
    [InlineData(130, 100)]
    public void Context_percent_uses_the_gauge_alert_colours(double used, int shown)
    {
        var v = _b.Session(After("PreToolUse", null) with { ContextUsedPercent = used }, Now, 0);
        var gauge = _b.SessionWindow(new RateWindow(used, Now.AddHours(1), Now, "oauth"), null, Now);
        Assert.Equal(shown, v.Percent);
        if (used >= 90) Assert.Equal(gauge.BarColor, v.PercentColor);
        else
        {
            // Plus proche du fond que le chrono : le temps passe avant le contexte.
            int Contrast(Rgb c) => Math.Abs(c.R - v.Background.R) + Math.Abs(c.G - v.Background.G) + Math.Abs(c.B - v.Background.B);
            Assert.InRange(Contrast(v.PercentColor), Contrast(v.Muted) * 0.5, Contrast(v.Muted) * 0.7);
        }
    }

    [Theory]
    [InlineData("04:12", 58)]
    [InlineData("1:04:12", 100)] // le plus large
    [InlineData("< 1 min", 100)]
    public void Bottom_line_fits_and_keeps_both_parts_apart(string sub, int percent)
    {
        using var r = new KeyRenderer(80);
        var black = Rgb.Hex(0);
        bool[] Columns(KeyView v)
        {
            var img = r.Render(v).Rgba;
            return Enumerable.Range(0, 80).Select(x => Enumerable.Range(66, 14).Any(y => img[(y * 80 + x) * 4] > 60)).ToArray();
        }
        var baseView = new KeyView { Background = black, Main = " ", Percent = percent };
        var left = Columns(baseView with { Sub = sub, Muted = Rgb.Hex(0xFFFFFF), PercentColor = black });
        var right = Columns(baseView with { Sub = sub, Muted = black, PercentColor = Rgb.Hex(0xFFFFFF) });
        Assert.False(left[0] || right[79]);
        Assert.True(Array.IndexOf(right, true) - Array.LastIndexOf(left, true) >= 4);
    }

    [Fact]
    public void Idle_time_is_the_end_of_the_last_turn_not_the_fade_of_done()
    {
        var time = new FakeTime { Now = Now };
        var t = new SessionTracker(time) { DoneFadeAfter = TimeSpan.FromMinutes(10) };
        void Hook(string e) => t.HandleHook(J.Hook("a", e, null));
        SessionSnapshot Get() => t.Snapshot().Single();

        Hook("UserPromptSubmit");
        Assert.Null(Get().PromptSince);
        time.Advance(TimeSpan.FromMinutes(3));
        Hook("Stop");
        var end = Now.AddMinutes(3);
        Assert.Equal(end, Get().PromptSince);
        time.Advance(TimeSpan.FromMinutes(11));
        t.Sweep();
        Assert.Equal(SessionState.Idle, Get().State);
        Assert.Equal(end, Get().PromptSince);
        Hook("UserPromptSubmit");
        Assert.Null(Get().PromptSince);
    }

    [Fact]
    public void Gauges_mark_the_elapsed_part_of_the_window()
    {
        Assert.Equal(0.5, _b.SessionWindow(new RateWindow(20, Now.AddHours(2.5), Now, "oauth"), null, Now).Pace!.Value, 2);
        Assert.Equal(0.25, _b.WeekWindow(new RateWindow(20, Now.AddDays(5.25), Now, "oauth"), null, Now).Pace!.Value, 2);
        Assert.Null(_b.SessionWindow(new RateWindow(20, null, Now, "oauth"), null, Now).Pace);
    }

    [Fact]
    public void Credits_also_replace_an_exhausted_week()
    {
        var credits = new UsageCredits(true, null, 8.64m, "EUR", Now) { Balance = 12m };
        var full = new RateWindow(100, Now.AddDays(1), Now, "oauth");
        var v = _b.WeekWindow(full, credits, Now);
        Assert.Contains("12", v.Main);
        Assert.Null(v.Pace);
        Assert.Equal("100 %", _b.WeekWindow(full, null, Now).Main!.Replace('\u00a0', ' ').Replace('\u202f', ' '));
    }
}

public class ReviewUsageTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 8, 10, 0, 0, TimeSpan.Zero);
    private readonly PlanUsageStore _s = new();
    private double Percent => _s.Snapshot().FiveHour!.UsedPercent;
    private void Feed(double percent, DateTimeOffset reset, double minutes, string source) =>
        _s.Update(new RateWindow(percent, reset, Now.AddMinutes(minutes), source), null);

    [Fact]
    public void Sources_rounding_the_reset_time_differently_are_the_same_window()
    {
        var reset = Now.AddHours(5);
        Feed(40, reset, 0, "statusline");
        Feed(41, reset.AddMilliseconds(-57), 1, "oauth");
        Feed(85, reset, 120, "statusline");
        Assert.Equal(85, Percent);
    }

    [Fact]
    public void Free_reset_inside_the_same_window_is_kept_then_updated()
    {
        var reset = Now.AddHours(2);
        Feed(100, reset, 0, "statusline");
        Feed(0, reset, 1, "oauth");
        Feed(100, reset, 2, "statusline"); // valeur périmée
        Assert.Equal(0, Percent);
        Feed(4, reset, 3, "statusline");
        Assert.Equal(4, Percent);
    }
}

public sealed class ReviewConfigTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("cd-cfg-").FullName;
    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public void Syntax_error_keeps_the_file_the_token_and_the_port()
    {
        var c = new ConfigStore(_dir);
        c.Update(x => { x.Display.Brightness = 33; x.Port = 47780; });
        var token = c.Current.Token;
        var broken = File.ReadAllText(c.Path).Replace("\"port\": 47780,", "\"port\": 47780"); // virgule oubliée
        File.WriteAllText(c.Path, broken);

        var again = new ConfigStore(_dir);
        Assert.Equal((token, 47780), (again.Current.Token, again.Current.Port));
        Assert.Equal(broken, File.ReadAllText(c.Path));
        Assert.True(File.Exists(c.Path + ".invalide"));
        Assert.Null(ConfigStore.ReadOnly(_dir));
    }

    [Fact]
    public void Read_only_access_never_creates_a_file()
    {
        var missing = Path.Combine(_dir, "absent");
        Assert.Null(ConfigStore.ReadOnly(missing));
        Assert.False(Directory.Exists(missing));
    }

    [Fact]
    public void Update_keeps_what_another_process_wrote()
    {
        var daemon = new ConfigStore(_dir);
        var cli = new ConfigStore(_dir);
        cli.Update(c => c.StatusLine.ChainCommand = "ma-ligne");
        daemon.Update(c => c.Display.Brightness = 50);
        var disk = ConfigStore.ReadOnly(_dir)!;
        Assert.Equal(("ma-ligne", 50), (disk.StatusLine.ChainCommand, disk.Display.Brightness));
        Assert.Empty(Directory.GetFiles(_dir, "*.tmp"));
    }

    [Fact]
    public void Locked_file_is_read_once_released()
    {
        var c = new ConfigStore(_dir);
        c.Update(x => x.Display.Brightness = 33);
        var fs = new FileStream(c.Path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var release = Task.Run(async () => { await Task.Delay(200); fs.Dispose(); });
        var again = new ConfigStore(_dir);
        release.Wait();
        Assert.Equal((c.Current.Token, 33), (again.Current.Token, again.Current.Display.Brightness));
    }
}
