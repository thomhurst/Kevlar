using System.Collections.Concurrent;
using System.Runtime;
using Kevlar.Internal;
using Kevlar.Strategies;
using Microsoft.Extensions.Time.Testing;

namespace Kevlar.Tests;

public class CircuitBreakerDynamicOptionsTests
{
    [Test]
    public async Task Default_BreakDuration_Event_Rejects_Missing_Context()
    {
        var item = default(CircuitBreakerBreakDurationEvent);

        await Assert.That(() => item.Context).Throws<InvalidOperationException>();
    }

    [Test]
    public async Task BreakDurationGenerator_Receives_Typed_Outcome_And_Failure_Stats()
    {
        CircuitBreakerBreakDurationEvent<int> ratioEvent = default;
        var ratioBreaker = Shield.For<int>()
            .WhenResult(static result => result < 0)
            .CircuitBreaker(options =>
            {
                options.FailureRatio = 0.5;
                options.MinimumThroughput = 4;
                options.BreakDurationGenerator = item =>
                {
                    ratioEvent = item;
                    return new ValueTask<TimeSpan>(TimeSpan.FromMinutes(1));
                };
            });

        foreach (var result in new[] { 1, -1, 2, -2 })
        {
            _ = await ratioBreaker.ExecuteAsync(_ => new ValueTask<int>(result));
        }

        await Assert.That(ratioEvent.Outcome.Result).IsEqualTo(-2);
        await Assert.That(ratioEvent.FailureRate).IsEqualTo(0.5);
        await Assert.That(ratioEvent.FailureCount).IsEqualTo(2);
        await Assert.That(ratioEvent.ConsecutiveFailures).IsEqualTo(1);

        CircuitBreakerBreakDurationEvent<int> consecutiveEvent = default;
        var consecutiveBreaker = Shield.For<int>()
            .WhenResult(static result => result < 0)
            .CircuitBreaker(options =>
            {
                options.ConsecutiveFailures = 3;
                options.BreakDurationGenerator = item =>
                {
                    consecutiveEvent = item;
                    return new ValueTask<TimeSpan>(TimeSpan.FromMinutes(1));
                };
            });

        foreach (var result in new[] { -1, -2, -3 })
        {
            _ = await consecutiveBreaker.ExecuteAsync(_ => new ValueTask<int>(result));
        }

        await Assert.That(consecutiveEvent.Outcome.Result).IsEqualTo(-3);
        await Assert.That(consecutiveEvent.FailureRate).IsEqualTo(1);
        await Assert.That(consecutiveEvent.FailureCount).IsEqualTo(3);
        await Assert.That(consecutiveEvent.ConsecutiveFailures).IsEqualTo(3);
    }

    [Test]
    [NotInParallel] // TryStartNoGCRegion is process-wide; other tests' allocations or GC.Collect end the region.
    public async Task BreakDurationGenerator_Typed_Result_Not_Boxed()
    {
        var originalLatencyMode = GCSettings.LatencyMode;
        var generator = CircuitBreakerBreakDurationGenerator.Create<int>(static item =>
        {
            if (item.Outcome.Result != 42)
            {
                throw new InvalidOperationException();
            }

            return new ValueTask<TimeSpan>(TimeSpan.FromSeconds(1));
        });

        // Keep the original allowance for coverage instrumentation. Boxing on every call
        // would add about 240 KB, well above this 16 KB guard.
        var allocated = MeasureBreakDurationGeneratorAllocations(generator);
        Console.WriteLine($"Typed generator: {allocated} bytes for 10,000 invocations.");
        await Assert.That(allocated).IsLessThanOrEqualTo(16 * 1024);
        await Assert.That(GCSettings.LatencyMode).IsEqualTo(originalLatencyMode);
    }

