using System.Text;
using System.Text.Json;

namespace SupportTriage;

/// <summary>
/// The same feature as <see cref="NaiveTriager"/>, written for a provider that misbehaves.
/// Transport failures are handled by <see cref="ResilientChatClient"/> underneath; this class
/// deals with what comes back: broken or truncated JSON, empty answers, content filters, cut streams.
/// It never throws for provider trouble: the worst case is a ticket routed to a human.
/// </summary>
public sealed class ResilientTriager(IChatClient chat, int maxAttempts = 3) : ITicketTriager
{
    public async Task<TriageResult> TriageAsync(string ticket, CancellationToken cancellationToken = default)
    {
        var messages = Prompts.Triage(ticket);
        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            ChatResponse<TriageResult> response;
            try
            {
                response = await chat.GetResponseAsync<TriageResult>(messages, cancellationToken: cancellationToken);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested && ex is HttpRequestException or IOException or TimeoutException or OperationCanceledException or Polly.Timeout.TimeoutRejectedException)
            {
                return TriageResult.NeedsHuman($"provider unavailable ({ex.GetType().Name})");
            }

            if (response.FinishReason == ChatFinishReason.ContentFilter)
            {
                return TriageResult.NeedsHuman("blocked by the content filter");
            }

            if (TryRead(response, out var result))
            {
                return result;
            }

            // Show the model what it sent and ask again. Cheap, and fixes most format slips.
            messages.Add(new ChatMessage(ChatRole.Assistant, response.Text));
            messages.Add(new ChatMessage(ChatRole.User,
                "That was not a valid JSON object with category, priority and summary. Reply with the JSON object only."));
        }

        return TriageResult.NeedsHuman("model output unusable");
    }

    public async Task<string> DraftReplyAsync(string ticket, CancellationToken cancellationToken = default)
    {
        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            var text = new StringBuilder();
            ChatFinishReason? finish = null;
            try
            {
                await foreach (var update in chat.GetStreamingResponseAsync(Prompts.Reply(ticket), cancellationToken: cancellationToken))
                {
                    text.Append(update.Text);
                    finish = update.FinishReason ?? finish;
                }
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested && ex is HttpRequestException or IOException or TimeoutException or OperationCanceledException or Polly.Timeout.TimeoutRejectedException)
            {
                continue; // the stream broke part way; start over rather than send half a reply
            }

            // A stream that ends without a finish reason was cut off, even if nothing threw.
            if (finish == ChatFinishReason.Stop && text.Length > 0)
            {
                return text.ToString();
            }
        }

        return "Thanks for reaching out! A member of our team will get back to you shortly.";
    }

    private static bool TryRead(ChatResponse<TriageResult> response, out TriageResult result)
    {
        if (response.TryGetResult(out var parsed) && parsed is { IsValid: true })
        {
            result = Normalize(parsed);
            return true;
        }

        // Models love wrapping JSON in prose or markdown fences. Pull out the outermost object and try again.
        var text = response.Text;
        int start = text.IndexOf('{'), end = text.LastIndexOf('}');
        if (start >= 0 && end > start)
        {
            try
            {
                var lenient = JsonSerializer.Deserialize<TriageResult>(text[start..(end + 1)], JsonSerializerOptions.Web);
                if (lenient is { IsValid: true })
                {
                    result = Normalize(lenient);
                    return true;
                }
            }
            catch (JsonException)
            {
            }
        }

        result = null!;
        return false;
    }

    private static TriageResult Normalize(TriageResult r) => r with { Summary = r.Summary.Trim() };
}
