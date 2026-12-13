# Issue #67 回帰試験の対応表

固定した旧版は `77b1f2ce0b9e029be89a2720210f4ad8375569eb`、簡略化後の基準は `aec50ec24df0163ef72d25ba46c301a728853f29`。実保存の6ファイルは C#、Razor 内の JavaScript、単独 JavaScript の各2ファイルで、各言語に図が変わる1件と変わらない1件がある。旧 JSON、Mermaid、ソース位置、製品 DLL と入力のハッシュ、独立期待値を照合できる。[旧 WPF 保存][old]・[基準 WPF 保存][baseline]・[期待表][expected]・[再現手順][steps]

製品 `98fed4c` の移行試験は WPF 7プロセス31/31ケース。完全一致・証跡付き・証跡なし・手動確認が各6件、選択消失・旧キー衝突が各3件、非ゼロの縦スクロールが1件だった。プロセス終了後の原本と固定バックアップのハッシュは31件とも一致した。選択とシナリオを跨ぐ再試行を含む確定判定78件の内訳は Applied 39、Hidden 9、Insufficient 18、Manual 3、InputMismatch 9、Conflict 0。競合は R13 の別試験で検査した。[候補の再起動・確定データと製品 SHA][final-reopen]

既存 WPF/AvalonEdit smoke は57件、WebView2 smoke は14件の PASS。後者は WebView2 158.0.4370.45 で SVG の Alpha/js2 と AvalonEdit の offset 29・length 8、図単位フッターを照合した。[WPF 実行ログ][wpf-log]・[native 実行ログ][native-log]

`9fe0942` の追加 R13 では、A のレビュー作成中に同じファイルの別図 B の旧 export と証跡を import すると、ファイル集計と保存が完了しても B の明示根が Insufficient のまま残った。WPF 側の修正後、`98fed4c` で B は2/2、ファイルは3/3になった。B を解除した後は A を開いて再起動してもファイルは1/3、B 図を開く前から該当範囲は無色で B は0/2、A は1/1だった。同じ export のバイト列を別名で import しても解除を維持した。[修正前][cross-before]・[修正後の適用と解除][cross-clear]・[再起動と再 import][cross-reopen]

R04 の追加試験では、まだ受理履歴のない v1 を開く際に、現図のキーが完全一致しても、同時に提示した履歴証跡の入力または所属が矛盾していた。`9fe0942` は両ケースの mark・選択・旧座標を適用し、4件のうち2件が期待値に反した。`22dddcb` と `98fed4c` は両ケースの mark と選択を InputMismatch と判定して旧座標も保留し、証跡一致と証跡なしの従来復元を含む各4件が成功した。[修正前の初回読込][first-use-before]・[修正後][first-use-fixed]・[`98fed4c`][first-use-final]

同じスナップショットの5,000行 Razor には `@page` があり、ハンドラーの解決に必要な `@model` がない。図は部分解析フラグなし、保存スコープは Complete=false で再開時に照合を保留した。その後の保存で、利用者が解除していないローカル v2 レコードも空の明示状態で置換された。別の小規模 Razor でも `22dddcb` の WPF で無関係な gray の編集後に旧 mark が消失した。`98fed4c` の4プロセスでは編集と2回の再起動を経ても、旧グラフ・辺と明示 mark 1件・gray 1件を2レコードで保持し、現在の図の件数は0/2を維持した。混在根・選択・座標の分離は純粋モデルでも3/3成功した。[WPF 修正前][held-before]・[保存][held-create]・[編集][held-edit]・[再起動][held-reopen]・[再度の起動][held-repeat]・[モデル試験][held-tests]・[モデルの DLL・TRX・結果][held-model]

追加の R13 では、同じ n3 を指す旧 mark と旧 gray の一方だけが過去に別入力へ受理されていた。元の2種類の保存物を使い、実際の投影が準備した2件の並びを入れ替え、さらに古い束縛を持つ色を逆にした。`699abdd` は4条件全てで正当な根も Conflict とした。`67c2e0e` は4条件全てで正当な根だけを受理し、別入力に束縛された根の InputMismatch と元の受理先を保持した。競合集合だけを照合前の判定から作る製品変異でも正当な gray が Conflict になり、元に戻すと成功した。[修正前の4条件][binding-before]・[修正後の4条件][binding-after]・[競合判定の製品変異][bound-control]

