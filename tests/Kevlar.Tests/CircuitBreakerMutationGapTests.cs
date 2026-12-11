using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Runtime.CompilerServices;
using Kevlar.Strategies;
using Microsoft.Extensions.Time.Testing;

namespace Kevlar.Tests;

public class CircuitBreakerMutationGapTests
{
    private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(5);

    [Test]
    [Arguments("plain")]
    [Arguments("slow")]
    [Arguments("slow-generator")]
    public async Task Closing_From_HalfOpen_Forgets_The_Failures_That_Opened_The_Circuit(string mode)
    {
        var time = new FakeTimeProvider();
        var monitor = new CircuitBreakerMonitor();
        var transitions = new ConcurrentQueue<(CircuitState From, CircuitState To)>();
        monitor.StateChanged += change => transitions.Enqueue((change.From, change.To));
        var shield = Shield.CircuitBreaker(options =>
        {
            options.FailureRatio = 0.5;
            options.MinimumThroughput = 2;
            options.SamplingWindow = TimeSpan.FromMinutes(1);
            options.BreakDuration = TimeSpan.FromSeconds(1);
            options.Monitor = monitor;
            if (mode != "plain")
            {
                options.SlowCallThreshold = TimeSpan.FromHours(1);
                options.SlowCallRatio = 1;
            }

            if (mode == "slow-generator")
            {
                options.BreakDurationGenerator = static _ => new ValueTask<TimeSpan>(TimeSpan.FromSeconds(1));
            }
        }).WithTimeProvider(time);

        await shield.ExecuteOutcomeAsync<int>(_ => throw new InvalidOperationException("first"));
        await shield.ExecuteOutcomeAsync<int>(_ => throw new InvalidOperationException("second"));
        await Assert.That(monitor.State).IsEqualTo(CircuitState.Open);

        time.Advance(TimeSpan.FromSeconds(1));
        await Assert.That(await shield.ExecuteAsync(_ => new ValueTask<int>(42))).IsEqualTo(42);
        await Assert.That(monitor.State).IsEqualTo(CircuitState.Closed);

        // The two failures that opened the circuit are still inside the sampling window. Had they
        // survived the close, this single failure would reach the minimum throughput and reopen.
        await shield.ExecuteOutcomeAsync<int>(_ => throw new InvalidOperationException("after close"));

        await Assert.That(monitor.State).IsEqualTo(CircuitState.Closed);
        await Assert.That(transitions.SequenceEqual(
        [
            (CircuitState.Closed, CircuitState.Open),
            (CircuitState.Open, CircuitState.HalfOpen),
            (CircuitState.HalfOpen, CircuitState.Closed),
        ])).IsTrue();
    }

    [Test]
    public async Task A_Slow_Minority_Of_The_Probe_Cohort_Still_Closes_The_Circuit()
    {
        var time = new FakeTimeProvider();
        var monitor = new CircuitBreakerMonitor();
        var shield = Shield.CircuitBreaker(options =>
        {
            options.FailureRatio = 1;
            options.MinimumThroughput = 1;
            options.HalfOpenProbes = 4;
            options.SamplingWindow = TimeSpan.FromMinutes(1);
            options.SlowCallThreshold = TimeSpan.FromMilliseconds(10);
            options.SlowCallRatio = 0.5;
            options.BreakDuration = TimeSpan.FromSeconds(1);
            options.Monitor = monitor;
        }).WithTimeProvider(time);

        _ = shield.Execute(_ =>
        {
            time.Advance(TimeSpan.FromMilliseconds(11));
            return 1;
        });
        await Assert.That(monitor.State).IsEqualTo(CircuitState.Open);
        time.Advance(TimeSpan.FromSeconds(1));

        // One slow probe out of four is 25%, below the 50% slow-call ratio.
        _ = shield.Execute(_ =>
        {
            time.Advance(TimeSpan.FromMilliseconds(11));
            return 2;
        });
        await Assert.That(monitor.State).IsEqualTo(CircuitState.HalfOpen);
        for (var probe = 0; probe < 3; probe++)
        {
            await Assert.That(shield.Execute(static _ => 3)).IsEqualTo(3);
        }

        await Assert.That(monitor.State).IsEqualTo(CircuitState.Closed);
    }

    [Test]
    public async Task BreakDuration_Statistics_Count_Only_Uninterrupted_Failures_Around_Slow_Successes()
    {
        var time = new FakeTimeProvider();
        var statistics = new List<(long FailureCount, int ConsecutiveFailures)>();

        Shield CreateBreaker(double failureRatio, int minimumThroughput, double slowCallRatio) => Shield.CircuitBreaker(options =>
        {
            options.FailureRatio = failureRatio;
            options.MinimumThroughput = minimumThroughput;
            options.SamplingWindow = TimeSpan.FromMinutes(1);
            options.SlowCallThreshold = TimeSpan.FromMilliseconds(10);
            options.SlowCallRatio = slowCallRatio;
            options.BreakDurationGenerator = item =>
            {
                statistics.Add((item.FailureCount, item.ConsecutiveFailures));
                return new ValueTask<TimeSpan>(TimeSpan.FromMinutes(1));
            };
        }).WithTimeProvider(time);

        ValueTask<int> SlowSuccess(Shield shield) => shield.ExecuteAsync(_ =>
        {
            time.Advance(TimeSpan.FromMilliseconds(11));
            return new ValueTask<int>(1);
        });

        // A slow success between two failures breaks the run: the trip reports one consecutive failure.
        var failureTrip = CreateBreaker(failureRatio: 0.6, minimumThroughput: 3, slowCallRatio: 1);
        await failureTrip.ExecuteOutcomeAsync<int>(_ => throw new InvalidOperationException("first"));
        _ = await SlowSuccess(failureTrip);
        await failureTrip.ExecuteOutcomeAsync<int>(_ => throw new InvalidOperationException("second"));

        // A trip caused by the slow success itself reports no consecutive failures.
        var slowTrip = CreateBreaker(failureRatio: 0.9, minimumThroughput: 2, slowCallRatio: 0.5);
        await slowTrip.ExecuteOutcomeAsync<int>(_ => throw new InvalidOperationException("only"));
        _ = await SlowSuccess(slowTrip);

        await Assert.That(statistics.SequenceEqual([(2L, 1), (1L, 0)])).IsTrue();
    }

