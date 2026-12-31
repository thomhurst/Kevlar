using Kevlar.Testing;
using Microsoft.Extensions.Time.Testing;

namespace Kevlar.Tests;

public class AdaptiveConcurrencyLimitMutationGapTests
{
    [Test]
    public async Task Equal_Minimum_And_Maximum_And_A_Tolerance_Of_One_Are_Valid()
    {
        var options = new AdaptiveConcurrencyLimitOptions
        {
            MinLimit = 3,
            MaxLimit = 3,
            InitialLimit = 3,
            LatencyTolerance = 1,
        };

        var untyped = Shield.ConcurrencyLimit(options);
        var typed = Shield.For<int>().ConcurrencyLimit(options);

        foreach (var descriptor in new[] { untyped.GetDescriptor(), typed.GetDescriptor() })
        {
            var adaptive = descriptor.AssertContainsSingle<AdaptiveConcurrencyLimitStrategyDescriptor>();
            await Assert.That(adaptive.MinLimit).IsEqualTo(3);
            await Assert.That(adaptive.MaxLimit).IsEqualTo(3);
            await Assert.That(adaptive.LatencyTolerance).IsEqualTo(1);
            await Assert.That(adaptive.HasNotification).IsFalse();
        }

        await Assert.That(untyped.Execute(static _ => 42)).IsEqualTo(42);
    }

    [Test]
    public async Task Adaptive_Limiter_Is_Single_Attempt_And_Cannot_Be_Reused_Within_One_Chain()
    {
        var adaptive = Shield.ConcurrencyLimit(new AdaptiveConcurrencyLimitOptions());
        await Assert.That(adaptive.InvokesContinuationAtMostOnce).IsTrue();

        InvalidOperationException? error = null;
        try
        {
            _ = adaptive.Wrap(adaptive);
        }
        catch (InvalidOperationException caught)
        {
            error = caught;
        }

        await Assert.That(error).IsNotNull();
        await Assert.That(error!.Message).Contains("same strategy instance");
    }

    [Test]
    public async Task Descriptor_Reports_A_Configured_Rejection_Callback()
    {
        var shield = Shield.ConcurrencyLimit(new AdaptiveConcurrencyLimitOptions
        {
            OnRejected = static _ => default,
        });

        var adaptive = shield.GetDescriptor().AssertContainsSingle<AdaptiveConcurrencyLimitStrategyDescriptor>();
        await Assert.That(adaptive.HasNotification).IsTrue();
    }

    [Test]
    public async Task Operation_Cancellation_Without_Caller_Cancellation_Counts_As_Congestion()
    {
        var time = new FakeTimeProvider();
        var shield = Create(time, initial: 4);

        var first = await shield.ExecuteOutcomeAsync<int>(static _ =>
            ValueTask.FromException<int>(new OperationCanceledException()));
        await Assert.That(first.Exception is OperationCanceledException).IsTrue();
        time.Advance(TimeSpan.FromSeconds(1));
        _ = await shield.ExecuteOutcomeAsync<int>(static _ =>
            ValueTask.FromException<int>(new OperationCanceledException()));

        await Assert.That(Snapshot(shield).CurrentLimit).IsEqualTo(2);
    }

    [Test]
    public async Task Failure_Only_Windows_Do_Not_Poison_The_Latency_Baseline()
    {
        var time = new FakeTimeProvider();
        var shield = Create(time, initial: 4);

        _ = await shield.ExecuteOutcomeAsync<int>(static _ => ValueTask.FromException<int>(new IOException()));
        time.Advance(TimeSpan.FromSeconds(1));
        _ = await shield.ExecuteOutcomeAsync<int>(static _ => ValueTask.FromException<int>(new IOException()));
        await Assert.That(Snapshot(shield).CurrentLimit).IsEqualTo(2);

        // The first successful window after only failures establishes the baseline. It is healthy and,
        // with one running execution against a limit of two, fully utilized, so the limit grows.
        time.Advance(TimeSpan.FromSeconds(1));
        _ = ExecuteTicks(shield, time, ticks: 10_000);

        await Assert.That(Snapshot(shield).CurrentLimit).IsEqualTo(3);
    }

