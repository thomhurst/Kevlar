using Kevlar.Testing;

namespace Kevlar.Tests;

public class FallbackMutationGapTests
{
    [Test]
    public async Task Every_Typed_Local_Handling_Option_Is_Reported_As_A_Handling_Override()
    {
        Action<FallbackOptions<int>>[] overrides =
        [
            static options => options.HandlesException = static _ => true,
            static options => options.HandlesResult = static _ => true,
            static options => options.HandlesExceptionContext = static _ => true,
            static options => options.HandlesResultContext = static _ => true,
        ];
        foreach (var configure in overrides)
        {
            var shield = Shield.For<int>().FallbackTo(42, configure);
            var descriptor = shield.GetDescriptor().AssertContainsSingle<FallbackStrategyDescriptor>();
            await Assert.That(descriptor.HasHandlingOverride).IsTrue();
            await Assert.That(shield.ToString()).Contains("(local handling)");
        }

        var shared = Shield.For<int>().FallbackTo(42, static options => options.OnFallback = static _ => default);
        await Assert.That(shared.GetDescriptor().AssertContainsSingle<FallbackStrategyDescriptor>().HasHandlingOverride)
            .IsFalse();
        await Assert.That(shared.ToString()).DoesNotContain("(local handling)");
    }

    [Test]
    public async Task Every_Void_Local_Handling_Option_Is_Reported_As_A_Handling_Override()
    {
        Action<FallbackOptions>[] overrides =
        [
            static options => options.HandlesException = static _ => true,
            static options => options.HandlesExceptionContext = static _ => true,
        ];
        foreach (var configure in overrides)
        {
            var shield = Shield.Empty.Fallback(static (_, _) => default, configure);
            var descriptor = shield.GetDescriptor().AssertContainsSingle<FallbackStrategyDescriptor>();
            await Assert.That(descriptor.HasHandlingOverride).IsTrue();
            await Assert.That(shield.ToString()).Contains("(local handling)");
        }

        var shared = Shield.Empty.Fallback(static (_, _) => default, static options => options.OnFallback = static _ => default);
        await Assert.That(shared.GetDescriptor().AssertContainsSingle<FallbackStrategyDescriptor>().HasHandlingOverride)
            .IsFalse();
        await Assert.That(shared.ToString()).DoesNotContain("(local handling)");
    }

    [Test]
    public async Task Constant_And_Factory_Fallbacks_Have_Distinct_Descriptions()
    {
        var constant = Shield.For<int>().FallbackTo(42);
        var factory = Shield.For<int>().Fallback(static _ => new ValueTask<int>(42));

        await Assert.That(constant.GetDescriptor().AssertContainsSingle<FallbackStrategyDescriptor>().Description)
            .IsEqualTo("Fallback(value)");
        await Assert.That(factory.GetDescriptor().AssertContainsSingle<FallbackStrategyDescriptor>().Description)
            .IsEqualTo("Fallback");
    }

    [Test]
    public async Task Context_Predicates_Receive_The_Fallback_Strategy_Index()
    {
        var typedIndex = -1;
        var typed = Shield.For<int>()
            .Timeout(TimeSpan.FromMinutes(1))
            .WhenContext(handling =>
            {
                typedIndex = handling.StrategyIndex;
                return handling.Outcome.Exception is IOException;
            })
            .FallbackTo(42);

        var voidIndex = -1;
        var recovered = false;
        var untyped = Shield.Timeout(TimeSpan.FromMinutes(1))
            .WhenContext(handling =>
            {
                voidIndex = handling.StrategyIndex;
                return handling.Exception is IOException;
            })
            .Fallback((_, _) =>
            {
                recovered = true;
                return default;
            });

        var result = await typed.ExecuteAsync(static _ => ValueTask.FromException<int>(new IOException()));
        await untyped.ExecuteAsync(static _ => ValueTask.FromException(new IOException()));

        await Assert.That(result).IsEqualTo(42);
        await Assert.That(typedIndex).IsEqualTo(1);
        await Assert.That(recovered).IsTrue();
        await Assert.That(voidIndex).IsEqualTo(1);
    }

    [Test]
    public async Task Void_Fallback_Recovers_A_Failure_That_Completes_Asynchronously()
    {
        var failing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Exception? handled = null;
        var shield = Shield.When<IOException>().Fallback((exception, _) =>
        {
            handled = exception;
            return default;
        });
        var failure = new IOException("asynchronous failure");

        var execution = shield.ExecuteAsync(async _ =>
        {
            await failing.Task;
            throw failure;
        }).AsTask();
        await Assert.That(execution.IsCompleted).IsFalse();

        failing.SetResult();
        await execution.WaitForTestAsync(TestHelpers.DefaultTimeout);

        await Assert.That(handled).IsSameReferenceAs(failure);
    }
}
