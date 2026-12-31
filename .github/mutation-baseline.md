# Mutation baseline

Core strategy mutation testing uses [Mutato](https://mutato.dev). It mutates `src/Kevlar/Strategies/**/*.cs` and scores each mutant against the Release build of `tests/Kevlar.Tests`. The configuration and thresholds live in `.mutato/config.json`, and `.github/workflows/mutation.yml` runs it every Monday and on demand.

## Current baseline

The baseline was measured on 10 December 2026 with `dotnet-mutato` 0.9.3. The run used `--no-reuse --no-history`, as the scheduled workflow does, with all 1,959 unit tests. It scored 1,634 core-strategy mutants: 1,366 were killed (9 of them by timeout), 228 survived, and 40 had no coverage, producing an 83.6% score. Mutato counts mutants with no covering test as survived, as Stryker.NET did.

Mutato currently builds the test project for its newest target framework, `net11.0`, so the score measures the `net11.0` build. `target-framework` cannot choose the test project's framework yet ([StuDevLabs/mutato#931](https://github.com/StuDevLabs/mutato/issues/931)), so the config leaves it unset.

`break` is 75%, about eight points below the baseline. That margin covers timing variance on the 4-core CI runner and still fails on a material regression. `high` is 80%. Raise `break` as tests improve: when several consecutive scheduled runs score at least five points above it, raise it to about three points below the lowest of them.

## Migration from Stryker.NET

Until December 2026 the repository used Stryker.NET. Its last scheduled run before the migration ([run 41637474499](https://github.com/thomhurst/Kevlar/actions/runs/41637474499), `dotnet-stryker` 5.0.0) scored 69.51% over 2,191 mutants, with a 65% `break` threshold and about an hour of runtime. On the same sources and tests, Mutato's first run scored 70.9% over 1,634 mutants in under four minutes. The mutant counts differ because the tools use different operator sets: for example, Mutato does not mutate `ConfigureAwait` arguments, and it produces no compile-error mutants.

That first Mutato run reported 373 survivors and 103 mutants with no coverage. The survivors were triaged by strategy. The triage found no defects in the strategies. It added tests for the behavior-relevant gaps, which raised the score to 83.6%. These tests are in the `*MutationGapTests.cs` files and in the existing strategy, metrics and description test classes.

Mutato does not read `// Stryker disable` comments. The comments on `ConfigureAwait` calls were removed, because Mutato does not mutate those calls. The comments on route-selection conditions (`IsCompletedSuccessfully` fast paths) now say that a mutant forcing the condition is equivalent. Those mutants are listed in the report as survivors and are not suppressed.

## Remaining survivors

The HTML and JSON reports in the `mutation-report` workflow artifact list every survivor. The remaining survivors fall into these audited groups:

- **Equivalent mutants.** These change the code without changing what it does, so no test can kill them:
  - Fast-path and route-selection conditions whose branches produce the same outcome.
  - Lock-free circuit-breaker checks that fall back to the locked path.
  - Pool returns and pruning.
  - Guards that a later check repeats.
  - Completion values that are never read.
- **Message text.** Validation and guidance strings that have no exact-text contract.
- **Timing and races.** Mutants that change behavior only under a specific thread interleaving or on the real clock, which a deterministic test cannot force. For example, the `RateLimitStrategy` burst-tolerance arithmetic in `TryAcquireWithQueue` is killed only when concurrent callers interleave in a particular order.
- **Unreachable defensive code.** For example, the circuit breaker's drain-failure cleanup: `PublishObservers` catches every observer exception, so nothing escapes the drain loop.
- **Known gaps.** Interleaving-only stale-reservation guards in `CircuitBreakerCore`, deadline inheritance for hedging with `RespectDeadline`, and a few unreachable callback type guards.

A new behavior-sensitive survivor must be killed or added to these groups with its reason. Do not exclude code with `[ExcludeFromCodeCoverage]` only to raise the score.