    [Test]
    public async Task Invalid_Generated_BreakDuration_Releases_The_Opening_Reservation()
    {
        var calls = 0;
        var monitor = new CircuitBreakerMonitor();
        var shield = Shield.CircuitBreaker(options =>
        {
            options.ConsecutiveFailures = 1;
            options.Monitor = monitor;
            options.BreakDurationGenerator = _ => new ValueTask<TimeSpan>(
                ++calls == 1 ? TimeSpan.Zero : TimeSpan.FromMinutes(1));
        });

        _ = await Assert.That(async () => await shield.ExecuteAsync<int>(_ => throw new InvalidOperationException()))
            .Throws<KevlarConfigurationException>();
        await Assert.That(monitor.State).IsEqualTo(CircuitState.Closed);

        await shield.ExecuteOutcomeAsync<int>(_ => throw new InvalidOperationException());

        await Assert.That(calls).IsEqualTo(2);
        await Assert.That(monitor.State).IsEqualTo(CircuitState.Open);
    }

    [Test]
    public async Task Reset_While_The_BreakDuration_Generator_Runs_Allows_A_Later_Trip()
    {
        var generatorGate = new AsyncGate("generator");
        var calls = 0;
        var monitor = new CircuitBreakerMonitor();
        var shield = Shield.CircuitBreaker(options =>
        {
            options.ConsecutiveFailures = 1;
            options.Monitor = monitor;
            options.BreakDurationGenerator = async _ =>
            {
                if (Interlocked.Increment(ref calls) == 1)
                {
                    await generatorGate.EnterAsync();
                }

                return TimeSpan.FromMinutes(1);
            };
        });

        var stale = shield.ExecuteOutcomeAsync<int>(_ => throw new InvalidOperationException("stale")).AsTask();
        await generatorGate.WaitForEntryAsync();
        monitor.Reset();
        generatorGate.Release();

        var staleOutcome = await stale.WaitForTestAsync(WaitTimeout);
        await Assert.That(staleOutcome.Exception).IsTypeOf<InvalidOperationException>();
        await Assert.That(monitor.State).IsEqualTo(CircuitState.Closed);

        await shield.ExecuteOutcomeAsync<int>(_ => throw new InvalidOperationException("fresh"));

        await Assert.That(Volatile.Read(ref calls)).IsEqualTo(2);
        await Assert.That(monitor.State).IsEqualTo(CircuitState.Open);
    }

    [Test]
    public async Task Failure_Admitted_Before_Reset_Does_Not_Consult_The_BreakDuration_Generator()
    {
        var operationGate = new AsyncGate("operation");
        var calls = 0;
        var monitor = new CircuitBreakerMonitor();
        var shield = Shield.CircuitBreaker(options =>
        {
            options.ConsecutiveFailures = 1;
            options.Monitor = monitor;
            options.BreakDurationGenerator = _ =>
            {
                Interlocked.Increment(ref calls);
                return new ValueTask<TimeSpan>(TimeSpan.FromMinutes(1));
            };
        });

        var stale = shield.ExecuteOutcomeAsync<int>(async _ =>
        {
            await operationGate.EnterAsync();
            throw new InvalidOperationException("stale");
        }).AsTask();
        await operationGate.WaitForEntryAsync();
        monitor.Reset();
        operationGate.Release();

        var outcome = await stale.WaitForTestAsync(WaitTimeout);
        await Assert.That(outcome.Exception).IsTypeOf<InvalidOperationException>();
        await Assert.That(Volatile.Read(ref calls)).IsEqualTo(0);
        await Assert.That(monitor.State).IsEqualTo(CircuitState.Closed);
    }

    [Test]
    public async Task Unhandled_Probe_From_An_Earlier_Cohort_Does_Not_Free_A_Newer_Probe_Slot()
    {
        var time = new FakeTimeProvider();
        var monitor = new CircuitBreakerMonitor();
        var shield = Shield
            .When<InvalidOperationException>()
            .CircuitBreaker(options =>
            {
                options.ConsecutiveFailures = 1;
                options.BreakDuration = TimeSpan.FromSeconds(1);
                options.Monitor = monitor;
            })
            .WithTimeProvider(time);

        await shield.ExecuteOutcomeAsync<int>(_ => throw new InvalidOperationException("first opening"));
        time.Advance(TimeSpan.FromSeconds(1));
        var staleGate = new AsyncGate("stale probe");
        var staleProbe = shield.ExecuteOutcomeAsync<int>(async _ =>
        {
            await staleGate.EnterAsync();
            throw new ArgumentException("unhandled");
        }).AsTask();
        await staleGate.WaitForEntryAsync();

        monitor.Reset();
        await shield.ExecuteOutcomeAsync<int>(_ => throw new InvalidOperationException("second opening"));
        time.Advance(TimeSpan.FromSeconds(1));
        var currentGate = new AsyncGate("current probe");
        var currentProbe = shield.ExecuteAsync(async _ =>
        {
            await currentGate.EnterAsync();
            return 42;
        }).AsTask();
        await currentGate.WaitForEntryAsync();

        staleGate.Release();
        var staleOutcome = await staleProbe.WaitForTestAsync(WaitTimeout);
        await Assert.That(staleOutcome.Exception).IsTypeOf<ArgumentException>();

        var rejected = await shield.ExecuteOutcomeAsync(_ => new ValueTask<int>(1));
        await Assert.That(rejected.Exception).IsTypeOf<CircuitOpenException>();

        currentGate.Release();
        await Assert.That(await currentProbe.WaitForTestAsync(WaitTimeout)).IsEqualTo(42);
        await Assert.That(monitor.State).IsEqualTo(CircuitState.Closed);
    }

