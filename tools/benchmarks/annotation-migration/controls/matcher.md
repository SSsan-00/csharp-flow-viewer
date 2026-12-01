# 照合器の製品変異

Windows のリポジトリルートで、候補のコミットを別の detached worktree に展開して実行する。Python は標準ライブラリのみを使用する。テスト結果のディレクトリは毎回新しい名前にする。

```powershell
git worktree add --detach ../matcher-negative HEAD
python tools/benchmarks/annotation-migration/controls/matcher-mutations.py --worktree ../matcher-negative --results ../matcher-results
```

最初の Release ビルドで作ったテスト DLL を全試行で使う。各変異は Flow.Model のメソッド本体を一か所変更する。そのたびに製品 DLL を Release ビルドし、テスト出力へコピーして VSTest から指定メソッドを実行する。元のソースバイトを戻して再ビルドした後に同じメソッドで成功を要求する。ビルドエラー、対象外のアサーション失敗、テスト未発見は変異の検出として数えない。

各回のビルドログ・TRX・製品 DLL の SHA-256・アサーションメッセージが結果ディレクトリに残る。raw-id は旧 ID の再利用、offset-only は範囲・役割・解決先の違い、first-duplicate は多重候補、skip-input-and-context は入力と依存の一致検査、promote-partial-condition は部分条件からの昇格を対象とする。promote-derived は派生色の明示化、skip-derived-check は派生集合拡大の判定、skip-control-check は極性などの変化、stale-viewport は非互換レイアウトの座標復元を対象とする。派生集合の検査と制御グラフの検査は独立しており、前者の欠落は拡大という判定理由が失われることも検出する。

2026-12-01、Windows 11 / SDK 9.0.313 / runtime 9.0.15 で `b5dea8dfeb3b810708be49e77e76d2534acaba83` の製品ソースを detached worktree に展開し、独立した回帰テストファイルを追加した。正常版は14/14、9変異全てでビルドが成功して指定アサーションが失敗し、各変異を取り除いて再ビルドすると9件全てが成功した。全ての復原後 DLL の SHA-256 は正常時と同じ `2A1EB2524760E3D3D3DEE26C058C496252E0DBDBA5F5A5BA5F5FFA2CF01C828A` だった。最終製品 `98fed4c` までの変更は WPF の `MainWindow.SourceReview.cs` 1行で、Flow.Model のソースは同じ。各判定・DLL・ビルドログ・テストログ・TRX の SHA-256 を [matcher-results.json](matcher-results.json) に記録した。

照合器は新しい派生集合を旧図の各根の集合と照合し、別途、独立入口・case・到達可能辺・辺の向きを検査する。旧図から辺を短絡できるのは、保存時の正確な切片が単純な `break`、`return`、または `return false/true/null` であり、一つのラベルなし継続先と到達可能な流入を持つ場合に限る。多数の生成候補、区別できない finally の同一位置、未検証の切片、複合条件の部分的な確認は自動移行を保留する。

保存エンベロープは v2、アンカー契約は 1、全文と切片は `sha256-utf16le/v1` を使う。指紋には BOM を追加せず、解析に渡した文字列の UTF-16 コード単位をそのままハッシュする。投影契約は `flow/63-v1`、限定再現元は `flow/pre63-77b1f2c`。将来、制御辺・構文上の役割・束縛の意味を変える場合は投影契約を変更し、旧契約の受入れには独立した回帰試験を追加する。

式形式の arrow の暗黙の return は旧ノードの切片に `return` キーワードを含まない。この場合は「互換性未確認」として原本を保持する。非表示として識別できた明示的な `return false;` と区別される。生成・再束縛・ASI の既存解析試験は、個々の履歴を旧版から実際に再起動して移行した件数には含めない。
