# Gray review microbenchmark

From the candidate checkout, compare both revisions on the same machine.
The project targets only the portable Flow.Model; it does not start WPF or WebView2.

```powershell
git worktree add --detach ../flow-gray-before 49c6a4a35db159174109644dfe92f6bba4534495
$before = (Resolve-Path ../flow-gray-before).Path
$env:DOTNET_TieredCompilation = '0'
1..3 | ForEach-Object {
    dotnet run --project tools/benchmarks/gray-review -c Release "-p:ViewerRoot=$before"
    dotnet run --project tools/benchmarks/gray-review -c Release
}
```

Each process warms each case for 100 iterations, then measures 200 separate calls.
The model holds 5,000 vertices in a binary tree. Two cases add a detached cycle
that points back into the tree. Cold runs use a new diagram identity each time
but reuse the underlying synthetic input arrays. Warm leaf queries rotate 200
different roots, and the dense case includes all descendants. Each call checks its
expected count. Allocation is for the measuring thread, not retained heap.