    [Test]
    [NotInParallel] // TryStartNoGCRegion is process-wide; other tests' allocations or GC.Collect end the region.
    public async Task BreakDurationGenerator_Untyped_Result_Boxing_Exceeds_Typed_Budget()
    {
        var originalLatencyMode = GCSettings.LatencyMode;
        // Exercise real boxing through the untyped adapter as a positive control for the
        // typed guard. The same measured loop must still detect per-invocation allocations.
        object? boxedResult = null;
        var generator = CircuitBreakerBreakDurationGenerator.Create(item =>
        {
            // Retain the object outside the callback so the JIT cannot elide its boxing.
            boxedResult = item.Result;
            return new ValueTask<TimeSpan>(TimeSpan.FromSeconds(1));
        });

        var allocated = MeasureBreakDurationGeneratorAllocations(generator);
        Console.WriteLine($"Untyped generator: {allocated} bytes for 10,000 invocations.");
        await Assert.That(boxedResult).IsEqualTo(42);
        await Assert.That(allocated).IsGreaterThan(16 * 1024);
        await Assert.That(GCSettings.LatencyMode).IsEqualTo(originalLatencyMode);
    }

    [Test]
    [NotInParallel] // TryStartNoGCRegion is process-wide; other tests' allocations or GC.Collect end the region.
    public async Task BreakDurationGenerator_Allocation_Measurement_Restores_GC_After_Callback_Failure()
    {
        var originalLatencyMode = GCSettings.LatencyMode;
        var expected = new InvalidOperationException("measurement callback");
        var measuredCalls = 0;
        var generator = CircuitBreakerBreakDurationGenerator.Create<int>(_ =>
        {
            if (GCSettings.LatencyMode == GCLatencyMode.NoGCRegion)
            {
                measuredCalls++;
                throw expected;
            }

            return new ValueTask<TimeSpan>(TimeSpan.FromSeconds(1));
        });

        Exception? observed = null;
        try
        {
            _ = MeasureBreakDurationGeneratorAllocations(generator);
        }
        catch (Exception exception)
        {
            observed = exception;
        }

        await Assert.That(ReferenceEquals(observed, expected)).IsTrue();
        await Assert.That(measuredCalls).IsEqualTo(1);
        await Assert.That(GCSettings.LatencyMode).IsEqualTo(originalLatencyMode);
    }

    private static long MeasureBreakDurationGeneratorAllocations(
        CircuitBreakerBreakDurationGenerator generator)
    {
        var context = KevlarContext.Rent(
            CancellationToken.None,
            isSynchronous: false,
            TimeProvider.System,
            shieldName: null);
        var outcome = Outcome<int>.FromResult(42);
        var statistics = new CircuitBreakerFailureStatistics(1, 1, 1);

        try
        {
            for (var index = 0; index < 1_000; index++)
            {
                _ = generator.Invoke(in outcome, in statistics, context).Result;
            }

            // A collection can perturb allocation-context accounting even when this loop
            // allocates nothing. Isolate only the measurement, with room for the boxing
            // positive control and coverage probes. Callers must run without parallel tests.
            if (!GC.TryStartNoGCRegion(16 * 1024 * 1024))
            {
                throw new InvalidOperationException("Could not reserve a GC-free allocation measurement.");
            }

            try
            {
                var before = GC.GetAllocatedBytesForCurrentThread();
                for (var index = 0; index < 10_000; index++)
                {
                    _ = generator.Invoke(in outcome, in statistics, context).Result;
                }

                return GC.GetAllocatedBytesForCurrentThread() - before;
            }
            finally
            {
                // EndNoGCRegion also fails the test if a collection invalidated the region.
                GC.EndNoGCRegion();
            }
        }
        finally
        {
            KevlarContext.Return(context);
        }
    }

