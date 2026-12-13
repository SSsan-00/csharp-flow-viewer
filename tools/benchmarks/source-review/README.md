# Source-review performance probe (#61)

Explicit, local Windows x64 / .NET 9 only. This project lays out real WPF/AvalonEdit offscreen, routes the unreviewed toolbar button events, and waits for analysis, selection and Dispatcher idle. Timed navigation uses the native list fallback. The probe redirects preferences, file/project state and WebView2 profile before constructing a window. The timing fixture uses dark theme, fixed call exclusions and synthetic sources.

```powershell
$fixtures = 'C:\Temp\cfv-review-fixtures'    # generated once, synthetic only
./tools/benchmarks/source-review/Run.ps1 -ViewerRoot C:\work\viewer-baseline -Fixtures $fixtures -Output C:\Temp\cfv-before -ColdSeries 20 -WarmSeries 20 -Clicks 100
./tools/benchmarks/source-review/Run.ps1 -ViewerRoot C:\work\viewer-candidate -Fixtures $fixtures -Output C:\Temp\cfv-after -ColdSeries 20 -WarmSeries 20 -Clicks 100
./tools/benchmarks/source-review/Compare.ps1 -Before C:\Temp\cfv-before -After C:\Temp\cfv-after
```

For a paired comparison use fresh output directories, a trusted clone, and only the synthetic fixture directory this tool created. The normal repository Release restore populates the NuGet cache. Use one compiled probe and separately build each clean committed product tree in Windows Release. A runner image may be paired as below when runtime dependencies are unchanged (otherwise record the difference and compare separate runners):

```powershell
$driver = Resolve-Path ./tools/benchmarks/source-review
$baseRoot = 'C:\work\viewer-baseline'
$candidateRoot = 'C:\work\viewer-candidate'
$probeBefore = 'C:\Temp\cfv-probe-A'
$probeAfter = 'C:\Temp\cfv-probe-B'    # both must be fresh
$fixture = 'C:\Temp\cfv-review-fixtures'

# Prepare one normal baseline probe, which also creates and restores the fixture.
& "$driver/Run.ps1" -ViewerRoot $baseRoot -Fixtures $fixture -Output $probeBefore -Cases small -Clicks 1
# Build candidate independently; use its own global.json/SDK.
Push-Location $candidateRoot
dotnet build src/Flow.Desktop -c Release
Pop-Location

Copy-Item -LiteralPath "$probeBefore/bin" -Destination $probeAfter -Recurse
$candidateBin = Join-Path $candidateRoot 'src/Flow.Desktop/bin/Release/net9.0-windows10.0.17763.0'
Get-ChildItem -LiteralPath $candidateBin -Filter '*.dll' | Where-Object {
    $_.Name -like 'Flow.*' -or $_.Name -eq 'csharp-flow-viewer.dll'
} | ForEach-Object { Copy-Item -LiteralPath $_.FullName -Destination $probeAfter -Force }

$paired = @{
    BaselineProbe = "$probeBefore/bin/SourceReviewBench.dll"
    CandidateProbe = "$probeAfter/SourceReviewBench.dll"
    BaselineSha = (git -C $baseRoot rev-parse HEAD)
    CandidateSha = (git -C $candidateRoot rev-parse HEAD)
    Fixtures = $fixture
    Output = 'C:\Temp\cfv-paired'
    Rounds = 20
    Warmup = 5
    Clicks = 100
}
& "$driver/Run-Paired.ps1" @paired
```

The paired script checks the probe byte hash, saves runtime/machine/assembly metadata, rotates cases and alternates A/B then B/A, and runs one process at a time. It writes one cold and one warm series per arm/case/round, as well as CPU sampled just before each arm and aggregate comparison after the last case. Do not run other heavy jobs in parallel. Neither script flushes OS caches. Cases can include `javascript-razor` (the same JS from a Razor navigation context) and `giant` in addition to the four defaults. The generator uses seed 61. The case manifest records physical LF line counts (large 5,000, small 150) and hashes; the small file is in the same project. The synthetic project's SDK and sources should be shared unmodified. Compile it separately with `dotnet build Synthetic.csproj -c Release` if needed; do not run it.