    [Test]
    public async Task Configured_Breaker_Releases_The_Slot_Of_An_Unhandled_Probe()
    {
        var time = new FakeTimeProvider();
        var monitor = new CircuitBreakerMonitor();
        var shield = Shield
            .When<InvalidOperationException>()
            .CircuitBreaker(options =>
            {
                options.ConsecutiveFailures = 1;
                options.BreakDuration = TimeSpan.FromSeconds(1);
                options.Monitor = monitor;
                options.OnStateChanged = static _ => default;
            })
            .WithTimeProvider(time);

        await shield.ExecuteOutcomeAsync<int>(_ => throw new InvalidOperationException());
        time.Advance(TimeSpan.FromSeconds(1));

        await shield.ExecuteOutcomeAsync<int>(_ => throw new ArgumentException());
        await Assert.That(monitor.State).IsEqualTo(CircuitState.HalfOpen);

        await Assert.That(await shield.ExecuteAsync(_ => new ValueTask<int>(42))).IsEqualTo(42);
        await Assert.That(monitor.State).IsEqualTo(CircuitState.Closed);
    }

    [Test]
    public async Task Isolating_A_HalfOpen_Circuit_Keeps_The_Opening_Failure()
    {
        var time = new FakeTimeProvider();
        var monitor = new CircuitBreakerMonitor();
        var failure = new InvalidOperationException("opening");
        var shield = Shield.CircuitBreaker(options =>
        {
            options.ConsecutiveFailures = 1;
            options.BreakDuration = TimeSpan.FromSeconds(1);
            options.Monitor = monitor;
        }).WithTimeProvider(time);

        await shield.ExecuteOutcomeAsync<int>(_ => throw failure);
        time.Advance(TimeSpan.FromSeconds(1));
        var probeGate = new AsyncGate("probe");
        var probe = shield.ExecuteAsync(async _ =>
        {
            await probeGate.EnterAsync();
            return 1;
        }).AsTask();
        await probeGate.WaitForEntryAsync();

        monitor.Isolate();
        var rejection = await Assert.That(async () => await shield.ExecuteAsync(_ => new ValueTask<int>(2)))
            .Throws<CircuitOpenException>();

        await Assert.That(rejection!.IsIsolated).IsTrue();
        await Assert.That(rejection.InnerException).IsSameReferenceAs(failure);

        probeGate.Release();
        await Assert.That(await probe.WaitForTestAsync(WaitTimeout)).IsEqualTo(1);
        await Assert.That(monitor.State).IsEqualTo(CircuitState.Isolated);
    }

    [Test]
    public async Task Async_State_Callback_Does_Not_Block_The_Caller_Entering_HalfOpen()
    {
        var time = new FakeTimeProvider();
        var callbackGate = new AsyncGate("half-open callback");
        var shield = Shield.CircuitBreaker(options =>
        {
            options.ConsecutiveFailures = 1;
            options.BreakDuration = TimeSpan.FromSeconds(1);
            options.OnStateChanged = async change =>
            {
                if (change.To == CircuitState.HalfOpen)
                {
                    await callbackGate.EnterAsync();
                }
            };
        }).WithTimeProvider(time);

        await shield.ExecuteOutcomeAsync<int>(_ => throw new InvalidOperationException());
        time.Advance(TimeSpan.FromSeconds(1));

        ValueTask<int> probe = default;
        var invocation = Task.Run(() =>
        {
            probe = shield.ExecuteAsync(_ => new ValueTask<int>(42));
        });
        try
        {
            await callbackGate.WaitForEntryAsync();

            // ExecuteAsync must hand back a pending task while the callback runs, not wait for it.
            await invocation.WaitForTestAsync(WaitTimeout);
        }
        finally
        {
            callbackGate.Release();
        }

        await Assert.That(await probe.AsTask().WaitForTestAsync(WaitTimeout)).IsEqualTo(42);
    }

    [Test]
    public async Task Ratio_Window_Keeps_Calls_From_The_Bucket_That_Started_One_Bucket_Later()
    {
        var time = new FakeTimeProvider();
        var monitor = new CircuitBreakerMonitor();
        var shield = CreateRatioBreaker(time, monitor, failureRatio: 0.5, minimumThroughput: 2);

        await shield.ExecuteAsync(_ => new ValueTask<int>(1));
        time.Advance(TimeSpan.FromSeconds(1));
        await shield.ExecuteAsync(_ => new ValueTask<int>(2));
        time.Advance(TimeSpan.FromSeconds(9));

        // The first success is a full window old and expired; the second is 9s old and still counts.
        await shield.ExecuteOutcomeAsync<int>(_ => throw new InvalidOperationException());

        await Assert.That(monitor.State).IsEqualTo(CircuitState.Open);
    }

    [Test]
    public async Task Partially_Elapsed_Ratio_Window_Forgets_Only_Expired_Buckets()
    {
        var time = new FakeTimeProvider();
        var monitor = new CircuitBreakerMonitor();
        var shield = CreateRatioBreaker(time, monitor, failureRatio: 0.5, minimumThroughput: 3);

        await shield.ExecuteOutcomeAsync<int>(_ => throw new InvalidOperationException("expired"));
        time.Advance(TimeSpan.FromSeconds(5));
        await shield.ExecuteAsync(_ => new ValueTask<int>(1));
        time.Advance(TimeSpan.FromSeconds(7));
        await shield.ExecuteAsync(_ => new ValueTask<int>(2));

        // 12s after the first failure it has left the 10s window: one failure in three calls.
        await shield.ExecuteOutcomeAsync<int>(_ => throw new InvalidOperationException("current"));

        await Assert.That(monitor.State).IsEqualTo(CircuitState.Closed);
    }

