using System.Text.Json.Nodes;
using ClaudeDeck.Core.Config;
using ClaudeDeck.Core.Install;

namespace ClaudeDeck.Tests;

public class InstallerTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"cd-inst-{Guid.NewGuid():N}");
    private const string Exe = @"C:\Outils\Claude Deck\claude-deck.exe";
    private string SettingsPath => Path.Combine(_dir, "settings.json");

    public InstallerTests() => Directory.CreateDirectory(_dir);
    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public void Install_preserves_user_settings_and_is_idempotent()
    {
        File.WriteAllText(SettingsPath, """
            {
              // commentaire toléré
              "model": "opus",
              "hooks": { "PreToolUse": [ { "matcher": "Bash", "hooks": [ { "type": "command", "command": "mon-script.sh" } ] } ] },
              "statusLine": { "type": "command", "command": "~/.claude/statusline.sh" }
            }
            """);
        var cfg = new DeckConfig { Port = 47777, Token = "tok" };
        var inst = new ClaudeSettingsInstaller(SettingsPath);

        inst.Install(cfg, Exe, "~/AppData/Local/ClaudeDeck/claude-deck.exe statusline", out var previous);
        inst.Install(cfg, Exe, "~/AppData/Local/ClaudeDeck/claude-deck.exe statusline", out var previous2);

        Assert.Contains("statusline.sh", previous);
        Assert.Null(previous2); // la deuxième fois, la status line est déjà la nôtre

        var root = JsonNode.Parse(File.ReadAllText(SettingsPath))!.AsObject();
        Assert.Equal("opus", root["model"]!.GetValue<string>());
        var pre = root["hooks"]!["PreToolUse"]!.AsArray();
        Assert.Equal(2, pre.Count); // le hook utilisateur + le nôtre, sans doublon
        Assert.Equal("mon-script.sh", pre[0]!["hooks"]![0]!["command"]!.GetValue<string>());
        var ours = pre[1]!["hooks"]![0]!;
        Assert.Equal("http", ours["type"]!.GetValue<string>());
        Assert.Equal("http://127.0.0.1:47777/hook", ours["url"]!.GetValue<string>());
        Assert.Equal("tok", ours["headers"]![ClaudeSettingsInstaller.TokenHeader]!.GetValue<string>());
        foreach (var evt in ClaudeSettingsInstaller.HookEvents) Assert.NotNull(root["hooks"]![evt]);
        Assert.True(inst.IsInstalled());
        Assert.NotEmpty(Directory.GetFiles(_dir, "settings.json.claude-deck-*.bak"));

        inst.Uninstall(previous);
        var after = JsonNode.Parse(File.ReadAllText(SettingsPath))!.AsObject();
        Assert.Single(after["hooks"]!.AsObject());
        Assert.Single(after["hooks"]!["PreToolUse"]!.AsArray());
        Assert.Equal("~/.claude/statusline.sh", after["statusLine"]!["command"]!.GetValue<string>());
        Assert.False(inst.IsInstalled());
    }

    [Fact]
    public void Install_creates_settings_when_missing()
    {
        var inst = new ClaudeSettingsInstaller(SettingsPath);
        inst.Install(new DeckConfig(), Exe, null, out var previous);
        Assert.Null(previous);
        var root = JsonNode.Parse(File.ReadAllText(SettingsPath))!.AsObject();
        Assert.Null(root["statusLine"]);
        Assert.True(inst.IsInstalled());
    }

    [Fact]
    public void Missing_events_are_detected_for_older_installs()
    {
        var inst = new ClaudeSettingsInstaller(SettingsPath);
        Assert.Empty(inst.MissingEvents()); // rien d'installé
        inst.Install(new DeckConfig(), Exe, null, out _);
        Assert.Empty(inst.MissingEvents());
        var root = JsonNode.Parse(File.ReadAllText(SettingsPath))!.AsObject();
        root["hooks"]!.AsObject().Remove("PostModelSwitch");
        File.WriteAllText(SettingsPath, root.ToJsonString());
        Assert.Equal(new[] { "PostModelSwitch" }, inst.MissingEvents());
    }

    [Fact]
    public void Session_start_uses_a_command_hook_because_http_is_ignored_there()
    {
        var inst = new ClaudeSettingsInstaller(SettingsPath);
        inst.Install(new DeckConfig(), Exe, null, out _);
        inst.Install(new DeckConfig(), Exe, null, out _);

        var root = JsonNode.Parse(File.ReadAllText(SettingsPath))!.AsObject();
        var entry = Assert.Single(root["hooks"]!["SessionStart"]!.AsArray()); // pas de doublon
        var hook = entry!["hooks"]![0]!;
        Assert.Equal("command", hook["type"]!.GetValue<string>());
        Assert.Equal(Exe, hook["command"]!.GetValue<string>());
        Assert.Equal("hook", hook["args"]![0]!.GetValue<string>());
        Assert.True(hook["async"]!.GetValue<bool>());
        Assert.Equal(Exe, inst.InstalledExecutable());

        inst.Uninstall(null);
        Assert.Null(JsonNode.Parse(File.ReadAllText(SettingsPath))!["hooks"]);
    }

    [Fact]
    public void Http_session_start_of_older_versions_is_reported_and_replaced()
    {
        var cfg = new DeckConfig { Token = "tok" };
        var inst = new ClaudeSettingsInstaller(SettingsPath);
        inst.Install(cfg, Exe, null, out _);
        var root = JsonNode.Parse(File.ReadAllText(SettingsPath))!.AsObject();
        root["hooks"]!["SessionStart"] = root["hooks"]!["Stop"]!.DeepClone();
        File.WriteAllText(SettingsPath, root.ToJsonString());
        Assert.Equal(new[] { "SessionStart" }, inst.MissingEvents());

        inst.Install(cfg, Exe, null, out _);
        Assert.Empty(inst.MissingEvents());
        Assert.Single(JsonNode.Parse(File.ReadAllText(SettingsPath))!["hooks"]!["SessionStart"]!.AsArray());
    }

    [Fact]
    public void Other_status_line_options_are_kept()
    {
        File.WriteAllText(SettingsPath, """{"statusLine":{"type":"command","command":"~/x.sh","padding":2,"refreshInterval":5}}""");
        new ClaudeSettingsInstaller(SettingsPath).Install(new DeckConfig(), Exe, "~/claude-deck.exe statusline", out var previous);
        var line = JsonNode.Parse(File.ReadAllText(SettingsPath))!["statusLine"]!;
        Assert.Equal("~/claude-deck.exe statusline", line["command"]!.GetValue<string>());
        Assert.Equal(2, line["padding"]!.GetValue<int>());
        Assert.Equal(5, line["refreshInterval"]!.GetValue<int>());
        Assert.Contains("x.sh", previous);
    }

    [Fact]
    public void Hooks_installed_with_another_token_or_port_are_detected()
    {
        var cfg = new DeckConfig { Token = "tok", Port = 47777 };
        var inst = new ClaudeSettingsInstaller(SettingsPath);
        Assert.True(inst.MatchesConfig(cfg)); // rien d'installé : rien à signaler
        inst.Install(cfg, Exe, null, out _);
        Assert.True(inst.MatchesConfig(cfg));
        Assert.False(inst.MatchesConfig(new DeckConfig { Token = "autre", Port = 47777 }));
        Assert.False(inst.MatchesConfig(new DeckConfig { Token = "tok", Port = 47778 }));
    }
}