Pass `-Density seed -Clicks 1` **once on baseline** for the needed cases to generate synthetic per-diagram explicit mark roots (about 10%, 50%, 100% of diagram candidate occurrences; hashes and actual post-propagation coverage are separate). Then run both arms with the same `-Density sparse|dense|all|stale` and fixture directory. Stale adds one unmatched key to sparse; no state writes occur in timed runs. Candidate roots are obtained from the real reviewed graphs and their original storage keys. Zero-density is the default, and explicit roots do not separately benchmark gray mutation/import; presence of a mode in the tool is not evidence it has been run.

Raw JSON records one cold file open per child, with project load, source parse, source/list interactive, first observed source paint, completed coverage/paint, first jump **after** coverage, and warm jump list including outcome/offset/length/node/entry and Dispatcher idle. Every fourth/warm sequence includes edge no-target cases. Selection equality checks and nearest-rank p95/p99 are in Compare.ps1. Warm button timings include the probe's completion detection. The report separately gives the final warm in-product FlowTiming phase per result (productWarmFoundMs and productWarmMissingMs); its shorter interval is not interchangeable with end-to-end UI latency. The candidate-only snapshot phase distinguishes rebuilds from reuse; it is not, by itself, a count of each internal visit/UnionWith or graph-cache hits. “Cold” means a fresh process and empty product review/flow caches, not a flushed OS file cache. Allocation is process-wide synchronous/asynchronous inclusive, not thread-local. Peak working set/managed heap include the process and probe overhead, not an estimate of cache weight. Paint timing detects a nonempty source range set (when actually observed), not screen pixels. Full native WebView2/physical input, in-flight UI cancellation, settings/import transitions and restart restoration checks require separate tests and are not measured by this benchmark.

After building the candidate, run the deterministic WPF lifecycle checks (synthetic Razor, list fallback):

~~~powershell
dotnet run --project tools/benchmarks/source-review/SourceReviewBench.csproj -c Release -- smoke
~~~

The checks route the actual Previous/Next and Cancel buttons and use test barriers at the background task boundary. They verify the selected source and node, no wrapping, preserved F12 return history, paint/serialized restore, and late results on annotation, caret, file or settings generation changes. For failed-analysis recovery the probe injects one failed entry read and checks the production coverage/navigation behavior; it does not confuse a real failure with a completed analysis having partial notices.

With WebView2 available on the Windows desktop, run a separate native preview check. It shows a non-activating window offscreen, leaves the normal project restore/save state alone, and verifies the SVG and AvalonEdit selection after a real Next action. This is not a timing run:

~~~powershell
dotnet run --project tools/benchmarks/source-review/SourceReviewBench.csproj -c Release -- native-smoke
~~~

## Paired evidence and negative controls (#62 follow-up)

Use PowerShell 7. Both products in a new comparison must include #62 (a successful unchanged file has exactly one completed snapshot). The v2 probe checks the informational commit embedded in every loaded product DLL and records its SHA-256; the comparison also checks the independent per-arm manifest, probe hash, sample inventory, fixture hash, exact effective AvalonEdit spans (offset, length, dark background/foreground) and full navigation transcript. Old v1 rows cannot establish these properties and are deliberately rejected. Keep both arm directories and host.json, not just comparison.json. Each trial's SHA-256 is in the comparison.

Run the paired comparison **twice** with the same committed products, compiled probe, fixtures, seeds and machine settings. Use sparse/dense or stale roots so paint is nonempty.
1. Without `-Detailed`: primary elapsed-time comparison; extra EventSource detail and counters are off. Only the pre-existing completion events are required.
2. With `-Detailed` and a different fresh output directory: diagnostic replay. Cold aggregate visits must equal the entry count and no warm jump may revisit an entry for aggregate assembly. Indexed Razor/JS must record exactly one binary search per jump. C# declaration visits are a separate counter; its pruned search is **not** the Razor/JS binary-search algorithm. The old binary does not emit the extra events. Missing old counters are **unobserved**, not zero. The detailed run includes observer overhead; do not attribute its timing delta solely to product changes.

PowerShell example after the normal paired run:

~~~powershell
$paired.Output = 'C:\\Temp\\cfv-paired-detail'
& "$driver/Run-Paired.ps1" @paired -Detailed
& "$driver/Test-Comparison.ps1" -Before "$($paired.Output)/A" -After "$($paired.Output)/B" -Output 'C:\\Temp\\cfv-controls'
~~~

The controls mutate copies of a real nonempty paint transcript, identity and event evidence. They pass only when the unmodified pair passed and the comparator reports the intended diagnostic. This tests the comparator, not the analyzer.