    [Test]
    public async Task Reset_Clears_Every_Ratio_Bucket()
    {
        var time = new FakeTimeProvider();
        var monitor = new CircuitBreakerMonitor();
        var shield = CreateRatioBreaker(time, monitor, failureRatio: 0.5, minimumThroughput: 3);

        await shield.ExecuteAsync(_ => new ValueTask<int>(1));
        time.Advance(TimeSpan.FromSeconds(2));
        await shield.ExecuteOutcomeAsync<int>(_ => throw new InvalidOperationException("before reset"));
        monitor.Reset();

        await shield.ExecuteAsync(_ => new ValueTask<int>(2));
        await shield.ExecuteAsync(_ => new ValueTask<int>(3));
        await shield.ExecuteOutcomeAsync<int>(_ => throw new InvalidOperationException("after reset"));

        await Assert.That(monitor.State).IsEqualTo(CircuitState.Closed);
    }

    [Test]
    public async Task Low_Frequency_TimeProvider_Measures_The_Break_Duration_In_Its_Own_Units()
    {
        var time = new MillisecondTimeProvider();
        var shield = Shield.CircuitBreaker(consecutiveFailures: 1, breakDuration: TimeSpan.FromSeconds(10))
            .WithTimeProvider(time);

        await shield.ExecuteOutcomeAsync<int>(_ => throw new InvalidOperationException());
        time.Advance(TimeSpan.FromSeconds(9));
        var rejection = await Assert.That(async () => await shield.ExecuteAsync(_ => new ValueTask<int>(1)))
            .Throws<CircuitOpenException>();

        await Assert.That(rejection!.RetryAfter!.Value > TimeSpan.FromMilliseconds(900)).IsTrue();
        await Assert.That(rejection.RetryAfter.Value < TimeSpan.FromMilliseconds(1100)).IsTrue();

        time.Advance(TimeSpan.FromSeconds(1));
        await Assert.That(await shield.ExecuteAsync(_ => new ValueTask<int>(42))).IsEqualTo(42);
    }

    [Test]
    public async Task Ratio_Probe_Success_Closes_The_Circuit_On_The_System_Clock()
    {
        var monitor = new CircuitBreakerMonitor();
        var transitions = new ConcurrentQueue<CircuitState>();
        monitor.StateChanged += change => transitions.Enqueue(change.To);
        var shield = Shield.CircuitBreaker(options =>
        {
            options.FailureRatio = 0.5;
            options.MinimumThroughput = 2;
            options.SamplingWindow = TimeSpan.FromMinutes(10);
            options.BreakDuration = TimeSpan.FromMilliseconds(1);
            options.Monitor = monitor;
        });

        await shield.ExecuteAsync(_ => new ValueTask<int>(1));
        await shield.ExecuteOutcomeAsync<int>(_ => throw new InvalidOperationException());
        var opened = Stopwatch.GetTimestamp();
        SpinWait.SpinUntil(() => Stopwatch.GetElapsedTime(opened) > TimeSpan.FromMilliseconds(5));

        await Assert.That(await shield.ExecuteAsync(_ => new ValueTask<int>(42))).IsEqualTo(42);

        await Assert.That(monitor.State).IsEqualTo(CircuitState.Closed);
        await Assert.That(transitions.SequenceEqual(
            [CircuitState.Open, CircuitState.HalfOpen, CircuitState.Closed])).IsTrue();
    }

    [Test]
    public async Task Reset_Discards_The_Ratio_Window_On_The_System_Clock()
    {
        var monitor = new CircuitBreakerMonitor();
        var shield = Shield.CircuitBreaker(options =>
        {
            options.FailureRatio = 0.5;
            options.MinimumThroughput = 1;
            options.SamplingWindow = TimeSpan.FromMinutes(10);
            options.BreakDuration = TimeSpan.FromMinutes(1);
            options.Monitor = monitor;
        });

        await shield.ExecuteAsync(_ => new ValueTask<int>(1));
        monitor.Reset();

        // Successes after the reset must land in the new window, so the failure is one of three.
        await shield.ExecuteAsync(_ => new ValueTask<int>(2));
        await shield.ExecuteAsync(_ => new ValueTask<int>(3));
        await shield.ExecuteOutcomeAsync<int>(_ => throw new InvalidOperationException());

        await Assert.That(monitor.State).IsEqualTo(CircuitState.Closed);
    }

    [Test]
    public async Task Success_Admitted_Before_Reset_Is_Not_Counted_On_The_System_Clock()
    {
        var monitor = new CircuitBreakerMonitor();
        var shield = Shield.CircuitBreaker(options =>
        {
            options.FailureRatio = 0.7;
            options.MinimumThroughput = 2;
            options.SamplingWindow = TimeSpan.FromMinutes(10);
            options.BreakDuration = TimeSpan.FromMinutes(1);
            options.Monitor = monitor;
        });
        var operationGate = new AsyncGate("stale success");
        var stale = shield.ExecuteAsync(async _ =>
        {
            await operationGate.EnterAsync();
            return 1;
        }).AsTask();
        await operationGate.WaitForEntryAsync();

        monitor.Reset();
        await shield.ExecuteOutcomeAsync<int>(_ => throw new InvalidOperationException("first"));
        operationGate.Release();
        await Assert.That(await stale.WaitForTestAsync(WaitTimeout)).IsEqualTo(1);

        // Counting the stale success would make this 2 of 3 (67%), below the 70% threshold.
        await shield.ExecuteOutcomeAsync<int>(_ => throw new InvalidOperationException("second"));

        await Assert.That(monitor.State).IsEqualTo(CircuitState.Open);
    }

