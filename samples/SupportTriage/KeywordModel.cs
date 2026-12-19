using System.Text.Json;
using Tantrum.Testing;

namespace SupportTriage;

/// <summary>
/// A stand-in "LLM" so the sample runs offline: it classifies tickets by keyword and answers
/// in the JSON shape the prompt asks for. Swap it for a real IChatClient (OpenAI, Azure OpenAI,
/// Ollama...) and nothing else changes.
/// </summary>
public static class KeywordModel
{
    public static FakeChatClient Create(string name = "keyword-model") => new(Answer) { ModelId = name };

    public static TriageResult Classify(string ticket)
    {
        var t = ticket.ToLowerInvariant();
        var category = t.Contains("invoice") || t.Contains("refund") || t.Contains("charged") ? "billing"
            : t.Contains("password") || t.Contains("login") || t.Contains("account") ? "account"
            : t.Contains("error") || t.Contains("crash") || t.Contains("api") || t.Contains("slow") ? "technical"
            : "other";
        var priority = t.Contains("urgent") || t.Contains("down") ? "urgent"
            : t.Contains("twice") || t.Contains("cannot") || t.Contains("can't") ? "high"
            : "normal";
        var summary = ticket.Length <= 60 ? ticket : ticket[..57] + "...";
        return new TriageResult(category, priority, summary);
    }

    public static string Reply(string ticket) =>
        $"Hi! Thanks for writing to us about \"{ticket}\". We are looking into it and will update you within a day.";

    private static ChatResponse Answer(IReadOnlyList<ChatMessage> messages, ChatOptions? options)
    {
        var ticket = messages.First(m => m.Role == ChatRole.User).Text;
        var wantsJson = messages[0].Text.Contains("JSON", StringComparison.Ordinal);
        var text = wantsJson
            ? JsonSerializer.Serialize(Classify(ticket), JsonSerializerOptions.Web)
            : Reply(ticket);
        return FakeChatClient.Text(text);
    }
}
