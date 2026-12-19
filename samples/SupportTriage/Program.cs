using Microsoft.Extensions.Configuration;
using SupportTriage;
using Tantrum;

// Runs the same tickets through the naive and the resilient triager, both talking to a
// "model" that misbehaves according to the Tantrum section of appsettings.json.
var configuration = new ConfigurationBuilder()
    .SetBasePath(AppContext.BaseDirectory)
    .AddJsonFile("appsettings.json")
    .AddEnvironmentVariables()
    .Build();

string[] tickets =
[
    "I was charged twice for my invoice this month",
    "Cannot login after the password reset",
    "API returns error 500 on every request, urgent",
    "How do I change my account email?",
    "The dashboard is very slow since yesterday",
    "Please refund my last order",
    "The app crashes when I upload a photo",
    "Do you have a dark mode?",
];
const int Rounds = 5;

var journal = new ChaosJournal();
IChatClient Chaotic(string name) => new ChatClientBuilder(KeywordModel.Create(name))
    .UseChaos(configuration.GetSection("Tantrum"), o => { o.Name = name; o.Journal = journal; })
    .Build();

var naive = new NaiveTriager(Chaotic("naive"));
var resilient = new ResilientTriager(new ResilientChatClient(
    Chaotic("primary"),
    fallback: Chaotic("fallback"),
    new ResilienceSettings { BaseDelay = TimeSpan.FromMilliseconds(20), AttemptTimeout = TimeSpan.FromSeconds(2) }));

Console.WriteLine($"Chaos policy: {TantrumOptionsSummary()}");
Console.WriteLine();

var (naiveOk, naiveCrash, naiveWrong) = (0, 0, 0);
var (resOk, resHuman, resCrash, resWrong) = (0, 0, 0, 0);
for (var round = 0; round < Rounds; round++)
{
    foreach (var ticket in tickets)
    {
        var expected = KeywordModel.Classify(ticket);

        try
        {
            var r = await naive.TriageAsync(ticket);
            if (r == expected) naiveOk++; else naiveWrong++;
        }
        catch (Exception)
        {
            naiveCrash++;
        }

        try
        {
            var r = await resilient.TriageAsync(ticket);
            if (r == expected) resOk++;
            else if (r.IsNeedsHuman) resHuman++;
            else resWrong++;
        }
        catch (Exception)
        {
            resCrash++;
        }
    }
}

// Streaming: draft a reply per ticket and check it arrived complete.
var (naiveFull, naiveCut, naiveStreamCrash, resFull, resCanned) = (0, 0, 0, 0, 0);
foreach (var ticket in tickets)
{
    var full = KeywordModel.Reply(ticket);
    try
    {
        if (await naive.DraftReplyAsync(ticket) == full) naiveFull++; else naiveCut++;
    }
    catch (Exception)
    {
        naiveStreamCrash++;
    }

    if (await resilient.DraftReplyAsync(ticket) == full) resFull++; else resCanned++;
}

var total = tickets.Length * Rounds;
Console.WriteLine($"{"",-12}{"correct",9}{"to human",10}{"wrong",8}{"crashed",9}");
Console.WriteLine($"{"naive",-12}{naiveOk,9}{"-",10}{naiveWrong,8}{naiveCrash,9}");
Console.WriteLine($"{"resilient",-12}{resOk,9}{resHuman,10}{resWrong,8}{resCrash,9}");
Console.WriteLine();
Console.WriteLine($"Streamed replies ({tickets.Length} each):");
Console.WriteLine($"  naive:     {naiveFull} complete, {naiveCut} silently cut, {naiveStreamCrash} crashed");
Console.WriteLine($"  resilient: {resFull} complete, {resCanned} canned fallback");
Console.WriteLine();
Console.WriteLine($"{total} tickets each. Faults injected: {journal.Faults.Count}");
foreach (var group in journal.Faults.GroupBy(f => f.Kind).OrderByDescending(g => g.Count()))
{
    Console.WriteLine($"  {group.Key,-20}{group.Count(),4}");
}

string TantrumOptionsSummary() =>
    Tantrum.Configuration.TantrumOptions.LoadPolicy(configuration.GetSection("Tantrum")).ToString();
