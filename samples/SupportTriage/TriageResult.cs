namespace SupportTriage;

/// <summary>What the model is asked to produce for each support ticket.</summary>
public sealed record TriageResult(string Category, string Priority, string Summary)
{
    public static readonly string[] Categories = ["billing", "technical", "account", "other"];
    public static readonly string[] Priorities = ["low", "normal", "high", "urgent"];

    /// <summary>Used when the model cannot give a usable answer. A human looks at the ticket instead.</summary>
    public static TriageResult NeedsHuman(string reason) => new("other", "normal", $"needs human review: {reason}");

    public bool IsNeedsHuman => Summary.StartsWith("needs human review", StringComparison.Ordinal);

    public bool IsValid =>
        Categories.Contains(Category) && Priorities.Contains(Priority) && !string.IsNullOrWhiteSpace(Summary);
}

public interface ITicketTriager
{
    Task<TriageResult> TriageAsync(string ticket, CancellationToken cancellationToken = default);

    /// <summary>Streams a draft reply to the customer and returns the full text.</summary>
    Task<string> DraftReplyAsync(string ticket, CancellationToken cancellationToken = default);
}

internal static class Prompts
{
    public static List<ChatMessage> Triage(string ticket) =>
    [
        new(ChatRole.System,
            "You triage customer support tickets. Answer with JSON only: " +
            "{\"category\": billing|technical|account|other, \"priority\": low|normal|high|urgent, \"summary\": one sentence}."),
        new(ChatRole.User, ticket),
    ];

    public static List<ChatMessage> Reply(string ticket) =>
    [
        new(ChatRole.System, "Write a short, friendly reply to this support ticket."),
        new(ChatRole.User, ticket),
    ];
}
