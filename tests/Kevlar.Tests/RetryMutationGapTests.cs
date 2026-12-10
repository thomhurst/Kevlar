using System.Collections.Concurrent;
using Microsoft.Extensions.Time.Testing;

namespace Kevlar.Tests;

public class RetryMutationGapTests
{
    [Test]
    public async Task Ample_Budget_Still_Caps_Attempts_At_MaxRetries()
    {
        var budget = new RetryBudget(maxTokens: 100, tokenRatio: 1);
        var failure = new IOException("downstream");
        var attempts = 0;
        var shield = Shield.Retry(options =>
        {
            options.Budget = budget;
            options.MaxRetries = 2;
            options.Backoff = Backoff.None;
        });

        var outcome = await shield.ExecuteOutcomeAsync<int>(_ =>
        {
            attempts++;
            return ValueTask.FromException<int>(failure);
        });

        await Assert.That(attempts).IsEqualTo(3);
        await Assert.That(ReferenceEquals(outcome.Exception, failure)).IsTrue();
        await Assert.That(budget.AllowsAdditionalAttempt).IsTrue();
    }

    [Test]
    public async Task Exhausted_Budget_Skips_The_Retry_Notification_And_Reports_The_Reason()
    {
        var name = $"retry-budget-exhausted-{Guid.NewGuid():N}";
        var suppressionReasons = new ConcurrentQueue<string?>();
        using var subscription = KevlarDiagnostics.Listen(new CallbackTelemetryListener(telemetryEvent =>
        {
            if (telemetryEvent.ShieldName == name && telemetryEvent.EventName == "retry.budget_exhausted")
            {
                suppressionReasons.Enqueue(telemetryEvent.SuppressionReason);
            }
        }));
        var budget = new RetryBudget(maxTokens: 4, tokenRatio: 1);
        var attempts = 0;
        var notifications = 0;
        var shield = Shield.Retry(options =>
        {
            options.Budget = budget;
            options.MaxRetries = 10;
            options.Backoff = Backoff.None;
            options.OnRetry = _ =>
            {
                notifications++;
                return default;
            };
        }).WithName(name);

        var outcome = await shield.ExecuteOutcomeAsync<int>(_ =>
        {
            attempts++;
            return ValueTask.FromException<int>(new IOException());
        });

        // The first failure leaves the budget above its threshold and is retried; the second exhausts it.
        await Assert.That(outcome.Exception).IsTypeOf<IOException>();
        await Assert.That(attempts).IsEqualTo(2);
        await Assert.That(notifications).IsEqualTo(1);
        await Assert.That(suppressionReasons.ToArray()).IsEquivalentTo(new string?[] { "budget" });
    }

    [Test]
    [Arguments("plain")]
    [Arguments("budget")]
    [Arguments("deadline")]
    public async Task Rejected_Result_Is_Disposed_Exactly_Once_When_The_Backoff_Is_Cancelled(string mode)
    {
        var time = new FakeTimeProvider();
        var value = new CountingDisposable();
        using var cancellation = new CancellationTokenSource();
        var shield = mode switch
        {
            "budget" => Shield.For<CountingDisposable>().Retry(options =>
            {
                Configure(options);
                options.Budget = new RetryBudget(maxTokens: 100, tokenRatio: 1);
            }),
            // An active deadline alone, without RespectDeadline, does not defer disposal.
            "deadline" => Shield.For<CountingDisposable>().Timeout(TimeSpan.FromMinutes(1)).Retry(options =>
            {
                Configure(options);
                options.OnRetry = static _ => default;
            }),
            _ => Shield.For<CountingDisposable>().Retry(Configure),
        };

        var pending = shield.WithTimeProvider(time)
            .ExecuteOutcomeAsync(_ => new ValueTask<CountingDisposable>(value), cancellation.Token)
            .AsTask();

        await Assert.That(pending.IsCompleted).IsFalse();
        // A budgeted retry keeps the rejected result until a replacement exists; otherwise it is
        // released before the backoff starts.
        await Assert.That(value.DisposeCount).IsEqualTo(mode == "budget" ? 0 : 1);

        cancellation.Cancel();
        var outcome = await pending.WaitForTestAsync(TestHelpers.DefaultTimeout);

        await Assert.That(outcome.Exception is OperationCanceledException).IsTrue();
        await Assert.That(value.DisposeCount).IsEqualTo(1);
    }

    private static void Configure(RetryOptions<CountingDisposable> options)
    {
        options.MaxRetries = 1;
        options.HandlesResult = static _ => true;
        options.Backoff = Backoff.Constant(TimeSpan.FromSeconds(1), jitter: Jitter.None);
    }

    private sealed class CountingDisposable : IDisposable
    {
        private int _disposeCount;

        public int DisposeCount => Volatile.Read(ref _disposeCount);

        public void Dispose() => Interlocked.Increment(ref _disposeCount);
    }

    private sealed class CallbackTelemetryListener(Action<KevlarTelemetryEvent> callback)
        : IKevlarTelemetryListener
    {
        public void OnEvent(in KevlarTelemetryEvent telemetryEvent) => callback(telemetryEvent);
    }
}
