# 保存・解除・図単位件数の陰性対照

Windows 11 / .NET SDK 9.0.313、Release。変異は独立した作業ツリーの製品コードに一箇所ずつ適用する。各回でビルドした製品 DLL をハーネスから読み込んで、同じ合成入力で正常版、変異版、復元版を実行する。過去の DLL を再利用しないよう、ソースを元に戻した後も再ビルドする。

## R15　確定前の旧原本消去

通常の保存回帰には次を使用する。

```powershell
dotnet test .\tests\Flow.Tests\Flow.Tests.csproj -c Release --filter FullyQualifiedName~AnnotationStateStoreTests
```

変異対象は `AnnotationStateStore.Commit`。既存 v2 の更新時に、次の命令を `WriteAtomic(StatePath, bytes, ...)` の直前へ挿入する。

```csharp
if (previous is not null) File.Delete(legacyPath);
```

検出は `FailedPublicationPreservesOriginalAndLastRevisionAndAllowsRetry`。このテストは v1 と最初の v2 を書き、宛先 v2 を削除共有なしで開いた状態で別の保存を試みる。Windows が置換を拒否した後、v1 の原本と固定バックアップのバイト列、現在の v2 の revision、エディタ位置、未確定の receipt を照合する。ハンドルを閉じた後の再試行で、新しいエディタ位置と receipt が一緒に公開されることも検査する。

12 月 1 日の独立ビルドでは、正常版 1/1 成功、変異版 0/1（`The interrupted save erased the v1 original before commit.`）、復元版 1/1 成功。正常版と復元版の `Flow.Model.dll` SHA-256 は共に `18AED26FB34358929523D81C5A2A3082B91A5CF3BE926FA1162C1378E6812379`、変異版は `98C0D7343833BCD7D7A0007B0A56C567E040F8FB46943599CBEEBF1E0A71E745`。この対照は履歴の `AppliedTarget` 列を追加する前の保存処理に対して取得した。

## R13　明示解除後の再起動と再インポート

同じ絶対パスの合成入力を両方のプロセスに渡す。`$probe` は候補版を参照してビルドした `MigrationProbe.dll`、`$oldV1` は旧版の実保存を収集した `old-save/v1`、`$sha` は検証する製品ビルドのコミットである。出力には新規ディレクトリを指定する。

```powershell
dotnet $probe candidate-clear $inputs $clearOutput $oldV1 $sha
dotnet $probe candidate-cleared-reopen $inputs $reopenOutput (Join-Path $clearOutput v1) $sha
```

`Control.cs` の `audit()` を選び、WPF の通常のファイル選択・保存処理で旧 mark を復元する。既存の export ハンドラーで v2 を保存し、現在の操作を gray に変更する。v1 を読み込んでも gray が維持されることを確認し、明示解除後に v1、v2、同じ v1 を順に読み込む。二つ目のプロセスには確定済み v2 と固定原本をコピーし、初回描画後と再読込後の明示根を検査する。ファイル選択ダイアログで選ぶパスはハーネスが指定する。

変異対象は `MainWindow.PublishProjection`。旧レコードと明示操作が競合する分岐で、永続化した編集・解除記録の検査を省き、既存の根との `conflicts` 判定だけを残す。メモリ上に gray が残っている場合と、明示根集合が空になった後を区別できる。

```diff
- if (cleared || conflicts || original is not null && explicitEdit)
+ if (conflicts)
```

通常の二回の起動は両方成功。変異版は gray の競合検査を通過し、`cleared roots stay absent on v2 import: mark=[n3], gray=[]` で失敗した。元の製品に戻して新しい出力先で二回とも成功した。旧 `Control.cs` 保存 JSON の SHA-256 は `8F81EF29A9770767AB57A3B3FC1A925B052B9CF60D8AEAA5EFF737C9649BF85B`。

製品 `9fe094229ec1b19907c8414ec9a21c48c4e25e94` でも両プロセスが終了 0。確定した選択だけ／viewport だけの v2 export・import、現在の editor 選択と明示根の独立性、書込中の import 失敗時の確定済みバイト列・表示の保持と再試行を実 WPF で検査した。結果と製品 DLL は [初回](../observed/clear-restart/clear.json) と [再起動](../observed/clear-restart/reopen.json) に記録した。両方とも固定 v1 のバイト列は一致した。

### 別メソッドが選択されている間の復元

`cross-input` 一式を新しい作業先へコピーする。三回とも同じ絶対パスを使用する。旧版で B の `MarkB()` に mark、`GrayB()` に gray を設定し、実際の保存ハンドラーが書いたファイル状態を採取する。図用 export はその時点の旧製品の非公開 `AnnotationFile` DTO と旧版の JSON オプションで書く。Windows のファイル選択ダイアログは使わない。同時に採取した証跡を使い、候補では末尾の `return false;` の省略によりキーが異なる B の両根を復元する。

```powershell
dotnet $oldProbe old-cross-export $crossInput $crossOld - $oldSha
dotnet $probe candidate-cross-clear $crossInput $crossClear $crossOld $sha
dotnet $probe candidate-cross-reopen $crossInput $crossReopen $crossClear $sha
```

新形式で A の `KeepA()` を mark にし、B の両根を解除して A を選んだまま終了する。再起動後、B を表示する操作の前に、バックグラウンド索引の B 件数、ファイルの件数、A 図の件数、AvalonEdit の表示要素に設定された三箇所の背景色を検査する。B を選んだ後で B 件数を確認し、同じ v1 export の別名コピーを実際のインポートハンドラーに渡す。各回の根、図キー、件数、色、入力・export・製品のハッシュは各出力の `observed.json` に記録する。

