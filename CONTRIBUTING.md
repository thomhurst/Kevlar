# Contributing to Kevlar

Thanks for helping improve Kevlar. By participating, you agree to follow the
[Code of Conduct](CODE_OF_CONDUCT.md).

## Before opening a change

- Search existing issues and pull requests.
- Use a bug report for incorrect behavior, a feature request for a new contract, and a question
  for usage help.
- Report security vulnerabilities through GitHub's
  [private security advisory form](https://github.com/thomhurst/Kevlar/security/advisories/new)
  instead of opening a public issue.
- Keep one behavior change per pull request. Link the issue it resolves.

## Local setup

Install the .NET 11 SDK and the .NET 10 runtime. Documentation changes also need Node.js 24 and npm.

```powershell
git clone https://github.com/thomhurst/Kevlar.git
cd Kevlar
dotnet build Kevlar.slnx -c Release
```

The build treats warnings as errors. Match the existing C# style: four-space indentation,
file-scoped namespaces, braces on new lines, nullable annotations, and one primary type per file.
Document public APIs with XML comments and update the matching `PublicAPI.Unshipped.txt` file.

## Tests

Tests use TUnit. Put focused behavior tests in `Kevlar.Tests`, cross-component scenarios in
`Kevlar.IntegrationTests`, and analyzer cases in `Kevlar.Analyzers.Tests`. Bug fixes need a
regression test that fails without the fix.

```powershell
dotnet build Kevlar.slnx -c Release
dotnet run --project tests/Kevlar.Tests -c Release -f net10.0 --no-build -- --timeout 5m
dotnet run --project tests/Kevlar.IntegrationTests -c Release --no-build -- --timeout 5m
dotnet run --project tests/Kevlar.Analyzers.Tests -c Release --no-build -- --timeout 5m
```

Run other project-specific suites when their package changes. CI builds on Windows and Linux,
enforces discovered-test floors, runs deterministic model and stress checks for core changes, and
publishes coverage artifacts. See `.github/workflows/ci.yml` for the authoritative matrix.

### Coverage and mutation gates

The Linux coverage job merges the repository test suites into Cobertura XML and an HTML report. It
excludes tests, benchmarks, generated code, and code marked with
`ExcludeFromCodeCoverageAttribute`, then enforces the checked-in line and branch baselines. Download
the `coverage-report` workflow artifact to inspect either format. To reproduce the final check from
already-collected Cobertura files:

```powershell
dotnet tool restore
dotnet reportgenerator '-reports:artifacts/coverage/raw/*.cobertura.xml' '-targetdir:artifacts/coverage/report' '-reporttypes:Cobertura;Html'
./.github/scripts/Assert-Coverage.ps1 -Report artifacts/coverage/report/Cobertura.xml -MinimumLinePercent 94 -MinimumBranchPercent 89
```

Core strategy mutation testing runs [Mutato](https://mutato.dev) on its scheduled workflow and on
demand. The Mutato configuration, report threshold, and break threshold live in
`.mutato/config.json`; the audited baseline and surviving mutations are documented in
`.github/mutation-baseline.md`. Reports are written to `.mutato/reports/`.

```powershell
dotnet tool restore
dotnet mutato
```

To check only the strategy code changed on your branch, run `dotnet mutato --since origin/main`.
A detached run (`dotnet mutato run --detach --all`) can be followed with `dotnet mutato status`;
`dotnet mutato survivors` then lists its survivors with stable handles, and after adding tests
`dotnet mutato recheck <handles>` re-scores just those mutants.

## Performance changes

Keep hot paths allocation-conscious. For a performance-sensitive change, add or update a
BenchmarkDotNet benchmark under `benchmarks/Kevlar.Benchmarks` and include before/after results:

```powershell
dotnet run -c Release --project benchmarks/Kevlar.Benchmarks -- --filter *RelevantBenchmark*
```

Explain the workload, runtime, operating system, CPU, and whether results are means, ratios, or
allocations.

## Documentation

User documentation lives under `docs/docs`; navigation is explicit in `docs/sidebars.ts`. Every C#
fence in README and the documentation is compiled. Use `doc-test-run` for safe behavioral samples
and `doc-test-diagnostic` for examples that must produce an exact analyzer diagnostic.

```powershell
Push-Location docs
npm ci
Pop-Location
dotnet tool restore
./scripts/Build-ApiDocs.ps1
Push-Location docs
npm run build
npx playwright install chromium
npm run test:e2e
Pop-Location
```

API metadata and HTML are generated from the current Release assemblies and are not committed.
Run `Build-ApiDocs.ps1 -SkipBuild` to reuse an existing Release build. CI and the docs deployment
build the API reference before building the documentation site; Playwright checks the rendered pages.

Package-consuming snippet checks require locally packed packages and a unique version:

```powershell
dotnet pack Kevlar.slnx -c Release -p:Version=0.0.0-local
./scripts/Verify-DocSnippets.ps1 -PackagesPath artifacts/package/release -Version 0.0.0-local
```

Complete snippets need no directive. Declaration-only and mixed examples use
`doc-test-declaration`, `doc-test-tail-declaration`, or `doc-test-strategy-member`. An intentionally
diagnostic example uses `doc-test-diagnostic: ID` or `doc-test-diagnostic: ID*count`. Incomplete
examples and warning suppressions are forbidden.

## Package and publish compatibility

`Verify-Packages.ps1` validates package layout, symbols, deterministic output, SourceLink, clean
consumers, analyzers, trimming, single-file publishing, and NativeAOT. Build and pack first:

```powershell
dotnet build Kevlar.slnx -c Release
dotnet pack Kevlar.slnx -c Release --no-build
./scripts/Verify-Packages.ps1 -PackagesPath artifacts/package/release -Version 0.0.0-local
```

NativeAOT validation runs on Linux. Install its prerequisites before reproducing that part locally:

```bash
sudo apt-get update
sudo apt-get install --yes clang zlib1g-dev
```

`Verify-PublishCompatibility.ps1` is normally invoked by `Verify-Packages.ps1`; run the wrapper so
package layout, dependencies, and consumers are checked together.

## Pull requests

A pull request should:

- explain behavior and motivation;
- link the issue it closes;
- list exact validation commands;
- include benchmark results for hot-path changes;
- include screenshots for visible site changes; and
- keep Linux and Windows CI green.

Maintainers may ask for a smaller scope or additional compatibility coverage. Contributions are
licensed under the repository's [MIT License](LICENSE).

## Releasing

Maintainers release by publishing a draft GitHub release. `release-draft.yml` keeps one draft for
`main`, refreshed on every push: by default its tag is one patch above the latest release
(GitVersion), it targets the newest commit, and its notes are generated from the pull requests
merged since the latest release, grouped by `.github/release.yml`. Commit messages do not choose
the version, so `+semver:` has no effect.

Change the draft's tag to override the version (for example `v1.6.0` or `v2.0.0`; a prerelease
such as `v2.0.0-beta.1` also works); later pushes keep a higher version you set. Set it back to the
suggestion (or lower) to return to the default. To release, adjust the notes and publish the draft.
Publishing creates the tag on the draft's commit and runs `ci.yml` on it. That run fails unless the
tag is a version and the commit is on `main`. It runs every CI gate with the tag's version, then
pushes the packages to NuGet from the `nuget` environment and attaches them to the release. To
retry a failed publish, re-run the workflow run: packages already on NuGet with the same payload are
skipped. A push to `main` regenerates the draft's notes, so other edits to them are lost if `main`
moves before it is published.

Release notes are grouped by pull request label: label a pull request `breaking` to list it under
Breaking Changes, or `ignore-for-release` to leave it out. Dependency pull requests (Renovate adds
`dependencies`) are grouped under Dependencies automatically, whatever update-size label they carry.

The draft's notes end with a hidden `<!-- kevlar-release-draft -->` comment that marks it as the
automation's draft. Keep it when editing the notes: without it, the next push to `main` creates a
second draft. Publishing removes it from the release.
