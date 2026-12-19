using System.Net;

namespace Tantrum.Tests;

public class ErrorFaultTests
{
    [Fact]
    public async Task RateLimited_throws_429_with_retry_after_and_skips_the_provider()
    {
        var inner = new FakeChatClient();
        var client = TestSupport.Chaos(inner, c => c.Inject(ChaosFault.RateLimited(TimeSpan.FromSeconds(2))).Always());

        var ex = await Assert.ThrowsAsync<ChaosHttpException>(() => client.GetResponseAsync(TestSupport.Prompt));

        Assert.Equal(HttpStatusCode.TooManyRequests, ex.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(2), ex.RetryAfter);
        Assert.Equal(TimeSpan.FromSeconds(2), ex.Data[ChaosHttpException.RetryAfterDataKey]);
        Assert.Equal("rate_limit_exceeded", ex.ErrorCode);
        Assert.True(ex.IsTransient);
        Assert.Equal(0, inner.CallCount);
    }

    [Fact]
    public async Task Injected_errors_are_HttpRequestExceptions_so_existing_handlers_catch_them()
    {
        var client = TestSupport.Chaos(new FakeChatClient(), c => c.Inject(ChaosFault.ServerError()).Always());

        var ex = await Assert.ThrowsAnyAsync<HttpRequestException>(() => client.GetResponseAsync(TestSupport.Prompt));

        Assert.Equal(HttpStatusCode.InternalServerError, ex.StatusCode);
    }

    [Fact]
    public async Task ServiceUnavailable_is_transient()
    {
        var client = TestSupport.Chaos(new FakeChatClient(), c => c.Inject(ChaosFault.ServiceUnavailable()).Always());

        var ex = await Assert.ThrowsAsync<ChaosHttpException>(() => client.GetResponseAsync(TestSupport.Prompt));

        Assert.Equal(HttpStatusCode.ServiceUnavailable, ex.StatusCode);
        Assert.True(ex.IsTransient);
        Assert.Equal(ChaosFaultKind.ServiceUnavailable, ex.FaultKind);
    }

    [Fact]
    public async Task ContextLengthExceeded_is_a_400_that_should_not_be_retried()
    {
        var client = TestSupport.Chaos(new FakeChatClient(), c => c.Inject(ChaosFault.ContextLengthExceeded()).Always());

        var ex = await Assert.ThrowsAsync<ChaosHttpException>(() => client.GetResponseAsync(TestSupport.Prompt));

        Assert.Equal(HttpStatusCode.BadRequest, ex.StatusCode);
        Assert.Equal("context_length_exceeded", ex.ErrorCode);
        Assert.False(ex.IsTransient);
    }

    [Fact]
    public async Task HttpError_uses_any_status_code_and_validates_it()
    {
        var client = TestSupport.Chaos(new FakeChatClient(), c => c.Inject(ChaosFault.HttpError(529, message: "Overloaded")).Always());

        var ex = await Assert.ThrowsAsync<ChaosHttpException>(() => client.GetResponseAsync(TestSupport.Prompt));

        Assert.Equal(529, (int)ex.StatusCode!);
        Assert.Contains("Overloaded", ex.Message);
        Assert.Throws<ArgumentOutOfRangeException>(() => ChaosFault.HttpError(42));
    }

    [Fact]
    public async Task Timeout_looks_like_an_HttpClient_timeout()
    {
        var client = TestSupport.Chaos(new FakeChatClient(), c => c.Inject(ChaosFault.Timeout(TimeSpan.FromMilliseconds(20))).Always());

        var ex = await Assert.ThrowsAsync<TaskCanceledException>(() => client.GetResponseAsync(TestSupport.Prompt));

        Assert.IsType<TimeoutException>(ex.InnerException);
        Assert.False(ex.CancellationToken.IsCancellationRequested);
        Assert.Equal(ChaosCallOutcome.Failed, client.Journal!.Calls.Single().Outcome);
    }

    [Fact]
    public async Task Hang_waits_until_the_caller_gives_up()
    {
        var inner = new FakeChatClient();
        var client = TestSupport.Chaos(inner, c => c.Inject(ChaosFault.Hang()).Always());
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.GetResponseAsync(TestSupport.Prompt, cancellationToken: cts.Token));

        Assert.Equal(0, inner.CallCount);
        Assert.Equal(ChaosCallOutcome.Canceled, client.Journal!.Calls.Single().Outcome);
    }

    [Fact]
    public async Task Hang_gives_up_after_its_safety_cap()
    {
        var client = TestSupport.Chaos(new FakeChatClient(), c => c.Inject(ChaosFault.Hang(TimeSpan.FromMilliseconds(30))).Always());

        var ex = await Assert.ThrowsAsync<TaskCanceledException>(() => client.GetResponseAsync(TestSupport.Prompt));

        Assert.IsType<TimeoutException>(ex.InnerException);
    }

    [Fact]
    public async Task Streaming_errors_surface_before_the_first_update()
    {
        var client = TestSupport.Chaos(new FakeChatClient("streamed"), c => c.Inject(ChaosFault.ServiceUnavailable()).Always());
        var received = 0;

        await Assert.ThrowsAsync<ChaosHttpException>(async () =>
        {
            await foreach (var _ in client.GetStreamingResponseAsync(TestSupport.Prompt))
            {
                received++;
            }
        });

        Assert.Equal(0, received);
        Assert.Equal(ChaosOperation.GetStreamingResponse, client.Journal!.Faults.Single().Operation);
    }
}