    [Test]
    public async Task Monitor_Reports_An_Open_Circuit_Over_A_Later_HalfOpen_One()
    {
        var time = new FakeTimeProvider();
        var monitor = new CircuitBreakerMonitor();
        var open = Shield.CircuitBreaker(options =>
        {
            options.ConsecutiveFailures = 1;
            options.BreakDuration = TimeSpan.FromMinutes(1);
            options.Monitor = monitor;
        }).WithTimeProvider(time);
        var halfOpen = Shield.CircuitBreaker(options =>
        {
            options.ConsecutiveFailures = 1;
            options.BreakDuration = TimeSpan.FromSeconds(1);
            options.Monitor = monitor;
        }).WithTimeProvider(time);

        await open.ExecuteOutcomeAsync<int>(_ => throw new InvalidOperationException());
        await halfOpen.ExecuteOutcomeAsync<int>(_ => throw new InvalidOperationException());
        time.Advance(TimeSpan.FromSeconds(1));

        await Assert.That(monitor.State).IsEqualTo(CircuitState.Open);
    }

    [Test]
    public async Task Description_Lists_Each_Opt_In_Setting_On_Its_Own()
    {
        var probesOnly = Shield.CircuitBreaker(options =>
        {
            options.ConsecutiveFailures = 3;
            options.BreakDuration = TimeSpan.FromSeconds(30);
            options.HalfOpenProbes = 2;
        });
        var slowCallsOnly = Shield.CircuitBreaker(options =>
        {
            options.FailureRatio = 0.5;
            options.SamplingWindow = TimeSpan.FromSeconds(10);
            options.MinimumThroughput = 4;
            options.BreakDuration = TimeSpan.FromSeconds(30);
            options.SlowCallThreshold = TimeSpan.FromMilliseconds(10);
            options.SlowCallRatio = 1;
        });

        await Assert.That(probesOnly.ToString()).IsEqualTo("CircuitBreaker(3 consecutive, break 30s, probes 2)");
        await Assert.That(slowCallsOnly.ToString())
            .IsEqualTo("CircuitBreaker(50% over 10s, min 4, break 30s, slow >10ms ratio 100%)");
    }

    [Test]
    public async Task Description_Marks_Either_Local_Handling_Predicate()
    {
        var exceptionOnly = Shield.CircuitBreaker(options =>
        {
            options.ConsecutiveFailures = 1;
            options.BreakDuration = TimeSpan.FromSeconds(1);
            options.HandlesException = static _ => true;
        });
        var contextOnly = Shield.CircuitBreaker(options =>
        {
            options.ConsecutiveFailures = 1;
            options.BreakDuration = TimeSpan.FromSeconds(1);
            options.HandlesExceptionContext = static _ => true;
        });

        await Assert.That(exceptionOnly.ToString()).IsEqualTo("CircuitBreaker(1 consecutive, break 1s) (local handling)");
        await Assert.That(contextOnly.ToString()).IsEqualTo("CircuitBreaker(1 consecutive, break 1s) (local handling)");
    }

