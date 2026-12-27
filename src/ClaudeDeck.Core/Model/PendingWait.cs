namespace ClaudeDeck.Core.Model;

/// <summary>
/// Une demande en attente de l'utilisateur. Plusieurs peuvent coexister (agent principal et sous-agents) : chacune n'est
/// levée que par un événement du même agent, pour qu'un sous-agent qui travaille n'efface pas la question affichée.
/// </summary>
/// <param name="agentId">Sous-agent à l'origine de la demande, ou null pour l'agent principal.</param>
/// <param name="tool">Outil concerné, ou null si l'on ne sait pas à quoi se rapporte l'attente (formulaire MCP, rappel seul).</param>
public sealed class PendingWait(string? agentId, string? tool, WaitReason reason, DateTimeOffset since)
{
    public string? AgentId { get; } = agentId;
    public string? Tool { get; } = tool;
    public WaitReason Reason { get; } = reason;
    public DateTimeOffset Since { get; set; } = since;

    /// <summary>Titre court de la question.</summary>
    public string? Title { get; set; }

    /// <summary>Claude Code a envoyé son rappel (~6 s) : la demande est toujours affichée et sans réponse.</summary>
    public bool Reminded { get; set; }

    /// <summary>L'événement d'un agent peut-il concerner cette attente ? Une attente sans outil connu accepte tout agent.</summary>
    public bool Concerns(string? agentId) => Tool is null && AgentId is null || AgentId == agentId;
}
