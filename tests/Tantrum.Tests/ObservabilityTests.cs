using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Tantrum.Tests;

public class ObservabilityTests
{
    [Fact]
    public async Task Journal_keeps_calls_faults_and_outcomes()
    {
        var journal = new ChaosJournal();
        var client = TestSupport.Chaos(new FakeChatClient(), c => c.Inject(ChaosFault.RateLimited(TimeSpan.FromSeconds(1))).OnCalls(1), journal: journal, name: "primary");

        await Assert.ThrowsAsync<ChaosHttpException>(() => client.GetResponseAsync(TestSupport.Prompt));
        await client.GetResponseAsync(TestSupport.Prompt);

        Assert.Equal([ChaosCallOutcome.Failed, ChaosCallOutcome.Succeeded], journal.Calls.Select(c => c.Outcome));
        var fault = Assert.Single(journal.Faults);
        Assert.Equal(("primary", 1, ChaosFaultKind.RateLimited), (fault.ClientName, fault.CallNumber, fault.Kind));
        Assert.Equal(TimeSpan.FromSeconds(1), fault.RetryAfter);
        Assert.True(journal.Calls[0].Has(ChaosFaultKind.RateLimited));
        Assert.IsType<ChaosHttpException>(journal.Calls[0].Exception);
        Assert.Equal(1, journal.Count(ChaosFaultKind.RateLimited));
        Assert.Contains("#1 primary GetResponse", journal.ToString());

        journal.Clear();
        Assert.Empty(journal.Calls);
    }

    [Fact]
    public async Task Faults_show_up_as_activity_events()
    {
        var name = "activity-" + Guid.NewGuid().ToString("N");
        var activities = new List<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = s => s.Name == ChaosTelemetry.SourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = a =>
            {
                if (Equals(a.GetTagItem("tantrum.client"), name))
                {
                    lock (activities)
                    {
                        activities.Add(a);
                    }
                }
            },
        };
        ActivitySource.AddActivityListener(listener);
        var client = TestSupport.Chaos(new FakeChatClient(), c => c.Inject(ChaosFault.ServerError()).Always(), name: name);

        await Assert.ThrowsAsync<ChaosHttpException>(() => client.GetResponseAsync(TestSupport.Prompt));

        var activity = Assert.Single(activities);
        Assert.Equal(ActivityStatusCode.Error, activity.Status);
        var evt = Assert.Single(activity.Events);
        Assert.Equal(ChaosTelemetry.FaultEventName, evt.Name);
        Assert.Contains(evt.Tags, t => t.Key == "tantrum.fault.kind" && (string?)t.Value == "ServerError");
    }

    [Fact]
    public async Task Faults_and_calls_are_counted_by_the_meter()
    {
        var name = "meter-" + Guid.NewGuid().ToString("N");
        var faults = new Dictionary<string, long>();
        long calls = 0;
        double delayMs = 0;
        using var listener = new MeterListener
        {
            InstrumentPublished = (instrument, l) =>
            {
                if (instrument.Meter.Name == ChaosTelemetry.SourceName)
                {
                    l.EnableMeasurementEvents(instrument);
                }
            },
        };
        listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
        {
            var tagList = tags.ToArray();
            if (!tagList.Any(t => t.Key == "tantrum.client" && (string?)t.Value == name))
            {
                return;
            }

            lock (faults)
            {
                if (instrument.Name == ChaosTelemetry.CallsCounterName)
                {
                    calls += value;
                }
                else
                {
                    var kind = (string)tagList.Single(t => t.Key == "tantrum.fault.kind").Value!;
                    faults[kind] = faults.GetValueOrDefault(kind) + value;
                }
            }
        });
        listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) =>
        {
            if (tags.ToArray().Any(t => t.Key == "tantrum.client" && (string?)t.Value == name))
            {
                delayMs += value;
            }
        });
        listener.Start();
        var client = TestSupport.Chaos(new FakeChatClient(), c => c
            .Inject(ChaosFault.Latency(TimeSpan.FromMilliseconds(2))).Always()
            .Inject(ChaosFault.ServerError()).OnCalls(2, 3), name: name);

        for (var i = 0; i < 4; i++)
        {
            try
            {
                await client.GetResponseAsync(TestSupport.Prompt);
            }
            catch (ChaosHttpException)
            {
            }
        }

        Assert.Equal(4, calls);
        Assert.Equal(4, faults["Latency"]);
        Assert.Equal(2, faults["ServerError"]);
        Assert.Equal(8, delayMs);
    }
}
