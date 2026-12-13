# Verify current annotations on Windows

This harness checks the current annotation format and does not exercise
downgrades or v1 imports. Reproduce historical migrations using the
[archived harness and its pinned revisions](https://github.com/SSsan-00/csharp-flow-viewer/tree/98c6f3f73179b69f8e3a0de9ad362a8d47a9412c/tools/benchmarks/annotation-migration).
The [CI workflow](../../../.github/workflows/build-test.yml) is the current regression entry point.

The same Windows desktop suite used in CI can be run from PowerShell 7:

```powershell
$out = Join-Path $env:TEMP ('flow-desktop-verification-' + [guid]::NewGuid())
./tools/benchmarks/annotation-migration/Test-DesktopVerification.ps1 -Output $out
```

The probe is built once and each stage opens a separate process with a fresh
profile. PRs run the desktop and Razor mutation jobs. Pushes to main run the
desktop job; work branches do not launch a second run for the same PR update.


### Preserve held local roots across repeated saves

The synthetic Razor file contains a syntax error in a statement preceding an intact function. The real parser recovers that function and flags its diagram as partial. These four WPF processes mark the first call, reopen the partial diagram and gray the second call, then reopen twice with no further edits. Each close uses the production file-state handler. The probe reads the committed roots after closure, checks each retained record against the original graph and control evidence, checks the visible review count before any new edit, and checks that the last close introduces no further record keys.

```powershell
$run = Join-Path $env:TEMP ('flow-held-' + [guid]::NewGuid())
$held = (Resolve-Path .\tools\benchmarks\annotation-migration\held-input).Path
$sha = git rev-parse HEAD
$probe = 'tools/benchmarks/annotation-migration/probe/MigrationProbe.csproj'
dotnet build $probe -c Release "-p:ViewerRoot=$pwd"
if ($LASTEXITCODE) { throw 'Probe build failed' }
dotnet run --no-build --project $probe -c Release "-p:ViewerRoot=$pwd" -- candidate-held-create $held "$run/held-create" - $sha
if ($LASTEXITCODE) { throw 'Partial graph save failed' }
dotnet run --no-build --project $probe -c Release "-p:ViewerRoot=$pwd" -- candidate-held-edit $held "$run/held-edit" "$run/held-create" $sha
if ($LASTEXITCODE) { throw 'Edit discarded held evidence' }
dotnet run --no-build --project $probe -c Release "-p:ViewerRoot=$pwd" -- candidate-held-reopen $held "$run/held-reopen" "$run/held-edit" $sha
if ($LASTEXITCODE) { throw 'Restart discarded held evidence' }
dotnet run --no-build --project $probe -c Release "-p:ViewerRoot=$pwd" -- candidate-held-repeat $held "$run/held-repeat" "$run/held-reopen" $sha
if ($LASTEXITCODE) { throw 'Repeat close was not idempotent' }
```

The same create/edit sequence against `22dddcbc1539550cdf714c9ba0dce3a78b592dc3` reproduced the data loss. The editor stored the first call (`js2`) as marked. After reopening, graying the second call (`js1`) and closing, the committed JSON contained only `js1`. The [before-fix state digests and root lists](observed/held-local/before-fix.json) identify both saves.

With product `98fed4c`, all four processes exited successfully. After the second edit, the state held one first-call mark and one second-call gray root. The saved vertices, edges, scope and owner matched the original graph digest. The two later opens showed 0/2 in both the diagram and file counters, and the last close preserved the same two record keys. [Create](observed/held-local/create.json) · [Edit](observed/held-local/edit.json) · [Reopen](observed/held-local/reopen.json) · [Repeat](observed/held-local/repeat.json)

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

The native probe inspects the live WebView2 SVG separately from the AvalonEdit and WPF model checks. The mutation script in this directory is for a disposable Windows checkout, not a working tree with local edits; set `RUNNER_TEMP` to an isolated temporary directory when running outside Actions.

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
