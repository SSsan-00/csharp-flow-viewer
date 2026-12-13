# Reproduce annotation migration on Windows

> **Historical vs. current verification.** The v1 recipes below document the
> revisions linked in their results; use the matching historical checkout and
> probe for those recipes. Current `main` only imports v2 exports, so do not use
> it as the candidate in a v1 restoration recipe. For current checks, see
> [search restoration](#search-restoration-in-two-windows-processes),
> [durable Razor annotations](#durable-razor-annotations-windows-net-9),
> and the [CI workflow](../../../.github/workflows/build-test.yml).

The [R01–R17 verification matrix](coverage.md) links the observed evidence for each acceptance condition, the product mutation controls and the separate UI and analysis regressions.

The synthetic project contains six independently opened files. Each `Review` calls `audit()`; the changed C#, embedded Razor script and standalone JavaScript cases also contain `return false;`. The three controls contain only the call. The C# call retains its generated ID after simplification, while in the two script cases the new call reuses the removed return's ID.

Run these commands from a clean checkout with the .NET 9 SDK and the project packages restored.

```powershell
git worktree add --detach ..\migration-pre63 77b1f2ce0b9e029be89a2720210f4ad8375569eb
git worktree add --detach ..\migration-baseline aec50ec24df0163ef72d25ba46c301a728853f29
.\tools\benchmarks\annotation-migration\Run.ps1 -Pre63 ..\migration-pre63 -Baseline ..\migration-baseline -Work ..\migration-run -Candidate .
.\tools\benchmarks\annotation-migration\Compare.ps1 -Report ..\migration-run\old-save\observed.json -Commit 77b1f2ce0b9e029be89a2720210f4ad8375569eb -TestComparator
```

Use a fresh work directory. Each stage launches a new WPF process with four process-local application paths redirected before window construction and a dedicated WebView2 user-data directory. The original production assemblies run their project, file and method selection handlers, change the explicit annotations, serialize states and read them on later launches. The fixture's project and sources stay at identical absolute paths across those launches. Pre-existing project history, preferences and source files are outside this run.

`old-save` writes the original v1 byte streams and captures contemporaneous proof against those bytes from the old process. It records the immutable Roslyn compilation, actual script texts or Razor context through their versioned digests. The sidecar binds the input and JSON hashes. Its historical provenance comes from the capture that supplied it. The selected fixtures use the Release/net9.0 configuration, empty tracking exclusions, and no inherited Razor imports. The other old and baseline stages never invoke candidate migration. Omit `-Candidate` for the historical reproduction alone.

`expected.csv` fixes the source hashes, UTF-16 call positions, explicit root roles and old/new IDs independently of the candidate matcher. `observed/old-save` and `observed/baseline-save` contain WPF-produced JSON bytes, Mermaid text and keys, complete node ranges/edges and product assembly hashes. `observed/reopen.json` records the original reopen results. The six proof files in the checked-in old capture refer to that original absolute project scope. Reproduce fresh proofs by running the historical capture alongside the same synthetic project path used by the candidate.

A second capture in a fresh work directory reproduced all six original v1 JSON files byte for byte. Each new proof had the same diagram, input and owner digests and a different context digest for the new absolute project path. In that directory the baseline restored all three controls and left all three changed diagrams unmarked. Product `98fed4c` restored all six audit calls directly from `old-save/v1` and its six new sidecars.

The candidate stages check the current graph, explicit mark and gray roots, selection, viewport and independent caret after background review publication. `candidate-exact` uses the post-simplification baseline saves. `candidate-bare` uses the old saves alone and `candidate-proof` also supplies the original proofs. `candidate-manual` selects the unique call in the actual modal confirmation dialog, checks the displayed IDs, source range and text, and records the user's choice with the dialog button. The five `-TestComparator` corruptions affect copies of recorded observations only. They measure the comparator separately from product mutations.

`old-hidden-save` selects the removed return in the three changed files while preserving the independent audit mark. `candidate-hidden` verifies that the mark restores and the missing selection and old viewport do not.

`SourceScroll.ps1` creates a separate 300-line padding fixture and shows the real offscreen AvalonEdit control. It saves a caret at line 155, column 16 and a vertical scroll offset of 312 device-independent pixels, then checks both positions after a diagram-key mismatch in the baseline and candidate.

The [candidate reopen observations](observed/final-reopen.json) record the published and committed outcomes, fixed-backup and v2 hashes, graph key, current IDs, viewport and editor position for each file. The manual cases also include the receipt read back from the v2 file after confirmation.

The collision run uses a separate synthetic project. After the historical save and proof capture, the script changes one assigned numeric literal of the same length in each file. Reopening with the historical renderer verifies the same old Mermaid, key, selection and source range despite differing source hashes. It passes the edited inputs and the original proof to the candidate and checks the decision through WPF. All writes target the newly created work directory.

The [context mutation observations](observed/context-mutations.json) and [lifetime harness](../source-review-lifetime/README.md) record separate checks of parser inputs and retained objects. The [storage checks](controls/storage.md) include explicit clearing, repeated imports and reopening the committed v2 state in another process.

`ReceiptRebinding.ps1` checks an already consumed exact v1 record across three WPF processes. A same-key input change keeps the mark pending in the second scope. Returning to the original input recovers its mark. With `-OldProbe`, a fourth process runs pre-63 against a copy of the committed v2 state and fixed originals. It clears the mark through the original UI handler, verifies the v1 file was rewritten, and compares the SHA-256 of every v2 and archive file after that write and after shutdown. `Run.ps1` supplies both binaries.

The [four-process observations](observed/receipt-rebinding.json) include the saved byte hashes, committed dispositions and old/new product assembly hashes. The [old-key negative control](controls/legacy-proof.json) records the before, mutant and restored builds and the assertion that rejected the mutant. The separate [Razor/Edge oracle results](observed/render-oracle.json) cover the actual rendered scripts and parser semantics on the pinned candidate.

### Native restoration and concurrent user actions

After `Run.ps1`, use the same generated inputs and the corresponding committed product. Each stage requires a fresh output directory. The native stages inspect data-flow-id, computed SVG colors, transforms, selected-node center or fitted bounds, both WPF counts and the independent editor position.

```powershell
$run = (Resolve-Path ..\migration-run).Path
$sha = git rev-parse HEAD
$probe = Join-Path $run 'bin-candidate/MigrationProbe.dll'
foreach ($mode in 'proof','bare','hidden') {
    $seed = if ($mode -eq 'hidden') { 'old-hidden-save' } else { 'old-save' }
    dotnet $probe "candidate-native-$mode" "$run/inputs" "$run/native-$mode" "$run/$seed/v1" $sha
    if ($LASTEXITCODE) { throw "native-$mode failed" }
}
foreach ($action in 'import','mark','gray','clear','clear-all','caret','selection','switch','reload','settings','cancel','close') {
    dotnet $probe "candidate-race-$action" "$run/inputs" "$run/race-$action" "$run/old-save/v1" $sha
    if ($LASTEXITCODE) { throw "race-$action failed" }
}
.\tools\benchmarks\annotation-migration\controls\Test-DesktopMutations.ps1 -Revision $sha -Inputs "$run/inputs" -ProvedSeeds "$run/old-save/v1" -Output "$run/desktop-mutants"
```

The race stages suspend the real background producer after matching. They execute the requested UI action on the dispatcher and release the producer through the barrier. The desktop mutation script builds a detached product for each mutation and checks the specific failure in between two successful runs of the same fixture.

### First use of an exact legacy key with historical proof

Use `FirstUseProof.ps1` with the probes built by `Run.ps1`. Keep the experiment directory fixed across capture and replay. Each replay opens four separate WPF profiles. All four receive the same original v1 bytes. The control opens the original input and proof. The bare case opens changed input without a proof. The remaining cases independently change a hidden same-length source constant or substitute the owner digest from another captured method in the proof.

```powershell
$test = '.\tools\benchmarks\annotation-migration\FirstUseProof.ps1'
$work = Join-Path (Resolve-Path ..).Path 'first-use-proof'
& $test -Capture -Work $work -Probe "$run/bin-pre63/MigrationProbe.dll" -Commit '77b1f2ce0b9e029be89a2720210f4ad8375569eb'
& $test -Work $work -Probe "$run/bin-candidate/MigrationProbe.dll" -Commit $sha
```

The comparison asserts the WPF annotation, selected node, viewport and both committed receipts. To reproduce the historical failure, build the same probe against product `9fe094229ec1b19907c8414ec9a21c48c4e25e94` and pass `-ExpectKnownFailure` to replay. That switch requires both contradictory proofs to restore all three states incorrectly while the two positive controls succeed. The final product passed all four cases. The [fresh-profile runs](observed/first-use-proof/) include the authentic old file and proof. The [restart and rollback run](observed/receipt-rebinding-98fed4c.json) checks a previously consumed receipt separately.

### Previously bound mark and an independent gray import

Run the following from the harness checkout. The published product commit `ab0fde19b1a1ecdca8a134831f5a2df5e300ea14` and the tested product `67c2e0eabfd57428ea9729312e34470a905840ab` have the same full Git tree, `778d18cdfe8a0807cde69c10e369475df6189d88`. To reproduce the original assembly version, use the bundled tested commit and the pre-63 and baseline worktrees from the initial setup. Use a fresh output directory.

```powershell
$bundle = (Resolve-Path '.\tools\benchmarks\annotation-migration\observed\bound-conflict\tested-product.bundle').Path
git bundle verify $bundle
if ($LASTEXITCODE) { throw 'Historical prerequisite unavailable' }
git fetch --no-tags $bundle HEAD
$sha = git rev-parse FETCH_HEAD
if ($sha -ne '67c2e0eabfd57428ea9729312e34470a905840ab') { throw 'Unexpected product commit' }
git worktree add --detach ..\migration-tested $sha
if ($LASTEXITCODE) { throw 'Unable to prepare historical product' }
$run = Join-Path (Resolve-Path ..).Path 'bound-migration-run'
.\tools\benchmarks\annotation-migration\Run.ps1 -Pre63 ..\migration-pre63 -Baseline ..\migration-baseline -Work $run -Candidate ..\migration-tested
```

Keep one writer to the synthetic project from capture through replay. The historical proof includes its absolute path.

```powershell
$test = '.\tools\benchmarks\annotation-migration\BoundConflict.ps1'
$boundWork = Join-Path (Resolve-Path ..).Path 'bound-conflict-run'
& $test -Capture -Work $boundWork -Probe "$run/bin-pre63/MigrationProbe.dll" -Commit '77b1f2ce0b9e029be89a2720210f4ad8375569eb'
& $test -Work $boundWork -Probe "$run/bin-candidate/MigrationProbe.dll" -Commit $sha
```

The pre-63 WPF annotation handler writes a bare file-state mark in A and a separate file-state gray in B. The probe supplies B's export path after the native picker boundary and serializes the old product's private export DTO with its original indented JSON options. It captures a witness on B from the actual historical analysis. Only a same-length constant outside the displayed method changes between A and B.

Reopening the candidate in B checks that A's bound mark becomes `InputMismatch` and B's verified gray still applies at the shared ID. A repeated import checks the represented gray target. Two subsequent imports check the user's explicit mark and clear. A third source graph lets both original records be archived through the actual import path before either can apply. When B reopens, the opposite eligible roots conflict in both ingestion orders. The probe records the two receipts, durable target, root IDs, AvalonEdit background, per-diagram and file counters, and journal digest for each decision.

To reproduce the faulty product, build the same probe against `699abdd9669617cc0e5196a20fbf818c384fdac5` and run the replay command using that pin and `-ExpectKnownFailure`. The option requires A's mismatch and the specific erroneous conflict on B. See the [failing publication](observed/bound-conflict/699abdd.json) and [corrected publication](observed/bound-conflict/67c2e0e.json).

### Cross-method clear and renamed import

After `Run.ps1`, run these three processes from the same checkout. Keep the absolute path of the synthetic project fixed. Each output directory must be fresh.

```powershell
$run = (Resolve-Path ..\migration-run).Path
$inputDirectory = Join-Path $run 'cross-input'
Copy-Item -LiteralPath .\tools\benchmarks\annotation-migration\cross-input -Destination $inputDirectory -Recurse
$oldProbe = Join-Path $run 'bin-pre63\MigrationProbe.dll'
$probe = Join-Path $run 'bin-candidate\MigrationProbe.dll'
$oldSha = '77b1f2ce0b9e029be89a2720210f4ad8375569eb'
$sha = (git rev-parse HEAD).Trim()
dotnet $oldProbe old-cross-export $inputDirectory "$run/cross-old" - $oldSha
if ($LASTEXITCODE) { throw 'Historical capture failed' }
dotnet $probe candidate-cross-clear $inputDirectory "$run/cross-clear" "$run/cross-old" $sha
if ($LASTEXITCODE) { throw 'Migration or clear failed' }
dotnet $probe candidate-cross-reopen $inputDirectory "$run/cross-reopen" "$run/cross-clear" $sha
if ($LASTEXITCODE) { throw 'Restart or renamed import failed' }
```

The historical WPF handler saves the original file state. The probe serializes the historical private export DTO with the historical JSON options after supplying the destination path. The second process imports B's mark and gray root across a changed key, clears both and closes with A selected. The third process reads the complete file index before opening B, checks every UTF-16 character of the three rendered AvalonEdit call spans, opens B, and imports a byte-identical renamed v1 export. Its original proof is already archived. The unrelated A mark stays visible throughout. The [cross-method observations](observed/cross-method/) include the original bytes, proof, method-level and file-level counts, source colors and SHA-256 digests.

On `98fed4c`, both B roots migrated (B 2/2, file 3/3). After the clear and restart with A selected, A showed 1/1, the file showed 1/3 and the background index for B showed 0/2. `KeepA()` retained its mark color `#FF60471A` and both B call spans had no background. Opening B and reimporting the renamed file preserved those counts and colors. The original and renamed exports both had SHA-256 `7D2990609A6F9D0A91DD1C80ED70CF517F40003D76BF5C6226E9CB20E0650B4D`. [Migration and clear](observed/cross-method/clear.json) · [Fresh process and renamed import](observed/cross-method/reopen.json)

### Preserve held local roots across repeated saves

The synthetic Razor file contains a syntax error in a statement preceding an intact function. The real parser recovers that function and flags its diagram as partial. These four WPF processes mark the first call, reopen the partial diagram and gray the second call, then reopen twice with no further edits. Each close uses the production file-state handler. The probe reads the committed roots after closure, checks each retained record against the original graph and control evidence, checks the visible review count before any new edit, and checks that the last close introduces no further record keys.

```powershell
$held = Join-Path $run 'held-input'
Copy-Item -LiteralPath .\tools\benchmarks\annotation-migration\held-input -Destination $held -Recurse
dotnet $probe candidate-held-create $held "$run/held-create" - $sha
if ($LASTEXITCODE) { throw 'Partial graph save failed' }
dotnet $probe candidate-held-edit $held "$run/held-edit" "$run/held-create" $sha
if ($LASTEXITCODE) { throw 'Edit discarded held evidence' }
dotnet $probe candidate-held-reopen $held "$run/held-reopen" "$run/held-edit" $sha
if ($LASTEXITCODE) { throw 'Restart discarded held evidence' }
dotnet $probe candidate-held-repeat $held "$run/held-repeat" "$run/held-reopen" $sha
if ($LASTEXITCODE) { throw 'Repeat close was not idempotent' }
```

The same create/edit sequence against `22dddcbc1539550cdf714c9ba0dce3a78b592dc3` reproduced the data loss. The editor stored the first call (`js2`) as marked. After reopening, graying the second call (`js1`) and closing, the committed JSON contained only `js1`. The [before-fix state digests and root lists](observed/held-local/before-fix.json) identify both saves.

With product `98fed4c`, all four processes exited successfully. After the second edit, the state held one first-call mark and one second-call gray root. The saved vertices, edges, scope and owner matched the original graph digest. The two later opens showed 0/2 in both the diagram and file counters, and the last close preserved the same two record keys. [Create](observed/held-local/create.json) · [Edit](observed/held-local/edit.json) · [Reopen](observed/held-local/reopen.json) · [Repeat](observed/held-local/repeat.json)

### Receipt binding and publication order

`candidate-projection-order` uses the authentic A mark and B gray originals produced by `BoundConflict.ps1`. Pass the `seeds` directory from its run and a fresh output directory. The probe copies only the original v1 bytes and creates a private synthetic project under that output directory. It binds one original by importing it into a real WPF window, changes the hidden constant, then evaluates both originals in two fresh windows. It changes the order of the two roots returned by the product's `PrepareProjection` before invoking its `PublishProjection`. A second pair of windows exchanges the roles of mark and gray. The probe checks the loaded input hash, file bytes, root IDs, receipt dispositions and immutable first target.

```powershell
$h = '.\tools\benchmarks\annotation-migration'
$probe = Join-Path $run 'bin-candidate/MigrationProbe.dll'
dotnet $probe candidate-projection-order "$h/inputs" "$boundWork/order-$sha" "$boundWork/$sha/seeds" $sha
```

On `699abdd`, all four cases suppressed the eligible root and the probe exited 1. On `67c2e0e`, all four cases applied the eligible root and retained the stale receipt as InputMismatch. The normal import and restart tests exercise these decisions through the user interface. [Before](observed/bound-order/699abdd.json) · [After](observed/bound-order/67c2e0e.json)


### Search restoration in two Windows processes

This independent probe saves the file filter, method filter, AvalonEdit query and
diagram search, and then opens the same synthetic project in a fresh process.
The left filters intentionally hide the previous selection. The new process
checks that the saved file and diagram still open and that the live WebView2
SVG highlights the expected result. It uses fresh isolated profiles.

```powershell
$root = (Get-Location).Path
$input = Join-Path $root 'tools/benchmarks/annotation-migration/held-input'
$probe = Join-Path $root 'tools/benchmarks/annotation-migration/probe/MigrationProbe.csproj'
$saved = Join-Path $env:TEMP ('flow-search-' + [guid]::NewGuid())
$sha = git rev-parse HEAD
dotnet run --project $probe -c Release "-p:ViewerRoot=$root" -- search-save $input $saved - $sha
if ($LASTEXITCODE -ne 0) { throw 'Search save failed' }
dotnet run --no-build --project $probe -c Release "-p:ViewerRoot=$root" -- search-reopen $input "$saved-reopened" $saved $sha
if ($LASTEXITCODE -ne 0) { throw 'Search reopen failed' }
dotnet run --no-build --project $probe -c Release "-p:ViewerRoot=$root" -- search-invalid-regex $input "$saved-invalid-regex" $saved $sha
if ($LASTEXITCODE -ne 0) { throw 'Malformed search settings test failed' }
```

### Durable Razor annotations (Windows, .NET 9)

Use an isolated checkout and synthetic pages only. The fixture is created in a fresh test profile, not copied from an installed application or business project.

```powershell
$root = (Get-Location).Path
$input = Join-Path $root 'tools/benchmarks/annotation-migration/held-input'
$probe = 'tools/benchmarks/annotation-migration/probe/MigrationProbe.csproj'
$out = Join-Path $env:TEMP ('flow-razor-proof-' + [guid]::NewGuid())
$sha = git rev-parse HEAD
dotnet build $probe -c Release "-p:ViewerRoot=$root"
if ($LASTEXITCODE -ne 0) { throw 'Probe build failed' }
foreach ($stage in 'save', 'reopen', 'native', 'no-proof', 'clear', 'cleared-reopen', 'write-conflict', 'many-records') {
  $destination = if ($stage -eq 'save') { $out } else { "$out-$stage" }
  $seeds = if ($stage -eq 'save' -or $stage -eq 'many-records') { '-' } elseif ($stage -eq 'cleared-reopen') { "$out-clear" } else { $out }
  dotnet run --no-build --project $probe -c Release "-p:ViewerRoot=$root" -- "razor-durable-$stage" $input $destination $seeds $sha
  if ($LASTEXITCODE -ne 0) { throw "Probe failed: $stage" }
}
dotnet run --no-build --project $probe -c Release "-p:ViewerRoot=$root" -- razor-durable-reopen $input "$out-many-reopened" "$out-many-records" $sha
if ($LASTEXITCODE -ne 0) { throw 'Large-profile reopen failed' }
```

The native probe inspects the live WebView2 SVG separately from the AvalonEdit and WPF model checks. For downgrade/re-upgrade replay, see the exact pinned old-writer checkout and the two program invocations in [Windows CI](../../../.github/workflows/build-test.yml). That control makes the old executable save once; merely opening an old copy does not exercise serialization. The mutation script in this directory is for a disposable Windows checkout, not a working tree with local edits; set `RUNNER_TEMP` to an isolated temporary directory when running outside Actions.

## Partial Razor page: paired old/new cost

`Run-RazorPartialCostPaired.ps1` is separate from the ordinary source-review
benchmark. It uses real WPF with isolated profiles (list fallback, not
WebView2). Each product saves two explicit roots on the same synthetic 150- or
5,000-line page. A separate process opens the saved v2 state. The old product
must hold both roots; the candidate must restore both at the exact source
locations. The ordinary-mark coverage comparator must **not** be used here:
equating intentionally different results would erase the feature under test.

Use PowerShell 7 on Windows and the pinned .NET SDK. Build the historical and
candidate probes in separate output directories from isolated checkouts. Copy
the current probe's `Program.cs`, `RazorSwitch.cs`, `MigrationRace.cs`, and `SearchRestart.cs` into
the disposable historical checkout, as Windows CI does. `RazorSwitch.cs`
uses the current publication barrier in `MigrationRace.cs`; the shared dispatcher also references `SearchRestart.cs`. Keep the
historical product sources unchanged and verify both checked-out commits:
```powershell
$root = (Get-Location).Path
$base = 'C:\work\viewer-before-durable'
$before = 'C:\Temp\cfv-partial-before'
$after = 'C:\Temp\cfv-partial-after'
$driver = 'tools/benchmarks/annotation-migration'
$probe = "$driver/probe/MigrationProbe.csproj"
$oldProbe = Join-Path $base $probe
foreach ($file in 'Program.cs', 'RazorSwitch.cs', 'MigrationRace.cs', 'SearchRestart.cs') {
    Copy-Item "$driver/probe/$file" (Split-Path $oldProbe)
}
dotnet build $oldProbe -c Release "-p:ViewerRoot=$base" -o $before
if ($LASTEXITCODE) { throw 'Historical build failed' }
dotnet build $probe -c Release "-p:ViewerRoot=$root" -o $after
if ($LASTEXITCODE) { throw 'Candidate build failed' }
& "$driver/Run-RazorPartialCostPaired.ps1" -BaselineProbe "$before/MigrationProbe.dll" -CandidateProbe "$after/MigrationProbe.dll" -BaselineSha (git -C $base rev-parse HEAD) -CandidateSha (git rev-parse HEAD) -Inputs "$driver/held-input" -Output 'C:\Temp\cfv-partial-results' -Rounds 20
```

Mark and gray are timed together. The two clears are timed together and
require +2 on the persisted revision. The original v2 snapshot is copied
before any clear for the separate-process trial. Warm timings are A→B→A
switches, not just cache lookup. Receipt JSON bytes are the UTF-8 size of
the `RazorEdits` JSON value; whole-file size is separately reported. Absolute
file paths differ between isolated arms, so the source witness uses a
fixture-relative file path and retains exact offset, length, line and node ID.
The runner aborts on a lost sample or evidence mismatch.

### Rebuild identity check

Existing proof is intentionally scoped to the same analyzer binary identity.
A rebuild with changed Git metadata can produce a different module identity
without changing analyzer source. In that case the older roots remain on disk
but the partial diagram does not automatically apply them. This is not a same-build restart failure.

Reproduce on Windows with the pinned SDK. In one isolated checkout, build the
probe twice with `dotnet build <MigrationProbe.csproj> -c Release`, overriding
`-p:SourceRevisionId=0000000000000000000000000000000000000001` for the first
output and ending in `0002` for the second. Use separate `-o` directories and
`-t:Rebuild` for the second. With the first probe, run `razor-durable-save` and
`razor-durable-reopen` in separate processes with the shared saved fixture.
With the second probe, run `razor-durable-rebuild-hold` with the same saved
fixture and a fresh output. It asserts different analyzer IDs, no applied
marks and exact old roots on disk. See the two-build CI log in VERIFICATION.md.

### Import and publication controls for durable Razor proof

On Windows run `Test-RazorOrdinarySaveMutation.ps1 -Output <fresh-directory>`
with PowerShell 7 from an isolated checkout. It builds the real product and
runs native WPF processes. The import control checks the archived bytes and
committed import receipt before comparing local proof. The publication control
pauses the real producer with a task completion barrier, commits a mark-to-gray
edit, and drops only the cached projection to exercise the revision and
snapshot guard. Separate processes verify the saved mark-to-gray result.
A successful product build and the expected failing assertion, followed by
clean passes after restoring the source, are required for mutation detection.