    [Test]
    public async Task Transition_Requested_By_Another_Thread_Waits_For_Its_Observers_And_Reentrant_Children()
    {
        var monitor = new CircuitBreakerMonitor();
        _ = Shield.CircuitBreaker(options => options.Monitor = monitor);
        var firstObserverEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstObserver = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var transitions = new ConcurrentQueue<(CircuitState From, CircuitState To)>();
        var isolations = 0;
        var reisolated = false;
        monitor.StateChanged += change =>
        {
            transitions.Enqueue((change.From, change.To));
            if (change.To == CircuitState.Isolated && Interlocked.Increment(ref isolations) == 1)
            {
                firstObserverEntered.TrySetResult();
                releaseFirstObserver.Task.GetAwaiter().GetResult();
            }
            else if (change.To == CircuitState.Closed && !reisolated)
            {
                reisolated = true;
                monitor.Isolate();
            }
        };

        var first = Task.Factory.StartNew(
            monitor.Isolate,
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
        await firstObserverEntered.Task.WaitForTestAsync(WaitTimeout);
        var second = Task.Factory.StartNew(
            () =>
            {
                monitor.Reset();
                return transitions.Count;
            },
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
        await WaitForStateAsync(monitor, CircuitState.Closed);

        releaseFirstObserver.TrySetResult();
        await first.WaitForTestAsync(WaitTimeout);
        var transitionsSeenWhenResetReturned = await second.WaitForTestAsync(WaitTimeout);

        // Reset returns only after its own observers and the isolation they queued have run.
        await Assert.That(transitionsSeenWhenResetReturned).IsEqualTo(3);
        await Assert.That(transitions.SequenceEqual(
        [
            (CircuitState.Closed, CircuitState.Isolated),
            (CircuitState.Isolated, CircuitState.Closed),
            (CircuitState.Closed, CircuitState.Isolated),
        ])).IsTrue();
        await Assert.That(monitor.State).IsEqualTo(CircuitState.Isolated);
    }

    [Test]
    [NotInParallel]
    public async Task Synchronous_Observer_Failures_Reach_The_Caller_Including_Reentrant_Transitions()
    {
        var monitor = new CircuitBreakerMonitor();
        _ = Shield.CircuitBreaker(options => options.Monitor = monitor);
        var isolatedFailure = new InvalidOperationException("isolated metrics");
        var closedFailure = new InvalidOperationException("closed metrics");
        var failMetrics = new AsyncLocal<bool>();
        var transitions = new ConcurrentQueue<(CircuitState From, CircuitState To)>();
        monitor.StateChanged += change =>
        {
            transitions.Enqueue((change.From, change.To));
            if (change.To == CircuitState.Isolated)
            {
                monitor.Reset();
            }
        };

        using (ListenForTransitions(failMetrics, state => state switch
               {
                   "isolated" => isolatedFailure,
                   "closed" => closedFailure,
                   _ => null,
               }))
        {
            var isolation = Task.Run(() =>
            {
                failMetrics.Value = true;
                monitor.Isolate();
            });

            var thrown = await Assert.That(async () => await isolation.WaitForTestAsync(WaitTimeout))
                .Throws<AggregateException>();

            await Assert.That(thrown!.InnerExceptions.Count).IsEqualTo(2);
            await Assert.That(thrown.InnerExceptions[0]).IsSameReferenceAs(isolatedFailure);
            await Assert.That(thrown.InnerExceptions[1]).IsSameReferenceAs(closedFailure);
        }

        await Assert.That(transitions.SequenceEqual(
        [
            (CircuitState.Closed, CircuitState.Isolated),
            (CircuitState.Isolated, CircuitState.Closed),
        ])).IsTrue();
        await Assert.That(monitor.State).IsEqualTo(CircuitState.Closed);
    }

    [Test]
    [NotInParallel]
    public async Task Async_Observer_Failure_Reaches_A_Caller_Waiting_On_Another_Publisher()
    {
        var monitor = new CircuitBreakerMonitor();
        var firstObserverEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstObserver = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var isolations = 0;
        _ = Shield.CircuitBreaker(options =>
        {
            options.Monitor = monitor;
            options.OnStateChanged = change =>
            {
                if (change.To == CircuitState.Isolated && Interlocked.Increment(ref isolations) == 1)
                {
                    firstObserverEntered.TrySetResult();
                    releaseFirstObserver.Task.GetAwaiter().GetResult();
                }

                return default;
            };
        });
        var closedFailure = new InvalidOperationException("closed metrics");
        var failMetrics = new AsyncLocal<bool>();

        using (ListenForTransitions(failMetrics, state => state == "closed" ? closedFailure : null))
        {
            var first = Task.Run(async () =>
            {
                failMetrics.Value = true;
                await monitor.IsolateAsync();
            });
            await firstObserverEntered.Task.WaitForTestAsync(WaitTimeout);
            var second = Task.Run(async () => await monitor.ResetAsync());
            await WaitForStateAsync(monitor, CircuitState.Closed);

            releaseFirstObserver.TrySetResult();
            await first.WaitForTestAsync(WaitTimeout);
            var thrown = await Assert.That(async () => await second.WaitForTestAsync(WaitTimeout))
                .Throws<InvalidOperationException>();

            await Assert.That(thrown).IsSameReferenceAs(closedFailure);
        }

        await Assert.That(monitor.State).IsEqualTo(CircuitState.Closed);
    }

    [Test]
    [NotInParallel]
    [Arguments("plain")]
    [Arguments("slow")]
    [Arguments("callback")]
    public async Task Failed_HalfOpen_Publication_Releases_The_Probe_Slot(string mode)
    {
        var time = new FakeTimeProvider();
        var monitor = new CircuitBreakerMonitor();
        var metricsFailure = new InvalidOperationException("half-open metrics");
        var failMetrics = new AsyncLocal<bool>();
        var shield = Shield.CircuitBreaker(options =>
        {
            options.BreakDuration = TimeSpan.FromSeconds(1);
            options.Monitor = monitor;
            if (mode == "slow")
            {
                options.FailureRatio = 1;
                options.MinimumThroughput = 1;
                options.SlowCallThreshold = TimeSpan.FromHours(1);
                options.SlowCallRatio = 1;
            }
            else
            {
                options.ConsecutiveFailures = 1;
            }

            if (mode == "callback")
            {
                options.OnStateChanged = static _ => default;
            }
        }).WithTimeProvider(time);

        await shield.ExecuteOutcomeAsync<int>(_ => throw new IOException("opening"));
        time.Advance(TimeSpan.FromSeconds(1));

        var invocations = 0;
        using (ListenForTransitions(failMetrics, state => state == "half_open" ? metricsFailure : null))
        {
            failMetrics.Value = true;
            var thrown = await Assert.That(async () => await shield.ExecuteAsync(_ =>
                {
                    invocations++;
                    return new ValueTask<int>(1);
                }))
                .Throws<InvalidOperationException>();
            failMetrics.Value = false;

            await Assert.That(thrown).IsSameReferenceAs(metricsFailure);
        }

        await Assert.That(await shield.ExecuteAsync(_ =>
        {
            invocations++;
            return new ValueTask<int>(42);
        })).IsEqualTo(42);
        await Assert.That(invocations).IsEqualTo(1);
        await Assert.That(monitor.State).IsEqualTo(CircuitState.Closed);
    }

    [Test]
    public async Task State_Recorder_Failure_Reaches_Sync_And_Async_Control_Callers()
    {
        var recordFailure = new InvalidOperationException("state recorder");
        Action<CircuitState> recordState = state =>
        {
            if (state == CircuitState.Isolated)
            {
                throw recordFailure;
            }
        };

        var syncCore = new CircuitBreakerCore(
            new CircuitBreakerOptions(),
            breakDurationGenerator: null,
            recordState,
            typeof(CircuitBreakerOptions));
        var syncThrown = await Assert.That(() => syncCore.Isolate()).Throws<InvalidOperationException>();
        await Assert.That(syncThrown).IsSameReferenceAs(recordFailure);
        await Assert.That(syncCore.State).IsEqualTo(CircuitState.Isolated);

        var callbackStates = new ConcurrentQueue<CircuitState>();
        var asyncCore = new CircuitBreakerCore(
            new CircuitBreakerOptions
            {
                OnStateChanged = change =>
                {
                    callbackStates.Enqueue(change.To);
                    return default;
                },
            },
            breakDurationGenerator: null,
            recordState,
            typeof(CircuitBreakerOptions));
        var attached = new ConcurrentQueue<string>();
        var listener = new DelegateTelemetryListener(telemetryEvent =>
            attached.Enqueue($"{telemetryEvent.ShieldName}:{telemetryEvent.EventName}"));
        asyncCore.AttachTelemetryListener(previous: null, listener, shieldName: "orders", strategyIndex: 0);

        var asyncThrown = await Assert.That(async () => await asyncCore.IsolateAsync())
            .Throws<InvalidOperationException>();

        await Assert.That(asyncThrown).IsSameReferenceAs(recordFailure);
        await Assert.That(callbackStates.SequenceEqual([CircuitState.Isolated])).IsTrue();
        await Assert.That(attached.SequenceEqual(["orders:circuit_isolated"])).IsTrue();
        GC.KeepAlive(listener);
    }

    [Test]
    public async Task Attached_Listeners_Receive_Each_Transition_Once_Per_Registration()
    {
        var core = CreateCore();
        var scopeOwner = new object();
        var first = new ConcurrentQueue<string>();
        var second = new ConcurrentQueue<string>();
        var firstListener = RecordingListener(first);
        var secondListener = RecordingListener(second);

        core.AttachTelemetryListener(previous: null, firstListener, shieldName: "scoped", strategyIndex: 0, scopeOwner);
        core.AttachTelemetryListener(previous: null, firstListener, shieldName: "scoped", strategyIndex: 0, scopeOwner);
        core.AttachTelemetryListener(previous: null, firstListener, shieldName: "orders", strategyIndex: 0);
        core.AttachTelemetryListener(previous: null, firstListener, shieldName: "orders", strategyIndex: 0);
        core.AttachTelemetryListener(previous: null, firstListener, shieldName: "orders", strategyIndex: 1);
        core.AttachTelemetryListener(previous: null, secondListener, shieldName: "billing", strategyIndex: 0);

        core.Isolate();
        core.Reset();

        await Assert.That(Sorted(first).SequenceEqual(Sorted(
        [
            "orders:0:circuit_closed:True:Information",
            "orders:0:circuit_isolated:False:Warning",
            "orders:1:circuit_closed:True:Information",
            "orders:1:circuit_isolated:False:Warning",
            "scoped:0:circuit_closed:True:Information",
            "scoped:0:circuit_isolated:False:Warning",
        ]))).IsTrue();
        await Assert.That(Sorted(second).SequenceEqual(Sorted(
        [
            "billing:0:circuit_closed:True:Information",
            "billing:0:circuit_isolated:False:Warning",
        ]))).IsTrue();
        GC.KeepAlive(firstListener);
        GC.KeepAlive(secondListener);
        GC.KeepAlive(scopeOwner);
    }

    [Test]
    public async Task Replacing_An_Attached_Listener_Removes_Only_Its_Matching_Registration()
    {
        var core = CreateCore();
        var scopeOwner = new object();
        var previous = new ConcurrentQueue<string>();
        var replacement = new ConcurrentQueue<string>();
        var other = new ConcurrentQueue<string>();
        var previousListener = RecordingListener(previous);
        var replacementListener = RecordingListener(replacement);
        var otherListener = RecordingListener(other);

        core.AttachTelemetryListener(previous: null, previousListener, shieldName: "orders", strategyIndex: 0);
        core.AttachTelemetryListener(previous: null, previousListener, shieldName: "orders", strategyIndex: 1);
        core.AttachTelemetryListener(previous: null, previousListener, shieldName: "billing", strategyIndex: 0);
        core.AttachTelemetryListener(previous: null, otherListener, shieldName: "orders", strategyIndex: 0);
        core.AttachTelemetryListener(previous: null, previousListener, shieldName: "orders", strategyIndex: 0, scopeOwner);
        core.AttachTelemetryListener(previousListener, replacementListener, shieldName: "orders", strategyIndex: 0);

        core.Isolate();

        await Assert.That(Sorted(previous).SequenceEqual(Sorted(
        [
            "billing:0:circuit_isolated:False:Warning",
            "orders:0:circuit_isolated:False:Warning",
            "orders:1:circuit_isolated:False:Warning",
        ]))).IsTrue();
        await Assert.That(replacement.SequenceEqual(["orders:0:circuit_isolated:False:Warning"])).IsTrue();
        await Assert.That(other.SequenceEqual(["orders:0:circuit_isolated:False:Warning"])).IsTrue();
        GC.KeepAlive(previousListener);
        GC.KeepAlive(replacementListener);
        GC.KeepAlive(otherListener);
        GC.KeepAlive(scopeOwner);
    }

    [Test]
    [NotInParallel]
    public async Task Collected_Listener_Does_Not_Stop_Delivery_To_Live_Listeners()
    {
        var core = CreateCore();
        var events = new ConcurrentQueue<string>();
        var live = RecordingListener(events);
        core.AttachTelemetryListener(previous: null, live, shieldName: "live", strategyIndex: 0);
        var transient = AttachTransientListener(core);
        for (var attempt = 0; attempt < 10 && transient.IsAlive; attempt++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }

        await Assert.That(transient.IsAlive).IsFalse();

        core.Isolate();

        await Assert.That(events.SequenceEqual(["live:0:circuit_isolated:False:Warning"])).IsTrue();
        GC.KeepAlive(live);
    }

    [Test]
    [NotInParallel]
    public async Task Global_Listeners_See_One_Transition_Event_With_State_Specific_Details()
    {
        var name = $"circuit-telemetry-{Guid.NewGuid():N}";
        var core = new CircuitBreakerCore(
            new CircuitBreakerOptions { Name = name },
            breakDurationGenerator: null,
            recordState: static _ =>
            {
            },
            optionsType: typeof(CircuitBreakerOptions));
        var attachedEvents = new ConcurrentQueue<string>();
        var attached = RecordingListener(attachedEvents);
        core.AttachTelemetryListener(previous: null, attached, shieldName: "orders", strategyIndex: 0);
        var globalEvents = new ConcurrentQueue<string>();

        using (KevlarDiagnostics.Listen(new DelegateTelemetryListener(telemetryEvent =>
               {
                   if (telemetryEvent.StrategyName == name)
                   {
                       globalEvents.Enqueue(
                           $"{telemetryEvent.EventName}:{telemetryEvent.IsSuccess}:{telemetryEvent.Severity}:{telemetryEvent.Delay}");
                   }
               })))
        {
            core.Isolate();
            core.Reset();
        }

        await Assert.That(globalEvents.SequenceEqual(
        [
            $"circuit_isolated:False:Warning:{TimeSpan.Zero}",
            $"circuit_closed:True:Information:{TimeSpan.Zero}",
        ])).IsTrue();
        await Assert.That(attachedEvents.Count).IsEqualTo(2);
        GC.KeepAlive(attached);
    }

    [Test]
    [NotInParallel]
    public async Task Throwing_Monitor_Handler_Is_Reported_As_A_Callback_Error()
    {
        var monitor = new CircuitBreakerMonitor();
        _ = Shield.CircuitBreaker(options => options.Monitor = monitor);
        var handlerFailure = new InvalidOperationException("monitor handler");
        monitor.StateChanged += _ => throw handlerFailure;
        var reported = new ConcurrentQueue<KevlarTelemetryEvent>();

        using (KevlarDiagnostics.Listen(new DelegateTelemetryListener(telemetryEvent =>
               {
                   if (ReferenceEquals(telemetryEvent.Exception, handlerFailure))
                   {
                       reported.Enqueue(telemetryEvent);
                   }
               })))
        {
            monitor.Isolate();
        }

        await Assert.That(reported.Count).IsEqualTo(1);
        var callbackError = reported.Single();
        await Assert.That(callbackError.EventName).IsEqualTo("callback_error");
        await Assert.That(callbackError.CallbackKind).IsEqualTo(CallbackErrorKind.CircuitMonitor);
        await Assert.That(callbackError.CallbackSource).IsEqualTo("CircuitBreakerMonitor.OnStateChanged");
        await Assert.That(monitor.State).IsEqualTo(CircuitState.Isolated);
    }

    private static Shield CreateRatioBreaker(
        TimeProvider timeProvider,
        CircuitBreakerMonitor monitor,
        double failureRatio,
        int minimumThroughput) => Shield
        .CircuitBreaker(options =>
        {
            options.FailureRatio = failureRatio;
            options.MinimumThroughput = minimumThroughput;
            options.SamplingWindow = TimeSpan.FromSeconds(10);
            options.BreakDuration = TimeSpan.FromMinutes(1);
            options.Monitor = monitor;
        })
        .WithTimeProvider(timeProvider);

    private static CircuitBreakerCore CreateCore() => new(
        new CircuitBreakerOptions(),
        breakDurationGenerator: null,
        recordState: static _ =>
        {
        },
        optionsType: typeof(CircuitBreakerOptions));

    private static DelegateTelemetryListener RecordingListener(ConcurrentQueue<string> events) =>
        new(telemetryEvent => events.Enqueue(
            $"{telemetryEvent.ShieldName}:{telemetryEvent.StrategyIndex}:{telemetryEvent.EventName}:{telemetryEvent.IsSuccess}:{telemetryEvent.Severity}"));

    private static string[] Sorted(IEnumerable<string> values) => values.Order(StringComparer.Ordinal).ToArray();

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference AttachTransientListener(CircuitBreakerCore core)
    {
        var listener = new DelegateTelemetryListener(static _ =>
        {
        });
        core.AttachTelemetryListener(previous: null, listener, shieldName: "transient", strategyIndex: 0);
        return new WeakReference(listener);
    }

    private static MeterListener ListenForTransitions(AsyncLocal<bool> scope, Func<string, Exception?> failureFor)
    {
        var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument is Counter<long> { Name: "kevlar.circuit_breaker.transitions" })
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            if (!scope.Value)
            {
                return;
            }

            foreach (var tag in tags)
            {
                if (tag.Key == "kevlar.circuit_breaker.state.to"
                    && tag.Value is string state
                    && failureFor(state) is { } failure)
                {
                    throw failure;
                }
            }
        });
        listener.Start();
        return listener;
    }

    private static async Task WaitForStateAsync(CircuitBreakerMonitor monitor, CircuitState expected)
    {
        var timeout = DateTime.UtcNow + WaitTimeout;
        while (monitor.State != expected && DateTime.UtcNow < timeout)
        {
            await Task.Yield();
        }

        await Assert.That(monitor.State).IsEqualTo(expected);
    }

    private sealed class DelegateTelemetryListener(Action<KevlarTelemetryEvent> onEvent) : IKevlarTelemetryListener
    {
        public void OnEvent(in KevlarTelemetryEvent telemetryEvent) => onEvent(telemetryEvent);
    }

    private sealed class MillisecondTimeProvider : TimeProvider
    {
        private long _milliseconds;

        public override long TimestampFrequency => 1_000;

        public override long GetTimestamp() => Volatile.Read(ref _milliseconds);

        public void Advance(TimeSpan elapsed) => Interlocked.Add(ref _milliseconds, (long)elapsed.TotalMilliseconds);
    }
}
