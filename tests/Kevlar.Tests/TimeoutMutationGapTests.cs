using Microsoft.Extensions.Time.Testing;

namespace Kevlar.Tests;

public class TimeoutMutationGapTests
{
    [Test]
    public async Task Asynchronous_Generated_Timeout_Is_Validated_Before_Execution()
    {
        var actionStarted = false;
        var shield = Shield.Timeout(options =>
        {
            options.TimeoutGenerator = static async _ =>
            {
                await Task.Yield();
                return TimeSpan.Zero;
            };
        });

        var outcome = await shield.ExecuteOutcomeAsync(_ =>
        {
            actionStarted = true;
            return new ValueTask<int>(42);
        }).AsTask().WaitForTestAsync(TestHelpers.DefaultTimeout);

        await Assert.That(actionStarted).IsFalse();
        await Assert.That(outcome.Exception).IsTypeOf<KevlarConfigurationException>();
        await Assert.That(outcome.Exception!.Message).Contains("TimeoutOptions.TimeoutGenerator");
    }

    [Test]
    public async Task Generated_Timeout_Above_The_Runtime_Timer_Limit_Is_Rejected_Before_Execution()
    {
        var actionStarted = false;
        var shield = Shield.Timeout(options =>
        {
            options.TimeoutGenerator = static _ => new ValueTask<TimeSpan>(TimeSpan.FromMilliseconds(4_294_967_295d));
        });

        var outcome = await shield.ExecuteOutcomeAsync(_ =>
        {
            actionStarted = true;
            return new ValueTask<int>(42);
        });

        await Assert.That(actionStarted).IsFalse();
        await Assert.That(outcome.Exception).IsTypeOf<KevlarConfigurationException>();
        await Assert.That(outcome.Exception!.Message).Contains("TimeoutOptions.TimeoutGenerator");
    }

    [Test]
    public async Task Timeout_Outcome_Surfaces_Only_After_An_Asynchronous_Hook_Completes()
    {
        var time = new FakeTimeProvider();
        var hookEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseHook = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hookFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var shield = Shield.Timeout(options =>
            {
                options.Timeout = TimeSpan.FromSeconds(1);
                options.OnTimeout = async _ =>
                {
                    hookEntered.TrySetResult();
                    await releaseHook.Task;
                    hookFinished.TrySetResult();
                };
            })
            .WithTimeProvider(time);

        var execution = shield.ExecuteOutcomeAsync<int>(async token =>
        {
            await Task.Delay(System.Threading.Timeout.InfiniteTimeSpan, token);
            return 1;
        }).AsTask();
        var hookFinishedAtCompletion = execution.ContinueWith(
            _ => hookFinished.Task.IsCompleted,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

        try
        {
            time.Advance(TimeSpan.FromSeconds(1));
            await hookEntered.Task.WaitForTestAsync(TestHelpers.DefaultTimeout);
        }
        finally
        {
            releaseHook.TrySetResult();
        }

        await Assert.That(await hookFinishedAtCompletion.WaitForTestAsync(TestHelpers.DefaultTimeout)).IsTrue();
        await Assert.That((await execution).Exception).IsTypeOf<TimeoutExceededException>();
    }

    [Test]
    public async Task Timeout_Callbacks_Observe_The_Enclosing_Deadline()
    {
        var time = new FakeTimeProvider();
        var expected = time.GetUtcNow().AddSeconds(10);
        DateTimeOffset? hookDeadline = null;
        DateTimeOffset? generatorDeadline = null;

        var withHook = Shield.Timeout(TimeSpan.FromSeconds(10))
            .Timeout(options =>
            {
                options.Timeout = TimeSpan.FromSeconds(1);
                options.OnTimeout = timeout =>
                {
                    hookDeadline = timeout.Context.Deadline;
                    return default;
                };
            })
            .WithTimeProvider(time);
        var timedOut = withHook.ExecuteOutcomeAsync<int>(async token =>
        {
            await Task.Delay(System.Threading.Timeout.InfiniteTimeSpan, token);
            return 1;
        }).AsTask();
        time.Advance(TimeSpan.FromSeconds(1));
        var outcome = await timedOut.WaitForTestAsync(TestHelpers.DefaultTimeout);

        await Assert.That(outcome.Exception).IsTypeOf<TimeoutExceededException>();
        await Assert.That(hookDeadline).IsEqualTo(expected);

        var withGenerator = Shield.Timeout(TimeSpan.FromSeconds(10))
            .Timeout(options =>
            {
                options.TimeoutGenerator = timeout =>
                {
                    generatorDeadline = timeout.Context.Deadline;
                    return new ValueTask<TimeSpan>(TimeSpan.FromSeconds(1));
                };
            })
            .WithTimeProvider(time);
        var result = await withGenerator.ExecuteAsync(static _ => new ValueTask<int>(42));

        await Assert.That(result).IsEqualTo(42);
        await Assert.That(generatorDeadline).IsEqualTo(expected.AddSeconds(1));
    }
}