    [Test]
    public async Task Latency_Baseline_Tracks_Observed_Latency_And_Tolerance_Is_Exclusive()
    {
        var time = new FakeTimeProvider();
        var shield = Create(time, initial: 4, tolerance: 2);

        // Window 1: a 10,000-tick mean establishes the baseline.
        _ = ExecuteTicks(shield, time, ticks: 10_000);
        time.Advance(TimeSpan.FromSeconds(1));
        _ = ExecuteTicks(shield, time, ticks: 10_000);
        await Assert.That(Snapshot(shield).CurrentLimit).IsEqualTo(4);

        // Window 2: exactly baseline * tolerance is not congestion. The baseline then moves a tenth of
        // the way toward the observed mean: 10,000 + 0.1 * (20,000 - 10,000) = 11,000.
        time.Advance(TimeSpan.FromSeconds(1));
        _ = ExecuteTicks(shield, time, ticks: 20_000);
        await Assert.That(Snapshot(shield).CurrentLimit).IsEqualTo(4);

        // Window 3: 21,000 is below the 22,000 threshold. Baseline becomes 12,000.
        time.Advance(TimeSpan.FromSeconds(1));
        _ = ExecuteTicks(shield, time, ticks: 21_000);
        await Assert.That(Snapshot(shield).CurrentLimit).IsEqualTo(4);

        // Window 4: 25,000 exceeds the 24,000 threshold, so the limit halves.
        time.Advance(TimeSpan.FromSeconds(1));
        _ = ExecuteTicks(shield, time, ticks: 25_000);
        await Assert.That(Snapshot(shield).CurrentLimit).IsEqualTo(2);
    }

    [Test]
    public async Task Half_Utilized_Healthy_Window_Grows_The_Limit()
    {
        var time = new FakeTimeProvider();
        var shield = Create(time, initial: 4);
        var gates = new[] { NewGate(), NewGate() };
        var executions = gates.Select(gate => shield.ExecuteAsync(_ => new ValueTask<int>(gate.Task)).AsTask()).ToArray();
        try
        {
            time.Advance(TimeSpan.FromMilliseconds(1));
        }
        finally
        {
            foreach (var gate in gates)
            {
                gate.TrySetResult(42);
            }
        }

        _ = await Task.WhenAll(executions);
        time.Advance(TimeSpan.FromSeconds(1));
        _ = ExecuteTicks(shield, time, ticks: 10_000);

        // Two running executions against a limit of four is exactly half utilization.
        await Assert.That(Snapshot(shield).CurrentLimit).IsEqualTo(5);
    }

    [Test]
    public async Task Sampling_Window_Honors_The_Time_Provider_Timestamp_Frequency()
    {
        var time = new MillisecondTimestampProvider();
        var shield = Shield.ConcurrencyLimit(new AdaptiveConcurrencyLimitOptions
        {
            InitialLimit = 4,
            MaxLimit = 10,
            DecreaseFactor = 0.5,
            SamplingWindow = TimeSpan.FromSeconds(1),
        }).WithTimeProvider(time);

        _ = await shield.ExecuteOutcomeAsync<int>(static _ => ValueTask.FromException<int>(new IOException()));
        time.Advance(milliseconds: 999);
        _ = await shield.ExecuteOutcomeAsync<int>(static _ => ValueTask.FromException<int>(new IOException()));
        await Assert.That(Snapshot(shield).CurrentLimit).IsEqualTo(4);

        time.Advance(milliseconds: 1);
        _ = await shield.ExecuteOutcomeAsync<int>(static _ => ValueTask.FromException<int>(new IOException()));
        await Assert.That(Snapshot(shield).CurrentLimit).IsEqualTo(2);
    }

    private static Shield Create(FakeTimeProvider time, int initial, double tolerance = 2) =>
        Shield.ConcurrencyLimit(new AdaptiveConcurrencyLimitOptions
        {
            InitialLimit = initial,
            MaxLimit = 10,
            DecreaseFactor = 0.5,
            LatencyTolerance = tolerance,
            SamplingWindow = TimeSpan.FromSeconds(1),
        }).WithTimeProvider(time);

    private static TaskCompletionSource<int> NewGate() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static ConcurrencyLimitStateSnapshot Snapshot(Shield shield) =>
        shield.GetStateSnapshot().Strategies.OfType<ConcurrencyLimitStateSnapshot>().Single();

    private static int ExecuteTicks(Shield shield, FakeTimeProvider time, long ticks) =>
        shield.Execute(_ =>
        {
            time.Advance(TimeSpan.FromTicks(ticks));
            return 42;
        });

    private sealed class MillisecondTimestampProvider : TimeProvider
    {
        private long _milliseconds;

        public override long TimestampFrequency => 1000;

        public override long GetTimestamp() => Volatile.Read(ref _milliseconds);

        public void Advance(long milliseconds) => Interlocked.Add(ref _milliseconds, milliseconds);
    }
}