`review-merge-positions` includes `review-sort-targets` when building the Razor/JS index; subtract the paired nested sort duration for exclusive time, do not add the two. `review-index-search` is binary lookup only; preparing the destination is separately timed. The flow cache counter excludes an already displayed diagram (no cache query). Range resolution and redraw **requests** do not measure painted pixels. The native smoke separately emits click-to-rendered-ack and click-to-selected-SVG observations (35 ms polling); the held-aggregate cancellation smoke prints button-to-WPF-idle latency. Neither belongs in the list-fallback percentiles. Per-script timing distributions are empirical, not guarantees; in samples with n<100 the nearest-rank p99 is necessarily the maximum.

For every cold/recorded warm action, the probe separately checks the destination (entry ID, node ID, offset, length, kind and label) or absence against an untimed exhaustive traversal of per-entry review sites. This is independent of the file snapshot/search; it does not independently parse C# or Razor. Memory/allocation measurements are sampled before the oracle. Effective mark/gray colors are read from the actual colorizer spans and palette, not sampled pixels.

The launch scripts opt out of both .NET CLI and MSBuild telemetry before starting a process; new fixture directories have no NuGet feed. The optional EventSource listener is in-process and writes to the local sample only. These opt-outs are not a network firewall; for strict offline verification run with outbound traffic denied, using preinstalled SDK, browser, synthetic assets and the local package cache.

Each trial records Windows system CPU utilization from two local GetSystemTimes readings bracketing the measured work, alongside GC mode/collection counts and process CPU time. Optional CIM host metadata can be null on restricted desktops; no administrative elevation is required to obtain the trial CPU reading.

## Annotation recovery cost (#67)

