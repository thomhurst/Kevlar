using Kevlar.Testing;

namespace Kevlar.Tests;

public class ConcurrencyLimitMutationGapTests
{
    [Test]
    public async Task Synchronous_Queued_Execution_Observes_Caller_Cancellation()
    {
        var shield = Shield.ConcurrencyLimit(maxConcurrency: 1, queueLimit: 1);
        var release = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var active = shield.ExecuteAsync(_ => new ValueTask<int>(release.Task)).AsTask();
        using var cancellation = new CancellationTokenSource();
        var invoked = false;
        var queued = Task.Factory.StartNew(
            () => shield.ExecuteOutcome(_ =>
            {
                invoked = true;
                return 2;
            }, cancellation.Token),
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
        try
        {
            await Assert.That(SpinWait.SpinUntil(() => Snapshot(shield).QueuedExecutions == 1, TestHelpers.DefaultTimeout))
                .IsTrue();

            cancellation.Cancel();
            var outcome = await queued.WaitForTestAsync(TestHelpers.DefaultTimeout);

            await Assert.That(outcome.Exception).IsTypeOf<OperationCanceledException>();
            await Assert.That(((OperationCanceledException)outcome.Exception!).CancellationToken)
                .IsEqualTo(cancellation.Token);
            await Assert.That(invoked).IsFalse();
            await Assert.That(Snapshot(shield).QueuedExecutions).IsEqualTo(0);
        }
        finally
        {
            release.TrySetResult(1);
            await active.WaitForTestAsync(TestHelpers.DefaultTimeout);
        }

        await Assert.That(shield.Execute(static _ => 3)).IsEqualTo(3);
    }

    [Test]
    public async Task Descriptors_Expose_Queue_Limits_Notifications_And_Priority_Descriptions()
    {
        var plain = Shield.ConcurrencyLimit(options =>
        {
            options.MaxConcurrency = 4;
            options.QueueLimit = 2;
        });
        var notified = Shield.ConcurrencyLimit(options =>
        {
            options.MaxConcurrency = 4;
            options.QueueLimit = 2;
            options.OnRejected = static _ => default;
        });
        var priority = Shield.ConcurrencyLimit(options =>
        {
            options.MaxConcurrency = 4;
            options.QueueLimit = 2;
            options.UsePriorityQueue = true;
            options.OnRejected = static _ => default;
        });

        var plainDescriptor = plain.GetDescriptor().AssertContainsSingle<ConcurrencyLimitStrategyDescriptor>();
        await Assert.That(plainDescriptor.MaxConcurrency).IsEqualTo(4);
        await Assert.That(plainDescriptor.QueueLimit).IsEqualTo(2);
        await Assert.That(plainDescriptor.HasNotification).IsFalse();
        await Assert.That(plainDescriptor.Description).IsEqualTo("ConcurrencyLimit(4, queue 2)");

        var notifiedDescriptor = notified.GetDescriptor().AssertContainsSingle<ConcurrencyLimitStrategyDescriptor>();
        await Assert.That(notifiedDescriptor.HasNotification).IsTrue();

        var priorityDescriptor = priority.GetDescriptor().AssertContainsSingle<ConcurrencyLimitStrategyDescriptor>();
        await Assert.That(priorityDescriptor.QueueLimit).IsEqualTo(2);
        await Assert.That(priorityDescriptor.HasNotification).IsTrue();
        await Assert.That(priorityDescriptor.UsePriorityQueue).IsTrue();
        await Assert.That(priorityDescriptor.Description).IsEqualTo("ConcurrencyLimit(4, queue 2, priority queue)");
    }

    private static ConcurrencyLimitStateSnapshot Snapshot(Shield shield) =>
        shield.GetStateSnapshot().Strategies.OfType<ConcurrencyLimitStateSnapshot>().Single();
}