| ID | 照合したこと | 実行経路・範囲 |
|---|---|---|
| R01 | 旧→旧は6/6復元。旧→基準は変化3図で非復元、対照3図で復元。簡略化後に保存した6図も候補で完全一致。 | 前二者は独立した歴史版の WPF 再起動。[再起動記録][reopen]。候補の完全一致は `candidate-exact`。 |
| R02 | 歴史証跡付きの変化3図で、C# の audit は n3→n3、Razor/JS は js2→js1。旧 js1 の gray は新しい audit に移らない。明示 return とその選択は非表示のまま保持。 | 実保存からの `candidate-proof`・`candidate-hidden`。[旧 return 選択][old-hidden]。[純粋照合][matcher]と[限定再現試験][legacy]でも根と選択を個別に検査。 |
| R03 | 証跡なしの不一致3図で図への自動マーク・選択・viewport 復元を抑止。旧図を再現できた audit は実ダイアログで利用者の新しい判断として保存。 | `candidate-bare`・`candidate-manual` の3言語。[手動確認の操作][manual]。`KeyAloneMaySuggestANewDecisionButCannotColorOrSelect` は C# の照合試験。 |
| R04 | 3言語で図に出ない同じ長さの値 101→202 を変更。旧再解析で Mermaid・キー・範囲が一致しても、旧入力の指紋が異なるので候補で保留。 | [旧版変更前][collision-before]・[変更後][collision-after]。C# の `SameLengthInvisibleEditAndContextChangeBothReproduceOldKeyWithoutProvingHistory` と[キー再現を証明扱いする製品変異][legacy-control]を別途検査。 |
| R05 | ID 再利用で生き残った元範囲にだけ移す。seed 67 の50回でノード配列と辺の順序、全 ID を入れ替え、全レコードの処理結果と再保存後の対応を照合。 | [期待表][expected]の Razor/JS 2実例と[照合試験][matcher]。`raw-id`・`first-duplicate` は独立した製品変異。[結果][mutations] |
| R06 | 表示名が等しくても offset・length・ノード種別・元切片・束縛・生成元が違う選択や根を拒む。旧／新いずれの重複も保留。表示ラベルだけの変更では一致を維持。 | `RoleRangeResolutionAndFullSlice_DisambiguateWithoutDisplayLabels`、`UnreachableCloneCountsForUniquenessInEitherEnumerationOrder`。[照合試験][matcher]・[offset-only／first-duplicate][mutations] |
| R07 | 同位置でも別ファイル・プロジェクト・図の明示状態を移さない。現在の図の件数とファイル全体の重複排除を個別に検査。 | スコープ変更は[照合試験][matcher]、`DiagramCountsAreLocalEvenWhenTwoEntriesShareTheSameSourceAction` の[実測][language]、重複排除は[ReviewSnapshotTests][snapshot]。実 WebView2 で図の 0/2 をファイル全体の 0/7 に置換した[製品変異][footer]を検出。 |
| R08 | 統合／分割条件で部分 mark・gray を複製／昇格させず、mark と gray の新しい派生集合への拡大を拒む。受理結果には明示根のみ残る。 | [照合試験][matcher] `MergedOrSplitConditionsHoldPartialReview`・`SuppressExpansionOfDominatorsOrGrayRegion_KeepOnlyExplicitRoots`。[統合・派生コピー・検査省略の個別変異][mutations]。 |
| R09 | 同じ根・同じ導出集合でも True/False の反転、case フラグ、独立入口、辺・頂点の到達性が変われば保留。別継続先を持つ同一位置の finally 複製を先頭候補に割り当てない。 | [照合試験][matcher]、[skip-control-check][mutations]。実 C# の switch/case の gray 範囲と finally 継続は[AnalysisTests][analysis]で[実測][language]。 |
| R10 | TFM・Configuration・追跡・言語・依存の違いを検出。実 Roslyn でプリプロセッサ、チェック付き演算、同一パス別メタデータ、他ツリー・参照を変更。実 Razor/JS でホスト、取り込んだスクリプト、継承 Razor 設定と不足入力を検査。 | [スコープ照合][matcher]、[コンパイル入力][dependencies]・[外部 JS 入力][external]、[実収集処理の2変異][context]。TFM は DTO の net9.0→net8.0 を照合。 |
| R11 | LF と CRLF を区別し、サロゲート対・孤立サロゲートの正確な UTF-16LE 指紋を検査。0長・負値・桁あふれ相当・外部ファイルのソース範囲を近在ノードに付け替えない。 | [照合試験][matcher] `SourceUsesExactUtf16Units_IncludingUnpairedSurrogates`。Razor 生成ノードの元位置は LF/CRLF 双方で[実投影試験][generated]。 |
| R12 | 部分解析・回復・不確かな定義、生成元の重複を保留。旧投影再現の例外後にも通常投影を行える。失敗後の再試行が完了したら件数・描画を再構築。 | [照合試験][matcher]と[限定再現試験][legacy]、[WPF smoke][review]。復旧後の元位置確認と移動先なしの場合を含む。[WPF 公開前の12シナリオ][races]・[revision／ファイル公開ガードの製品変異][desktop-controls]。 |
| R13 | 現行の明示 gray と解除を優先し、再 import で旧 mark を復活させない。A→B→A で元の受理先を保持。別入力に束縛された根は正当な反対色を妨げず、両方が有効なら競合。別図 B の未表示時も範囲・件数を更新。 | [実解除][cleared]・[再開][cleared-reopen]・[A/B/A][receipts]・[別図][cross-reopen]・[解除記録変異][r13-control]。受理資格と競合は [WPF 修正前][bound-ui-before]・[修正後][bound-ui-after]、実際に投影された mark/gray の公開順は [修正前][binding-before]・[修正後][binding-after]。 |
| R14 | 未知の版、途中で切れた／スコープ違いの状態、壊れた backup、証跡不正、不明 ID、重複アンカー、null の根・頂点・辺を拒否または保留し、原本と最後の確定状態を維持。 | [保存試験][store-tests]、[照合試験][matcher]、[限定再現試験][legacy]。 |
| R15 | 保存中の置換失敗と古い並行 writer を検出し、原本と最後の v2 を保持。解除後の再保存・再試行に成功。実際の #63 直前 WPF に戻して v1 を解除・再保存し、終了後も v2 と固定原本の全ハッシュが不変。 | [ストアの7試験][storage]、[`98fed4c`の保存変異][r15-control]、[歴史版によるロールバックの実測][receipts]。 |
| R16 | 選択だけの一致で色を付けない。表示 ID が変わったら新 ID を SVG の中心に表示し、不足情報または選択消失時は fit。互換レイアウトのみ旧座標を戻す。SVG の選択、色、元範囲、両件数を検査。 | [照合試験][matcher]、[実 export/import 検査][transfer]、[WebView2 15ケースと製品 SHA][native-result]。[モデルの変異][mutations]と[実表示の変異][desktop-controls]を別々に検出した。 |
| R17 | 図キーが違ってもエディタの位置を独立復元。300行の合成 C# で、実 AvalonEdit の caret 155行16列と縦スクロール 312 DIP を保存・再照合。 | [別の旧保存・スクロール計測][scroll]。6ファイルの caret 検証と同じ試行として二重計上しない。 |