    [Test]
    public async Task StateChanged_Event_Carries_Triggering_And_Manual_Context()
    {
        var key = new KevlarKey<string>("breaker-state");
        (string? Name, string? Value, int StrategyIndex) execution = default;
        (string? Name, int PropertyCount, int StrategyIndex) manual = default;
        var monitor = new CircuitBreakerMonitor();
        var shield = Shield.CircuitBreaker(options =>
            {
                options.ConsecutiveFailures = 1;
                options.Monitor = monitor;
                options.OnStateChanged = item =>
                {
                    if (item.To == CircuitState.Open)
                    {
                        execution = (
                            item.Context.ShieldName,
                            item.Context.Properties.GetOrDefault<string>(key),
                            item.Context.StrategyIndex);
                    }
                    else if (item.To == CircuitState.Isolated)
                    {
                        manual = (
                            item.Context.ShieldName,
                            item.Context.Properties.Count,
                            item.Context.StrategyIndex);
                    }

                    return default;
                };
            })
            .WithName("orders");

        _ = await Assert.That(async () => await shield.ExecuteWithContextAsync<int, int>(
                42,
                (_, properties) => properties.Set(key, "visible"),
                static (_, _) => ValueTask.FromException<int>(new InvalidOperationException())))
            .Throws<InvalidOperationException>();

        await Assert.That(execution).IsEqualTo(("orders", "visible", 0));

        monitor.Isolate();

        await Assert.That(manual).IsEqualTo((null, 0, -1));
    }

    [Test]
    public async Task BreakDurationGenerator_Receives_Handled_Outcome_And_Context()
    {
        var timeProvider = new FakeTimeProvider();
        var durations = new Queue<TimeSpan>([TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3)]);
        var observed = new List<(object? Result, Exception? Exception, string? ShieldName)>();
        var shield = Shield.For<int>()
            .WhenResult(result => result < 0)
            .CircuitBreaker(options =>
            {
                options.ConsecutiveFailures = 1;
                options.BreakDurationGenerator = item =>
                {
                    observed.Add((
                        item.Outcome.Result,
                        item.Outcome.Exception,
                        item.Context.ShieldName));
                    return new ValueTask<TimeSpan>(durations.Dequeue());
                };
            })
            .WithName("dynamic-breaker")
            .WithTimeProvider(timeProvider);

        await Assert.That(await shield.ExecuteAsync(_ => new ValueTask<int>(-1))).IsEqualTo(-1);
        var firstRejection = await shield.ExecuteOutcomeAsync(_ => new ValueTask<int>(1));
        await Assert.That(firstRejection.Exception).IsTypeOf<CircuitOpenException>();
        await Assert.That(((CircuitOpenException)firstRejection.Exception!).RetryAfter).IsEqualTo(TimeSpan.FromSeconds(1));

        timeProvider.Advance(TimeSpan.FromSeconds(1));
        await Assert.That(await shield.ExecuteAsync(_ => new ValueTask<int>(-2))).IsEqualTo(-2);
        var secondRejection = await shield.ExecuteOutcomeAsync(_ => new ValueTask<int>(1));
        await Assert.That(((CircuitOpenException)secondRejection.Exception!).RetryAfter).IsEqualTo(TimeSpan.FromSeconds(3));

