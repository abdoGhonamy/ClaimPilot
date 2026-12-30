using ClaimPilot.Application.Interfaces.AI;

namespace ClaimPilot.Infrastructure.Services;

/// <summary>One event per HTTP attempt, including early stream disposal and failed requests.</summary>
internal sealed class ProviderCallUsage(
    UsageRecordedHandler? handlers, string scope, string provider, string model) : IAsyncDisposable
{
    public int Input { get; set; }
    public int Output { get; set; }
    public int? Total { get; set; }

    public async ValueTask DisposeAsync()
    {
        if (handlers is null) return;
        // Do not lose known usage when the caller cancels an in-flight request.
        var record = new UsageRecord(scope, provider, model, Input, Output, Total ?? Input + Output,
            0m, DateTime.UtcNow);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        foreach (UsageRecordedHandler handler in handlers.GetInvocationList())
            await handler(record, deadline.Token);
    }
}