`98fed4c9d3064db436e8c23d3a5eed16e93fcb86` で Flow.Tests は448/448成功。Razor 文脈の関数代入・arrow・閉包再束縛、bind/change・callback、ASI、サーバー側 return、C# のローカル宣言を含むオーバーロード解決・finally と短絡条件を含む15件の言語別試験、switch/case gray・独立入口・図単位件数の3件も別途抽出して再実行した。[単体・回帰試験の実測][units]・[抽出した試験の実測][language]

同じ製品で、描画完了後の WebView2 を照合した15/15ケースと、TCS で照合結果の公開前に操作を挿入した12/12ケースが成功した。公開ガードを外す変異では確定済みの明示 mark がずれ、レイアウト判定を外す変異では正しいノードを選択しても画面中心の照合が失敗した。両変異とも正常版と復原版は成功した。比較器単体では旧固定 fixture の offset・length・根種別・コミット・入力ハッシュに別々の不一致を注入し、5/5を検出した。[WebView2][native-result]・[非同期公開][races]・[`98fed4c`の2変異][desktop-controls]・[比較器の不一致注入][comparator]

照合器の製品変異9件は独立 checkout `b5dea8d` でビルドし、9件全てが対応するアサーションで失敗し、元に戻すと同じ9件が成功した。`98fed4c`までの差分は WPF の1行で、両コミットの Flow.Model ソースは同一である。[各実行の DLL と記録の SHA][mutations]・[照合器の変異手順][matcher-notes]