        await Assert.That(observed.Count).IsEqualTo(2);
        await Assert.That(observed[0].Result).IsEqualTo(-1);
        await Assert.That(observed[0].Exception).IsNull();
        await Assert.That(observed[0].ShieldName).IsEqualTo("dynamic-breaker");
        await Assert.That(observed[1].Result).IsEqualTo(-2);
    }

    [Test]
    public async Task BreakDurationGenerator_Runs_Outside_Lock_And_Discards_Stale_Result()
    {
        var monitor = new CircuitBreakerMonitor();
        var generatorEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseGenerator = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var shield = Shield.CircuitBreaker(options =>
        {
            options.ConsecutiveFailures = 1;
            options.Monitor = monitor;
            options.BreakDurationGenerator = async _ =>
            {
                generatorEntered.SetResult();
                monitor.Isolate();
                await releaseGenerator.Task;
                return TimeSpan.FromMinutes(1);
            };
        });

        var execution = shield.ExecuteOutcomeAsync<int>(_ => throw new InvalidOperationException()).AsTask();
        await generatorEntered.Task.WaitForTestAsync(TimeSpan.FromSeconds(5));
        await Assert.That(monitor.State).IsEqualTo(CircuitState.Isolated);

        releaseGenerator.SetResult();
        var outcome = await execution.WaitForTestAsync(TimeSpan.FromSeconds(5));
        await Assert.That(outcome.Exception).IsTypeOf<InvalidOperationException>();
        await Assert.That(monitor.State).IsEqualTo(CircuitState.Isolated);
    }

    [Test]
    public async Task BreakDurationGenerator_Failure_Propagates_Exactly_And_Allows_Another_Trip()
    {
        var generatorFailure = new InvalidOperationException("generator");
        var calls = 0;
        var monitor = new CircuitBreakerMonitor();
        var shield = Shield.CircuitBreaker(options =>
        {
            options.ConsecutiveFailures = 1;
            options.Monitor = monitor;
            options.BreakDurationGenerator = _ => ++calls == 1
                ? ValueTask.FromException<TimeSpan>(generatorFailure)
                : new ValueTask<TimeSpan>(TimeSpan.FromMinutes(1));
        });

        var thrown = await Assert.That(async () =>
                await shield.ExecuteAsync<int>(_ => throw new ApplicationException("operation")))
            .Throws<InvalidOperationException>();

        await Assert.That(ReferenceEquals(thrown, generatorFailure)).IsTrue();
        await Assert.That(monitor.State).IsEqualTo(CircuitState.Closed);

        await shield.ExecuteOutcomeAsync<int>(_ => throw new ApplicationException("operation"));
        await Assert.That(monitor.State).IsEqualTo(CircuitState.Open);
    }

    [Test]
    public async Task Synchronous_BreakDurationGenerator_Failure_Releases_The_Opening_Reservation()
    {
        var expected = new InvalidOperationException("synchronous generator");
        var calls = 0;
        var monitor = new CircuitBreakerMonitor();
        var shield = Shield.CircuitBreaker(options =>
        {
            options.ConsecutiveFailures = 1;
            options.Monitor = monitor;
            options.BreakDurationGenerator = _ =>
            {
                if (++calls == 1)
                {
                    throw expected;
                }

                return new ValueTask<TimeSpan>(TimeSpan.FromMinutes(1));
            };
        });

        var thrown = await Assert.That(async () =>
                await shield.ExecuteAsync<int>(_ => throw new ApplicationException("operation")))
            .Throws<InvalidOperationException>();
        await Assert.That(ReferenceEquals(thrown, expected)).IsTrue();
        await Assert.That(monitor.State).IsEqualTo(CircuitState.Closed);

        await shield.ExecuteOutcomeAsync<int>(_ => throw new ApplicationException("operation"));
        await Assert.That(calls).IsEqualTo(2);
        await Assert.That(monitor.State).IsEqualTo(CircuitState.Open);
    }

    [Test]
    public async Task Generated_BreakDuration_Must_Be_Positive()
    {
        var shield = Shield.CircuitBreaker(options =>
        {
            options.ConsecutiveFailures = 1;
            options.BreakDurationGenerator = _ => new ValueTask<TimeSpan>(TimeSpan.Zero);
        });

        await Assert.That(async () =>
            await shield.ExecuteAsync<int>(_ => throw new InvalidOperationException()))
            .Throws<KevlarConfigurationException>();
    }

    [Test]
    public async Task Asynchronously_Generated_BreakDuration_Must_Be_Positive()
    {
        var monitor = new CircuitBreakerMonitor();
        var shield = Shield.CircuitBreaker(options =>
        {
            options.ConsecutiveFailures = 1;
            options.Monitor = monitor;
            options.BreakDurationGenerator = async _ =>
            {
                await Task.Yield();
                return TimeSpan.Zero;
            };
        });

        _ = await Assert.That(async () =>
            await shield.ExecuteAsync<int>(_ => throw new InvalidOperationException()))
            .Throws<KevlarConfigurationException>();
        await Assert.That(monitor.State).IsEqualTo(CircuitState.Closed);
    }

    [Test]
    public async Task Caller_Cancellation_During_BreakDurationGenerator_Propagates_Exactly()
    {
        using var cancellation = new CancellationTokenSource();
        var generatorEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseGenerator = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var monitor = new CircuitBreakerMonitor();
        var shield = Shield.CircuitBreaker(options =>
        {
            options.ConsecutiveFailures = 1;
            options.Monitor = monitor;
            options.BreakDurationGenerator = async item =>
            {
                generatorEntered.SetResult();
                await releaseGenerator.Task;
                item.Context.CancellationToken.ThrowIfCancellationRequested();
                return TimeSpan.FromMinutes(1);
            };
        });

        var execution = shield.ExecuteAsync<int>(
            _ => throw new InvalidOperationException("operation"),
            cancellation.Token).AsTask();
        await generatorEntered.Task.WaitForTestAsync(TimeSpan.FromSeconds(5));
        cancellation.Cancel();
        releaseGenerator.SetResult();

        var thrown = await Assert.That(async () => await execution).Throws<OperationCanceledException>();
        await Assert.That(thrown!.CancellationToken).IsEqualTo(cancellation.Token);
        await Assert.That(monitor.State).IsEqualTo(CircuitState.Closed);
    }

    [Test]
    public async Task Concurrent_Trip_Invokes_One_BreakDurationGenerator()
    {
        var generatorEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseGenerator = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var monitor = new CircuitBreakerMonitor();
        var shield = Shield.CircuitBreaker(options =>
        {
            options.ConsecutiveFailures = 1;
            options.Monitor = monitor;
            options.BreakDurationGenerator = async _ =>
            {
                Interlocked.Increment(ref calls);
                generatorEntered.SetResult();
                await releaseGenerator.Task;
                return TimeSpan.FromMinutes(1);
            };
        });

        var executions = Enumerable.Range(0, 32)
            .Select(_ => shield.ExecuteOutcomeAsync<int>(_ => throw new InvalidOperationException()).AsTask())
            .ToArray();
        await generatorEntered.Task.WaitForTestAsync(TimeSpan.FromSeconds(5));
        await Task.Yield();
        await Assert.That(calls).IsEqualTo(1);

        releaseGenerator.SetResult();
        await Task.WhenAll(executions).WaitForTestAsync(TimeSpan.FromSeconds(5));
        await Assert.That(monitor.State).IsEqualTo(CircuitState.Open);
    }

    [Test]
    public async Task Failure_During_Pending_Generator_Remains_In_Ratio_Window()
    {
        var timeProvider = new FakeTimeProvider();
        var generatorEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseGenerator = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var generatorFailure = new InvalidOperationException("generator");
        var generatorCalls = 0;
        var monitor = new CircuitBreakerMonitor();
        var shield = Shield.CircuitBreaker(options =>
        {
            options.FailureRatio = 0.5;
            options.MinimumThroughput = 2;
            options.SamplingWindow = TimeSpan.FromSeconds(10);
            options.Monitor = monitor;
            options.BreakDurationGenerator = async _ =>
            {
                if (Interlocked.Increment(ref generatorCalls) > 1)
                {
                    return TimeSpan.FromMinutes(1);
                }

                generatorEntered.SetResult();
                await releaseGenerator.Task;
                throw generatorFailure;
            };
        }).WithTimeProvider(timeProvider);

        await shield.ExecuteAsync(_ => ValueTask.CompletedTask);
        var opening = shield.ExecuteOutcomeAsync<int>(
            _ => ValueTask.FromException<int>(new ApplicationException("first"))).AsTask();
        await generatorEntered.Task.WaitForTestAsync(TimeSpan.FromSeconds(5));

        timeProvider.Advance(TimeSpan.FromSeconds(9));
        await shield.ExecuteOutcomeAsync<int>(
            _ => ValueTask.FromException<int>(new ApplicationException("pending")));
        releaseGenerator.SetResult();
        var openingOutcome = await opening;
        await Assert.That(ReferenceEquals(openingOutcome.Exception, generatorFailure)).IsTrue();

        timeProvider.Advance(TimeSpan.FromSeconds(2));
        await shield.ExecuteAsync(_ => ValueTask.CompletedTask);
        await shield.ExecuteAsync(_ => ValueTask.CompletedTask);
        await shield.ExecuteOutcomeAsync<int>(
            _ => ValueTask.FromException<int>(new ApplicationException("latest")));

        await Assert.That(monitor.State).IsEqualTo(CircuitState.Open);
    }

    [Test]
    public async Task Async_State_Callback_Is_Awaited_Before_Monitor_And_Serializes_Transitions()
    {
        var monitor = new CircuitBreakerMonitor();
        var callbackEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCallback = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var events = new ConcurrentQueue<string>();
        var activeCallbacks = 0;
        var maximumConcurrentCallbacks = 0;
        var shield = Shield.CircuitBreaker(options =>
        {
            options.ConsecutiveFailures = 1;
            options.BreakDuration = TimeSpan.FromMinutes(1);
            options.Monitor = monitor;
            options.OnStateChanged = async change =>
            {
                var active = Interlocked.Increment(ref activeCallbacks);
                InterlockedExtensions.Max(ref maximumConcurrentCallbacks, active);
                events.Enqueue($"callback:{change.To}:start");
                if (change.To == CircuitState.Open)
                {
                    callbackEntered.SetResult();
                    await releaseCallback.Task;
                }

                events.Enqueue($"callback:{change.To}:end");
                Interlocked.Decrement(ref activeCallbacks);
            };
        });
        monitor.StateChanged += change => events.Enqueue($"monitor:{change.To}");

        var opening = shield.ExecuteOutcomeAsync<int>(_ => throw new InvalidOperationException()).AsTask();
        await callbackEntered.Task.WaitForTestAsync(TimeSpan.FromSeconds(5));
        await Assert.That(opening.IsCompleted).IsFalse();

        var reset = monitor.ResetAsync().AsTask();
        await Assert.That(reset.IsCompleted).IsFalse();
        releaseCallback.SetResult();
        await Task.WhenAll(opening, reset).WaitForTestAsync(TimeSpan.FromSeconds(5));

        await Assert.That(events.SequenceEqual(
        [
            "callback:Open:start",
            "callback:Open:end",
            "monitor:Open",
            "callback:Closed:start",
            "callback:Closed:end",
            "monitor:Closed",
        ])).IsTrue();
        await Assert.That(maximumConcurrentCallbacks).IsEqualTo(1);
    }

    [Test]
    public async Task Async_State_Callback_Can_Await_Reentrant_Control()
    {
        var monitor = new CircuitBreakerMonitor();
        var observed = new ConcurrentQueue<CircuitState>();
        _ = Shield.CircuitBreaker(options =>
        {
            options.Monitor = monitor;
            options.OnStateChanged = async change =>
            {
                observed.Enqueue(change.To);
                if (change.To == CircuitState.Isolated)
                {
                    await monitor.ResetAsync();
                }
            };
        });

        await monitor.IsolateAsync().AsTask().WaitForTestAsync(TimeSpan.FromSeconds(5));

        await Assert.That(observed.SequenceEqual([CircuitState.Isolated, CircuitState.Closed])).IsTrue();
        await Assert.That(monitor.State).IsEqualTo(CircuitState.Closed);
    }

    [Test]
    public async Task Async_State_Callback_Failure_Does_Not_Skip_Monitor_And_Preserves_Instance()
    {
        var callbackFailure = new InvalidOperationException("async callback");
        var monitor = new CircuitBreakerMonitor();
        CircuitState? observed = null;
        var shield = Shield.CircuitBreaker(options =>
        {
            options.ConsecutiveFailures = 1;
            options.Monitor = monitor;
            options.OnStateChanged = _ => ValueTask.FromException(callbackFailure);
        });
        monitor.StateChanged += change => observed = change.To;

        var operationFailure = new ApplicationException("operation");
        var thrown = await Assert.That(async () =>
                await shield.ExecuteAsync<int>(_ => throw operationFailure))
            .Throws<ApplicationException>();

        await Assert.That(ReferenceEquals(thrown, operationFailure)).IsTrue();
        await Assert.That(observed).IsEqualTo(CircuitState.Open);
        await Assert.That(monitor.State).IsEqualTo(CircuitState.Open);
    }

    [Test]
    public async Task Configured_Breaker_Preserves_Operation_Failure_When_Predicate_Throws()
    {
        var predicateFailure = new InvalidOperationException("predicate");
        var shield = Shield.When(_ => throw predicateFailure).CircuitBreaker(options =>
        {
            options.OnStateChanged = static _ => ValueTask.CompletedTask;
        });
        var strategy = (CircuitBreakerStrategy)shield.Strategies.Single();
        var context = KevlarContext.Rent(default, isSynchronous: false, TimeProvider.System, shieldName: null);

        try
        {
            var continuation = new Continuation<int, object?>(
                next: null,
                static (_, _) => new ValueTask<Outcome<int>>(
                    Outcome<int>.FromException(new ApplicationException("operation"))),
                state: null);

            var execution = strategy.ExecuteAsync(continuation, context);

            await Assert.That(execution.IsCompleted).IsTrue();
            await Assert.That(execution.IsCompletedSuccessfully).IsTrue();
            var outcome = await execution;
            await Assert.That(outcome.Exception).IsTypeOf<ApplicationException>();
            await Assert.That(outcome.Exception).IsNotSameReferenceAs(predicateFailure);
        }
        finally
        {
            KevlarContext.Return(context);
        }
    }

    [Test]
    public async Task Dynamic_Breaker_Records_Probe_When_Synchronous_HalfOpen_Callback_Fails()
    {
        var timeProvider = new FakeTimeProvider();
        var callbackFailure = new InvalidOperationException("half-open callback");
        var failCallback = true;
        var shield = Shield.CircuitBreaker(options =>
        {
            options.ConsecutiveFailures = 1;
            options.BreakDurationGenerator = static _ =>
                new ValueTask<TimeSpan>(TimeSpan.FromSeconds(1));
            options.OnStateChanged = change =>
            {
                if (change.To == CircuitState.HalfOpen && failCallback)
                {
                    failCallback = false;
                    throw callbackFailure;
                }

                return default;
            };
        }).WithTimeProvider(timeProvider);

        await shield.ExecuteOutcomeAsync<int>(_ => throw new ApplicationException("open"));
        timeProvider.Advance(TimeSpan.FromSeconds(1));

        await Assert.That(await shield.ExecuteAsync(_ => new ValueTask<int>(1))).IsEqualTo(1);

        await Assert.That(await shield.ExecuteAsync(_ => new ValueTask<int>(42))).IsEqualTo(42);
    }

    [Test]
    public async Task Dynamic_Breaker_Records_Probe_When_Async_HalfOpen_Callback_Fails()
    {
        var timeProvider = new FakeTimeProvider();
        var expected = new InvalidOperationException("async half-open callback");
        var failCallback = true;
        var shield = Shield.CircuitBreaker(options =>
        {
            options.ConsecutiveFailures = 1;
            options.BreakDurationGenerator = static _ =>
                new ValueTask<TimeSpan>(TimeSpan.FromSeconds(1));
            options.OnStateChanged = change =>
            {
                if (change.To == CircuitState.HalfOpen && failCallback)
                {
                    failCallback = false;
                    return ValueTask.FromException(expected);
                }

                return ValueTask.CompletedTask;
            };
        }).WithTimeProvider(timeProvider);

        await shield.ExecuteOutcomeAsync<int>(_ => throw new ApplicationException("open"));
        timeProvider.Advance(TimeSpan.FromSeconds(1));

        await Assert.That(await shield.ExecuteAsync(_ => new ValueTask<int>(1))).IsEqualTo(1);
        await Assert.That(await shield.ExecuteAsync(_ => new ValueTask<int>(42))).IsEqualTo(42);
    }

    [Test]
    public async Task Dynamic_Breaker_Description_Does_Not_Execute_Generator()
    {
        var calls = 0;
        var shield = Shield.CircuitBreaker(options =>
        {
            options.ConsecutiveFailures = 2;
            options.BreakDurationGenerator = _ =>
            {
                calls++;
                return new ValueTask<TimeSpan>(TimeSpan.FromSeconds(1));
            };
        });

        await Assert.That(shield.ToString()).IsEqualTo("CircuitBreaker(2 consecutive, break dynamic)");
        await Assert.That(calls).IsEqualTo(0);
    }
}

file static class InterlockedExtensions
{
    public static void Max(ref int target, int value)
    {
        var current = Volatile.Read(ref target);
        while (current < value)
        {
            var observed = Interlocked.CompareExchange(ref target, value, current);
            if (observed == current)
            {
                return;
            }

            current = observed;
        }
    }
}
