# Testing convention and coverage targets (API)

This file is the rule for tests in this repository. The client repository
(`../CreativeCookies.VideoHosting.ClientApp/docs/testing.md`) has the same core text, adapted to its stack.

## The convention

**Every function has at least one positive, one negative and two edge-case tests.**

| class | definition |
|---|---|
| **Positive** | Valid input and state; asserts the successful result or effect. |
| **Negative** | Invalid input, missing permission or forbidden state; asserts the rejection. |
| **Edge** | A boundary of the valid range or an unusual but legal input (empty, null where allowed, zero, one, maximum length, exact time boundary, duplicates, Unicode, ordering ties, concurrency). |

Counting rules:
- Invalid input replaced by a default: **Edge** when the test asserts the default, **Negative** when it asserts a rejection.
- Each data row of a parameterized test counts on its own (each `[InlineData]` row, each `MemberData` item).
- A test counts toward the function its act step calls directly. An endpoint test (`WebApplicationFactory`) counts
  toward the controller action it calls.

## What counts as a function

The unit of audit, as the 2026-12-22 status audit used it:
- every public or internal C# method, controller action and logic-bearing constructor;
- every Node module export under `provisioning/` and `deploy/` (functions), and one unit per shell script or
  export-less script module.

Not units: properties, indexers, Razor views (`.cshtml`), protected members.

Excluded categories (counted, never listed as functions):

| category | example |
|---|---|
| EF migration or snapshot | `Migrations/*`, `AppDbContextModelSnapshot` |
| assign-only constructor | a constructor that only stores its arguments |
| auto-property | `public string Name { get; set; }` |
| computed property | `public bool IsFree => Price == 0;` |
| constant | `const`, `static readonly` values |
| data type without logic | a DTO or record with no methods |
| startup wiring | DI registration and host bootstrap code |
| test helper | code that exists only to support tests |
| type declaration | interfaces, enums, delegates |

A function in an excluded category that gains logic (a branch, a calculation, a call that can fail) stops being
excluded and falls under the convention.

## Targets

| target | value | how it is measured |
|---|---|---|
| **T1** line coverage | **at least 95 %** | Line coverage of the unit suite (`MyHub.VideoHosting.Tests`) and the integration suite (`MyHub.VideoHosting.IntegrationTests`) merged, with `coverage.runsettings`, computed by `scripts/coverage-gate.mjs` (a line counts as covered when either suite executed it). The PR checks print it in the "Coverage gate" job summary. |
| **T2** convention | **at least 95 % of audited functions** | Audited functions that meet the convention divided by all audited functions, both repositories together, from a re-run of the function-by-function audit (status report, section 2.4). Baseline 2026-12-22: 109 of 1,410 (7.7 %). |

## Coverage exclusions

Excluded from coverage, and nothing else (`coverage.runsettings`):
- database migrations and the model snapshot: `[*]*.Migrations.*`, `[*]*AppDbContextModelSnapshot`, `**/Migrations/**/*.cs`;
- generated code: Razor-generated view classes (`[*]AspNetCoreGeneratedDocument.*`), `**/*.Designer.cs`, sources
  under `obj/`, anything marked `[GeneratedCode]` or `[ExcludeFromCodeCoverage]`, and compiler-generated
  auto-property accessors (`SkipAutoProps`).

Everything else counts, `DTOs` and `Program` included. Test projects are not measured.
`[ExcludeFromCodeCoverage]` is not used in production code today; do not add it to get round the gate.

## The gate

- `test-coverage-thresholds.json` holds `line.minimum` (the baseline, rounded down to a whole percent) and
  `line.target` (95).
- The PR checks (`.github/workflows/pr-build.yml`, also run on every push to `dev`) collect coverage in the unit and
  integration jobs; the "Coverage gate" job runs the gate script's own tests, merges both reports and fails when the
  merged line coverage is below `line.minimum`.
- **The threshold is raised after each backfill batch, to the new measured value rounded down, and is never
  lowered.** The gate prints "the minimum can be raised to N" when it can.
- Baseline 2026-12-23: merged 86.10 % lines (9,861 / 11,453), 76.5 % branches. Minimum since 2026-12-26: 87 (measured 88.24 %).

Branch figures for merged runs are a lower bound: for each line the higher covered-branch count of the two suites is
taken, since the reports do not say which branches each suite covered.

## Commands

```
# unit + integration with coverage, then the gate (integration needs Docker)
dotnet build MyHub.VideoHosting.sln -c Release
dotnet test MyHub.VideoHosting.Tests -c Release --no-build --settings coverage.runsettings --collect:"XPlat Code Coverage" --results-directory CoverageResults/unit --blame-hang --blame-hang-timeout 5m
dotnet test MyHub.VideoHosting.IntegrationTests -c Release --no-build --settings coverage.runsettings --collect:"XPlat Code Coverage" --results-directory CoverageResults/integration --blame-hang --blame-hang-timeout 5m
node scripts/coverage-gate.mjs $(find CoverageResults -name coverage.cobertura.xml)
node --test scripts/tests/coverage-gate.test.mjs     # the gate's own tests
```

`CoverageResults/` is git-ignored. Delete it before a new measurement, or the gate merges old reports in.

## Rules for writing tests

a. Every test asserts an observable result or effect. No test without an assertion.
b. Do not assert only that a mock was called, unless that call is the behaviour under test.
c. Never encode a suspected bug. If the code's behaviour looks wrong, write the test for the correct behaviour, mark
   it skipped with a one-line reason (`[Fact(Skip = "...")]`, `test.skip`), and list it in the run report. Do not
   change production code to make it pass.
d. New or changed functions ship with tests that meet the convention in the same change.

History: `docs/TEST-COVERAGE-BASELINE.md` is the July 2026 measurement with a different denominator (DTOs and
`Program` excluded); this file supersedes it for the rule and the gate.