実 Razor の出力と Edge 158.0.4370.45 の挙動を使う `98fed4c` の RenderOracle は16/16成功。17件の観測結果は前回の実行と一致した。解析意味の独立照合として計測した。[RenderOracle 実測][render]

旧版から WPF で保存・再起動した3言語各2図の内訳は上記の固定 fixture に限られる。暗黙の arrow return はキーワードを含む完全な切片を検証できず、互換性未確認として原本を保持する。[照合器の限界][matcher-notes]

[old]: observed/old-save/observed.json
[baseline]: observed/baseline-save/observed.json
[expected]: expected.csv
[steps]: README.md
[reopen]: observed/reopen.json
[final-reopen]: observed/final-reopen.json
[old-hidden]: observed/old-hidden-save/observed.json
[collision-before]: observed/collision/old-before.json
[collision-after]: observed/collision/old-after.json
[scroll]: observed/source-scroll/observed.json
[matcher-notes]: controls/matcher.md
[mutations]: controls/matcher-results.json
[context]: observed/context-mutations.json
[legacy-control]: controls/legacy-proof.json
[storage]: controls/storage.md
[cleared]: observed/clear-restart/clear.json
[cleared-reopen]: observed/clear-restart/reopen.json
[receipts]: observed/receipt-rebinding-98fed4c.json
[manual]: https://github.com/SSsan-00/csharp-flow-viewer/blob/98c6f3f73179b69f8e3a0de9ad362a8d47a9412c/tools/benchmarks/annotation-migration/probe/ManualConfirmation.cs
[transfer]: https://github.com/SSsan-00/csharp-flow-viewer/blob/98c6f3f73179b69f8e3a0de9ad362a8d47a9412c/tools/benchmarks/annotation-migration/probe/TransferChecks.cs
[native-result]: observed/native-restoration.json
[wpf-log]: observed/wpf-smoke.log
[native-log]: observed/webview2-smoke.log
[review]: ../source-review/ReviewSmoke.cs
[matcher]: ../../../tests/Flow.Tests/AnnotationMatcherTests.cs
[legacy]: ../../../tests/Flow.Tests/LegacyAnnotationRescueTests.cs
[store-tests]: ../../../tests/Flow.Tests/AnnotationStateStoreTests.cs
[snapshot]: ../../../tests/Flow.Tests/ReviewSnapshotTests.cs
[analysis]: ../../../tests/Flow.Tests/AnalysisTests.cs
[dependencies]: ../../../tests/Flow.Tests/AnnotationDependencyTests.cs
[external]: ../../../tests/Flow.Tests/ExternalJavaScriptTests.cs
[generated]: ../../../tests/Flow.Tests/RazorGeneratedIfTests.cs
[language]: observed/language-checks.json
[units]: observed/unit-tests.json
[render]: observed/render-oracle-98fed4c.json
[races]: observed/publication-races.json
[desktop-controls]: controls/desktop-results.json
[footer]: controls/pinned-r07.json
[cross-before]: observed/cross-method/before-fix.json
[cross-clear]: observed/cross-method/clear.json
[cross-reopen]: observed/cross-method/reopen.json
[held-tests]: ../../../tests/Flow.Tests/HeldAnnotationEvidenceTests.cs
[held-before]: observed/held-local/before-fix.json
[held-create]: observed/held-local/create.json
[held-edit]: observed/held-local/edit.json
[held-reopen]: observed/held-local/reopen.json
[held-repeat]: observed/held-local/repeat.json
[held-model]: observed/held-local/pure-model.json
[first-use-before]: observed/first-use-proof/9fe0942.json
[first-use-fixed]: observed/first-use-proof/22dddcb.json
[first-use-final]: observed/first-use-proof/98fed4c.json
[r15-control]: controls/pinned-r15.json
[r13-control]: controls/pinned-r13.json
[binding-before]: observed/bound-order/699abdd.json
[binding-after]: observed/bound-order/67c2e0e.json
[bound-ui-before]: observed/bound-conflict/699abdd.json
[bound-ui-after]: observed/bound-conflict/67c2e0e.json
[bound-control]: controls/bound-conflict.json
[comparator]: controls/comparator.json