この試験で `9fe0942` の競合を検出した。B の共有 producer が import より先に復元を通過すると、import が同じ producer を待っても、新しい記録を照合する機会がなかった。元の Mermaid と再構成した文字列、旧キー、export バイト列、入力・文脈・所属の証跡はすべて一致した。ファイル全体の集計完了と明示保存を待っても B の二件の判定は `Insufficient` だった。[修正前の実測](../observed/cross-method/before-fix.json)

## R07　図単位件数へのファイル全体値の流用

```powershell
dotnet run --project .\tools\benchmarks\source-review\SourceReviewBench.csproj -c Release -- native-smoke
```

変異対象は `MainWindow.PublishDiagramReviewCount`。現在のエントリの `Sites` から表示する箇所を、`ReadReviewSnapshotAsync` で取得したファイル全体の `Coverage.Reviewed` と `Coverage.Total` を表示する処理に置き換える。通常の `確認済み 件数/対象数` の書式を保つ。実 WebView2 の `Beta` 図で右下表示が `確認済み 0/2` であることを検査する。

```csharp
private async void PublishDiagramReviewCount(UnannotatedEntry entry)
{
    if (sourceReview is not { } review) return;
    try
    {
        var all = await ReadReviewSnapshotAsync(review, annotationRevision, review.RevisionToken);
        if (all is not null)
        {
            DiagramReviewLabel.Text = $"確認済み {all.Snapshot.Coverage.Reviewed:N0}/{all.Snapshot.Coverage.Total:N0}";
            Console.WriteLine($"R07 injected file coverage = {all.Snapshot.Coverage.Reviewed}/{all.Snapshot.Coverage.Total}");
        }
    }
    catch (OperationCanceledException) { }
}
```

WebView2 `158.0.4370.45` における正常版は終了 0。変異版のログは `R07 injected file coverage = 0/7`、続いて `native diagram shows the count for Beta only` で終了 1。復元版は終了 0。初回の R07 / R13 陰性対照は同じ作業中の候補ビルドを使用した。

| 製品ビルド | csharp-flow-viewer.dll の SHA-256 |
|---|---|
| 正常・R07 復元・R13 復元 | `3D38AFF85684A375EAC491444FC699C547E7A0D9E6A55AAB381980CC772F1A1E` |
| R07 変異 | `99AA0864B89F952F32B1B72408A6573212EF362B99064C42177D0A8DAE32AAE0` |
| R13 変異 | `F3BDF60FE0E97B0E4F9AA08DEC2B0840D51192B6D9891737BD69428CAF8FC7AF` |

R07 各回の終了コード、製品・ソース・実行ログの SHA-256 とアサーションの該当行は [diagram-footer.json](diagram-footer.json) に収録した。

The [development-build measurements](storage-pins.json) include the pinned source at `98fed4c` and identify the later changes in each affected file.

同じ R15 変異を `98fed4c9d3064db436e8c23d3a5eed16e93fcb86` の独立作業ツリーで再検証した。3回とも製品ビルドに成功し、対象テストの終了コードは正常 0、変異 1、復元 0 だった。変異時は従来ファイルを確定前に消したアサーションで停止し、復元後の製品 DLL の SHA-256 は正常時と一致した。[R15 再検証の実測値](pinned-r15.json)

R07 も同じコミットで正常・変異・復元をそれぞれビルドし、実 WebView2 の `native-smoke` を起動した。正常と復元では Beta 図の `確認済み 0/2` が表示された。変異はファイル全体の `0/7` を図に表示し、Beta の件数を待つアサーションで終了コード 1 となった。[R07 再検証の実測値](pinned-r07.json)

同じコミットで R13 を再実施した。正常と復元は、それぞれ別プロセスでの再起動、v1・v2 の再読込、選択・viewport の単独転送、書込競合からの再試行まで通過した。変異は v1 の再読込時に解除済みの `n3` を復活させ、`cleared roots stay absent on v1 import: mark=[n3], gray=[]` で停止した。3回の製品ビルドが成功し、復元後の DLL は正常時と同じ SHA-256 になった。[R13 再検証の実測値](pinned-r13.json) · [正常時の転送チェック出力](../observed/clear-restart/transfer-checks.txt)

### 入力 A で適用済みの mark と、入力 B で適用できる gray

`67c2e0eabfd57428ea9729312e34470a905840ab` の独立作業ツリーで、競合の集計に使う `appliedRoots` の入力だけを `candidates.Select(item => item.Candidate)` から `projection.Decisions` に変更した。個別レコードの束縛検査を保ったまま、古い生 ID を競合候補に戻す変異である。旧版の B ソースを固定し、各回の前後に全文の SHA-256 を照合した。

実 WPF の `candidate-bound-stale` は正常 0、変異 1、復元 0 だった。変異でも A は `InputMismatch` になったが、B も `Conflict` になり、`audit()` の gray が消え、ファイル・図とも 0/1 になった。正常と復元では B が `Applied`、両方の件数が 1/1 になり、同じ B の再読込でも適用先が一致した。その後の明示 mark と解除も維持した。12 回の観測に対応する保存 JSON の実バイト列から各原本の判定と適用先を別途照合した。[各段階の入力・DLL・実測値](bound-conflict.json) · [変異失敗時の保存 JSON](bound-conflict-mutant-checkpoint.json)
