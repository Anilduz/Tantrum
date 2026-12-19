using System.Text;

namespace SupportTriage;

/// <summary>
/// How most first versions look: one call, trust the output. Works perfectly against a
/// well-behaved fake, and falls over the first time the provider has a bad minute.
/// </summary>
public sealed class NaiveTriager(IChatClient chat) : ITicketTriager
{
    public async Task<TriageResult> TriageAsync(string ticket, CancellationToken cancellationToken = default)
    {
        var response = await chat.GetResponseAsync<TriageResult>(Prompts.Triage(ticket), cancellationToken: cancellationToken);
        return response.Result;
    }

    public async Task<string> DraftReplyAsync(string ticket, CancellationToken cancellationToken = default)
    {
        var text = new StringBuilder();
        await foreach (var update in chat.GetStreamingResponseAsync(Prompts.Reply(ticket), cancellationToken: cancellationToken))
        {
            text.Append(update.Text);
        }

        return text.ToString();
    }
}
