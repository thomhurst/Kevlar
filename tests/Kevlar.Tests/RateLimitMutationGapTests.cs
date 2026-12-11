using Kevlar.Testing;
using Microsoft.Extensions.Time.Testing;

namespace Kevlar.Tests;

public class RateLimitMutationGapTests
{
    [Test]
    public async Task Burst_Is_Admitted_Immediately_When_Queueing_Is_Enabled()
    {
        var time = new FakeTimeProvider();
        var shield = Shield.RateLimit(options =>
        {
            options.Permits = 1;
            options.Window = TimeSpan.FromSeconds(1);
            options.Burst = 3;
            options.QueueLimit = 1;
        }).WithTimeProvider(time);

        for (var index = 0; index < 3; index++)
        {
            var admitted = shield.ExecuteAsync(_ => new ValueTask<int>(index)).AsTask();
            await Assert.That(admitted.IsCompleted).IsTrue();
        }

        var queued = shield.ExecuteAsync(_ => new ValueTask<int>(3)).AsTask();
        await Assert.That(queued.IsCompleted).IsFalse();
        await Assert.That(async () => await shield.ExecuteAsync(_ => new ValueTask<int>(4)))
            .Throws<RateLimitExceededException>();

        time.Advance(TimeSpan.FromSeconds(1));
        await Assert.That(await queued.WaitForTestAsync(TestHelpers.DefaultTimeout)).IsEqualTo(3);
    }

    [Test]
    public async Task Synchronous_Queued_Executions_Observe_Caller_Cancellation()
    {
        var time = new FakeTimeProvider();
        var shield = Shield.RateLimit(options =>
        {
            options.Permits = 1;
            options.Window = TimeSpan.FromSeconds(1);
            options.QueueLimit = 2;
        }).WithTimeProvider(time);
        await Assert.That(shield.Execute(static _ => 0)).IsEqualTo(0);

        using var headCancellation = new CancellationTokenSource();
        using var tailCancellation = new CancellationTokenSource();
        var invoked = 0;
        var head = StartSynchronous(shield, headCancellation.Token, () => Interlocked.Increment(ref invoked));
        await Assert.That(SpinWait.SpinUntil(() => Snapshot(shield).QueuedExecutions == 1, TestHelpers.DefaultTimeout))
            .IsTrue();
        var tail = StartSynchronous(shield, tailCancellation.Token, () => Interlocked.Increment(ref invoked));
        await Assert.That(SpinWait.SpinUntil(() => Snapshot(shield).QueuedExecutions == 2, TestHelpers.DefaultTimeout))
            .IsTrue();

        // The tail waits for its turn behind the head; the head waits for its permit's due time.
        tailCancellation.Cancel();
        var tailOutcome = await tail.WaitForTestAsync(TestHelpers.DefaultTimeout);
        await Assert.That(tailOutcome.Exception).IsTypeOf<OperationCanceledException>();
        await Assert.That(Snapshot(shield).QueuedExecutions).IsEqualTo(1);

        headCancellation.Cancel();
        var headOutcome = await head.WaitForTestAsync(TestHelpers.DefaultTimeout);
        await Assert.That(headOutcome.Exception).IsTypeOf<OperationCanceledException>();
        await Assert.That(Snapshot(shield).QueuedExecutions).IsEqualTo(0);
        await Assert.That(Volatile.Read(ref invoked)).IsEqualTo(0);

        // Both cancelled reservations were refunded, so the next permit is due one window after the first.
        time.Advance(TimeSpan.FromSeconds(1));
        var next = shield.ExecuteAsync(_ => new ValueTask<int>(3)).AsTask();
        await Assert.That(next.IsCompleted).IsTrue();
        await Assert.That(await next).IsEqualTo(3);
    }

    [Test]
    public async Task Retry_After_Saturates_At_The_Maximum_TimeSpan_For_An_Unbounded_Window()
    {
        var shield = Shield.RateLimit(1, TimeSpan.MaxValue).WithTimeProvider(new FakeTimeProvider());

        await Assert.That(await shield.ExecuteAsync(_ => new ValueTask<int>(1))).IsEqualTo(1);
        var rejection = await Assert.That(async () => await shield.ExecuteAsync(_ => new ValueTask<int>(2)))
            .Throws<RateLimitExceededException>();

        await Assert.That(rejection!.RetryAfter).IsEqualTo(TimeSpan.MaxValue);
    }

    [Test]
    public async Task Descriptors_And_Snapshots_Expose_Configuration_For_Plain_And_Priority_Limiters()
    {
        var time = new FakeTimeProvider();
        var plain = Shield.RateLimit(options =>
        {
            options.Permits = 5;
            options.Window = TimeSpan.FromSeconds(1);
            options.Burst = 7;
            options.QueueLimit = 3;
        }).WithTimeProvider(time);
        var priority = Shield.RateLimit(options =>
        {
            options.Permits = 5;
            options.Window = TimeSpan.FromSeconds(1);
            options.Burst = 7;
            options.QueueLimit = 3;
            options.UsePriorityQueue = true;
            options.OnRejected = static _ => default;
        }).WithTimeProvider(time);

        var plainDescriptor = plain.GetDescriptor().AssertContainsSingle<RateLimitStrategyDescriptor>();
        await Assert.That(plainDescriptor.Permits).IsEqualTo(5);
        await Assert.That(plainDescriptor.Burst).IsEqualTo(7);
        await Assert.That(plainDescriptor.QueueLimit).IsEqualTo(3);
        await Assert.That(plainDescriptor.HasNotification).IsFalse();
        await Assert.That(plainDescriptor.Description).IsEqualTo("RateLimit(5/1s, burst 7, queue 3)");

        var priorityDescriptor = priority.GetDescriptor().AssertContainsSingle<RateLimitStrategyDescriptor>();
        await Assert.That(priorityDescriptor.Permits).IsEqualTo(5);
        await Assert.That(priorityDescriptor.Burst).IsEqualTo(7);
        await Assert.That(priorityDescriptor.QueueLimit).IsEqualTo(3);
        await Assert.That(priorityDescriptor.HasNotification).IsTrue();
        await Assert.That(priorityDescriptor.UsePriorityQueue).IsTrue();
        await Assert.That(priorityDescriptor.Description).IsEqualTo("RateLimit(5/1s, burst 7, queue 3, priority queue)");

        await Assert.That(await priority.ExecuteAsync(_ => new ValueTask<int>(1))).IsEqualTo(1);
        var snapshot = Snapshot(priority);
        await Assert.That(snapshot.AvailablePermits).IsEqualTo(6);
        await Assert.That(snapshot.QueuedExecutions).IsEqualTo(0);
    }

    private static Task<Outcome<int>> StartSynchronous(Shield shield, CancellationToken cancellationToken, Action onInvoked) =>
        Task.Factory.StartNew(
            () => shield.ExecuteOutcome(_ =>
            {
                onInvoked();
                return 1;
            }, cancellationToken),
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);

    private static RateLimitStateSnapshot Snapshot(Shield shield) =>
        shield.GetStateSnapshot().Strategies.OfType<RateLimitStateSnapshot>().Single();
}