The [historical annotation migration harness](https://github.com/SSsan-00/csharp-flow-viewer/tree/98c6f3f73179b69f8e3a0de9ad362a8d47a9412c/tools/benchmarks/annotation-migration) documents the v1 experiments. Current builds do not read v1. To measure current restoration cost on the same 150/5,000-line inputs, use the following probe. Build one probe per product in a fresh output directory, or use a common probe with the corresponding product assemblies as described above.

```powershell
dotnet build tools/benchmarks/source-review/SourceReviewBench.csproj -c Release -o C:\Temp\cfv67-probe
dotnet C:\Temp\cfv67-probe\SourceReviewBench.dll generate-restore C:\Temp\cfv67-input
dotnet restore C:\Temp\cfv67-input\Synthetic.csproj
$probe = 'C:\Temp\cfv67-probe\SourceReviewBench.dll'
./tools/benchmarks/source-review/Run-RestoreCost.ps1 -Probe $probe -Fixtures C:\Temp\cfv67-input -Output C:\Temp\cfv67-normal
./tools/benchmarks/source-review/Run-RestoreCost.ps1 -Probe $probe -Fixtures C:\Temp\cfv67-input -Output C:\Temp\cfv67-detail -Detailed
```

`generate-restore` creates a regular Razor view for the positive recovery measurement. It changes the first line of the original 5,000-line Razor input and preserves the rest of the file, including the embedded and external scripts. The C#, JavaScript and small input hashes are identical in both fixture sets. With ordinary `generate`, the page has an `@page` directive and lacks a resolvable `@model`. Its selected function has 13 nodes and 16 edges, but its incomplete file-level context holds the saved mark on reopening. Run the original workload in a fresh directory and isolated profile. Each `reopen-held` checks the zero confirmed counts and the retained original record through closing the window. [Measured Razor input evidence](../annotation-migration/observed/razor-cost-inputs.json)

```powershell
$partial = 'C:\Temp\cfv67-partial-input'
$state = 'C:\Temp\cfv67-partial-state'
dotnet $probe generate $partial
dotnet restore "$partial\Synthetic.csproj"
dotnet $probe restore-cost $partial razor $state save
dotnet $probe restore-cost $partial razor $state reopen-held
dotnet $probe restore-cost $partial razor $state reopen-held
```

Each case saves a mark at a fixed source slice and reopens the same file in a new process. The reports include file-open through coverage, mark through paint, six real toolbar clicks, source destinations, process allocations, live managed bytes after GC and per-file storage sizes. Detailed runs additionally record fingerprint calculations, anchor matching and historical replay separately before and during warm navigation. The graph verification, browser and lifetime runs use separate commands.

The probe waits for the file's current review task to finish successfully before recording coverage or starting the six clicks. For the historical v1 run, use a matching historical checkout and pass `-KeepSavedProfiles` to the baseline run. This preserves the baseline profile immediately after save. Reopen a copy with the candidate probe in a fresh process for each language.

```powershell
$env:CFV_REVIEW_DETAIL = '1'
foreach ($kind in 'csharp','razor','javascript') {
    $seed = Join-Path 'C:\Temp\cfv67-base-normal\saved-profiles' $kind
    $copy = "C:\Temp\cfv67-v1-$kind"
    Copy-Item -LiteralPath $seed -Destination $copy -Recurse
    dotnet $probe restore-cost C:\Temp\cfv67-input $kind $copy reopen
}
```

The supplemental normal-mode comparison reopens the small and 5,000-line profiles in alternating product order. To reproduce it, keep initial save profiles with `-KeepSavedProfiles` for both products. Use the same fixture directory and byte-identical harness assembly with the respective product dependencies. Each result records its source witness, coverage labels, six click destinations, timing and memory values.

```powershell
$env:CFV_REVIEW_DETAIL = '0'
$probes = @{ base = $baseProbe; final = $finalProbe }
$saved = @{ base = 'C:\Temp\cfv67-base-normal\saved-profiles'; final = 'C:\Temp\cfv67-final-detail\saved-profiles' }
$cases = @('small', 'csharp', 'razor', 'javascript')
for ($i = 0; $i -lt $cases.Count; $i++) {
    $kind = $cases[$i]
    $arms = if ($i % 2 -eq 0) { 'base', 'final' } else { 'final', 'base' }
    foreach ($arm in $arms) {
        $copy = "C:\Temp\cfv67-paired-$arm-$kind"
        if (Test-Path -LiteralPath $copy) { throw "Choose a fresh comparison directory." }
        Copy-Item -LiteralPath (Join-Path $saved[$arm] $kind) -Destination $copy -Recurse
        dotnet $probes[$arm] restore-cost C:\Temp\cfv67-input $kind $copy reopen
    }
}
```

## Paired restore, mark and clear comparison

Use isolated clean Git checkouts on Windows with the pinned SDK, separate build
outputs, the same synthetic fixtures, and no concurrent heavy work. Run the
commands from the candidate checkout with PowerShell 7. Replace the baseline
directory with a checkout of the pre-change Git revision. The output and
fixture locations must be new.

```powershell
$root = (Get-Location).Path
$base = 'C:\work\viewer-baseline'
$before = 'C:\Temp\cfv-restore-baseline'
$after = 'C:\Temp\cfv-restore-candidate'
$fixtures = 'C:\Temp\cfv-restore-fixture'
$driver = 'tools/benchmarks/source-review'
$probe = "$driver/SourceReviewBench.csproj"
dotnet build $probe -c Release "-p:ViewerRoot=$base" -o $before
if ($LASTEXITCODE) { throw 'Baseline build failed' }
dotnet build $probe -t:Rebuild -c Release "-p:ViewerRoot=$root" -o $after
if ($LASTEXITCODE) { throw 'Candidate build failed' }
dotnet "$after/SourceReviewBench.dll" generate-restore $fixtures
if ($LASTEXITCODE) { throw 'Fixture generation failed' }
dotnet restore "$fixtures/Synthetic.csproj"
if ($LASTEXITCODE) { throw 'Fixture restore failed' }
& "$driver/Run-RestoreCostPaired.ps1" -BaselineProbe "$before/SourceReviewBench.dll" -CandidateProbe "$after/SourceReviewBench.dll" -BaselineSha (git -C $base rev-parse HEAD) -CandidateSha (git rev-parse HEAD) -Fixtures $fixtures -Output 'C:\Temp\cfv-restore-paired' -Rounds 20
```

This compares ordinary annotation restoration, not partial-page restoration.
A round builds no software; it rotates the four fixture cases and starts fresh
save/reopen processes in alternating AB/BA order. The script checks the embedded
commit and equivalent source witness, coverage and navigation. Save the raw
samples and environment alongside the summary. Collection of detailed timing
events is enabled for both arms; elapsed times include its overhead. The
observed managed heap and JSON bytes are not estimates of the retained index
or the bytes attributable exclusively to proof records.
