using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows.Documents;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using Flow.Analysis;
using Flow.Mermaid;
using Flow.Model;
using ICSharpCode.AvalonEdit.Search;
using Microsoft.Win32;

namespace Flow.Desktop;

public partial class MainWindow : Window
{
    private const int MaxPreviewNodes = 650;
    private const int MaxPreviewEdges = 1000;
    private const int MaxPreviewCharacters = 380_000;
    private readonly PreviewHost preview;
    private readonly CancellationTokenSource lifetime = new();
    private readonly Stack<(ProjectFile File, int Method, string Node, RazorSourceFile? Razor, JavaScriptSourceFile? Script, DefinitionView View)> history = new();
    private readonly List<string> diagnostics = [];
    private ProjectSession? project;
    private SourceFile? source;
    private readonly Dictionary<ProjectFile, SourceFile> csharpSources = new();
    private readonly BoundedCache<(object Source, string? ScriptPath, int Entry), PreparedFlow> flowCache =
        new(FlowCacheWeight.Capacity, FlowCacheWeight.Budget);
    private RazorSourceFile? razorSource;
    private JavaScriptSourceFile? javaScriptSource;
    private WebSourceFile? webSource;
    private ProjectFile? currentFile;
    private FlowDiagram? diagram;
    private Dictionary<string, FlowNode> nodes = [];
    private string? path;
    private string? mermaid;
    private MethodEntry? method;
    private FlowNode? selectedNode;
    private bool dark;
    private bool busy;
    private bool ready;
    private bool rendered;
    private string? renderedLayout;
    private bool showList;
    private bool previewUnavailable;
    private bool closed;
    private readonly SearchPanel sourceSearch;
    private string? diagramSearch;
    private bool restoreDiagramSearch;
    private int version;
    private int diagramRevision;
    private (int Version, long Started)? previewTiming;
    private CallExclusions excludedCalls = new([]);

    private IReadOnlyList<MethodEntry> CurrentEntries => source?.Methods ?? razorSource?.Entries ?? javaScriptSource?.Entries ?? [];
    private bool HasSource => source is not null || razorSource is not null || javaScriptSource is not null || webSource is not null;

    public MainWindow()
    {
        InitializeComponent();
        PreviousUnannotatedButton.Content = NavigationArrow.Create(PreviousUnannotatedButton, next: false);
        NextUnannotatedButton.Content = NavigationArrow.Create(NextUnannotatedButton, next: true);
        sourceSearch = SourceSearch.Install(Editor);
        Editor.TextArea.SelectionChanged += (_, _) => SetOccurrenceSelection(null);
        Editor.TextChanged += (_, _) => SetOccurrenceSelection(null);
        InstallSourceFolding();
        Editor.TextArea.AddHandler(MouseLeftButtonDownEvent, new MouseButtonEventHandler(EditorPressed), true);
        Editor.TextArea.AddHandler(MouseLeftButtonUpEvent, new MouseButtonEventHandler(EditorClicked), true);
        dark = Theme.Read();
        ApplyTheme();
        preview = new PreviewHost(Web);
        preview.Message += OnPreviewMessage;
        Loaded += StartPreview;
        Loaded += RestoreProject;
        Closing += (_, _) => { SaveFileState(); SaveProjectState(); };
        Closed += CloseViewer;
        SetBusy(false);
        try { excludedCalls = TraceSettings.Read(TraceSettings.SettingsPath); }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            SetStatus("保存した追跡設定を読み込めません。追跡設定から内容を確認してください。", attention: true);
        }
    }

    private async void StartPreview(object sender, RoutedEventArgs args)
    {
        Loaded -= StartPreview;
        try
        {
            await preview.InitializeAsync(lifetime.Token);
            if (closed || previewUnavailable) return;
            ready = true;
            UpdateSurface();
            RequestRender();
        }
        catch (Microsoft.Web.WebView2.Core.WebView2RuntimeNotFoundException) when (!closed)
        {
            SetPreviewUnavailable("WebView2 Evergreen Runtime x64 が見つかりません。ノード一覧と Mermaid 出力は利用できます。");
        }
        catch (Exception error) when (!closed)
        {
            SetPreviewUnavailable($"WebView2 プレビューを起動できません（{error.GetType().Name} / 0x{error.HResult:X8}）。ノード一覧と Mermaid 出力は利用できます。");
        }
        catch (Exception) when (closed) { }
    }

    private void CloseViewer(object? sender, EventArgs args)
    {
        closed = true;
        sourceReview?.Cancel();
        lifetime.Cancel();
        project?.Dispose();
        preview.Close();
    }

    private void SetPreviewUnavailable(string message)
    {
        previewUnavailable = true;
        if (diagram is not null) showList = true;
        RefreshDiagnostics();
        if (!diagnostics.Contains(message)) diagnostics.Add(message);
        DiagnosticsBox.Visibility = Visibility.Visible;
        UpdateDiagnosticList();
        UpdateSurface();
    }

    private async void OpenProject(object? sender, RoutedEventArgs args)
    {
        if (busy) return;
        var dialog = new OpenFileDialog { Title = "C# プロジェクトを開く", Filter = "C# プロジェクト (*.csproj)|*.csproj", CheckFileExists = true };
        if (dialog.ShowDialog(this) != true) return;
        await OpenProjectAsync(dialog.FileName);
    }

    private async void ReloadProject(object sender, RoutedEventArgs args)
    {
        if (busy || path is null) return;
        await ChangeProjectAsync(path, project?.Options, currentFile?.Path, reload: true);
    }

    private async void ProjectOptionsChanged(object sender, SelectionChangedEventArgs args)
    {
        if (busy || path is null || SettingsBox.SelectedItem is not ProjectOptions options) return;
        await ChangeProjectAsync(path, options, currentFile?.Path, inspect: false);
    }

    private async void FileChanged(object sender, SelectionChangedEventArgs args)
    {
        if (busy || project is null || FilesBox.SelectedItem is not ProjectFile file || file == currentFile) return;
        await LoadFileAsync(file);
    }

    private async Task LoadFileAsync(ProjectFile file)
    {
        var loading = file.IsRazor ? "Razor ページを解析中…"
            : file.IsJavaScript ? "JavaScript の宣言と参照を解析中…"
            : file.IsWebSource ? "HTML/CSS ソースを読み込み中…"
            : "コンパイルとセマンティックモデルを取得中…";
        var statePath = GetFileStatePath(file);
        var applied = await RunOperationAsync(loading, async token =>
        {
            var loaded = await ReadNavigationSourceAsync(file, null, null, token);
            OpenedAnnotations? annotations;
            using (FlowTiming.Log.Measure("read-file-annotations"))
                annotations = await Task.Run(() => ReadFileAnnotations(statePath), token);
            var state = annotations?.View;
            var entry = state is null ? null : FindSavedMethod(loaded.Entries, state);
            entry ??= file.IsRazor || file.IsJavaScript ? loaded.Entries.FirstOrDefault() : null;
            PreparedFlow? flow;
            using (FlowTiming.Log.Measure("prepare-file-graph"))
                flow = entry is null ? null : await PrepareFlowAsync(loaded, entry.Id, token);
            return (Prepared: new PreparedNavigation(loaded, entry, flow), State: state, Annotations: annotations);
        }, result =>
        {
            ResetFile();
            using (FlowTiming.Log.Measure("apply-selected-file"))
                ApplySelectedFile(file, result.Prepared, statePath, result.State, result.Annotations);
            SaveProjectState();
        }, "ソースを解析できません。", "file");
        if (!applied && !closed)
            RestoreSelection(() => FilesBox.SelectedItem = currentFile);
    }

    private void RestoreSelection(Action restore)
    {
        // WPF raises SelectionChanged synchronously when restoring the previous item.
        var wasBusy = busy;
        busy = true;
        try { restore(); }
        finally { busy = wasBusy; }
    }

    private void ApplySelectedFile(ProjectFile file, PreparedNavigation prepared, string statePath, FileViewState? state,
        OpenedAnnotations? annotations)
    {
        FilesBox.SelectedItem = file;
        ApplyLoadedFileState(file, prepared.Source, statePath, state, annotations);
        if (prepared.Entry is { } entry && prepared.Flow is { } flow)
        {
            MethodsBox.SelectedItem = entry;
            MethodsBox.ScrollIntoView(entry);
            ApplyFlow(entry, flow, restored: state);
        }
        else if (state is not null)
            RestoreFileState(state);
    }

    private void ApplyLoadedFile(ProjectFile file, LoadedSource loaded, string statePath, FileViewState? state)
        => ApplyLoadedFileState(file, loaded, statePath, state, ReadFileAnnotations(statePath));

    private void ApplyLoadedFileState(ProjectFile file, LoadedSource loaded, string statePath, FileViewState? state,
        OpenedAnnotations? annotations)
    {
        (source, razorSource, javaScriptSource, webSource) = loaded;
        currentFile = file;
        Editor.Text = loaded.Text;
        sourceGuides.WebBrackets = loaded.WebGuides;
        SetSourceBrackets(loaded.Brackets, loaded.TagPairs, state?.SourceFolds);
        ApplyFileState(statePath, annotations);
        RestoreCallReview(statePath, loaded, annotations);
        SourceTitle.Text = file.Label;
        SourceTitle.ToolTip = file.Label;
        UpdateSourcePresentation();
        MethodsBox.ItemsSource = CurrentEntries;
        CollectionViewSource.GetDefaultView(MethodsBox.ItemsSource).Filter =
            entry => entry is MethodEntry item && item.ToString().Contains(Filter.Text.Trim(), StringComparison.OrdinalIgnoreCase);
        UpdateMethodCount();
        RefreshDiagnostics();
        if (file.IsWebSource)
            SetState("ソース表示のみ", "HTML/CSS はソースだけを表示します。");
        else SetState(CurrentEntries.Count > 0 ? "解析対象を選択" : "解析対象が見つかりません",
            CurrentEntries.Count > 0 ? "左の一覧で解析対象を選ぶと、フローを表示します。"
                : "ほかのファイルを選ぶか、構成と診断を確認してください。");
        var partial = loaded.Notices.Any(IsPartial);
        SetStatus(partial ? "部分解析 · 診断で解析範囲を確認できます。" : "ソースの読み込み完了", attention: partial);
        StartSourceReview(file, loaded);
        if (annotations is null || annotations.Unreadable)
            SetStatus("保存した注釈の一部を読み込めません。元の記録を保持しています。", true);
    }

    private async void MethodChanged(object sender, SelectionChangedEventArgs args)
    {
        if (busy || MethodsBox.SelectedItem is not MethodEntry entry) return;
        await AnalyzeMethodAsync(entry, clearHistory: true);
    }

    private async void EditTraceSettings(object sender, RoutedEventArgs args)
    {
        if (busy) return;
        var dialog = new TraceSettingsDialog(this, excludedCalls);
        if (dialog.ShowDialog() != true) return;
        SaveFileState();
        annotationHistory.Clear();
        callReviews.Clear();
        activeAnchors = null;
        excludedCalls = dialog.ExcludedCalls;
        ResetSourceAnnotations();
        flowCache.Clear();
        if (currentFile is { } file) StartSourceReview(file, new LoadedSource(source, razorSource, javaScriptSource, webSource));
        if (method is { } current)
            await AnalyzeMethodAsync(current);
        else
            SetStatus("追跡設定を保存しました。");
    }

    private async Task AnalyzeMethodAsync(MethodEntry entry, string? returnTo = null, bool clearHistory = false, bool keepSourceSelection = false)
    {
        if (!HasSource) return;
        var loaded = new LoadedSource(source, razorSource, javaScriptSource, webSource);
        var applied = await RunOperationAsync("フローを解析中…",
            token => PrepareFlowAsync(loaded, entry.Id, token), flow =>
            {
                if (clearHistory && method?.Id != entry.Id) history.Clear();
                if (!MethodsBox.Items.Contains(entry)) Filter.Clear();
                MethodsBox.SelectedItem = entry;
                MethodsBox.ScrollIntoView(entry);
                ApplyFlow(entry, flow, returnTo, keepSourceSelection: keepSourceSelection);
            }, "フロー図を取得できません。", "method");
        if (!applied && !closed)
            RestoreSelection(() => MethodsBox.SelectedItem = method);
    }

    private void ApplyFlow(MethodEntry entry, PreparedFlow flow, string? returnTo = null, FileViewState? restored = null, bool keepSourceSelection = false)
    {
        ResetDiagram();
        method = entry;
        FlowTitle.Text = entry.Signature;
        FlowTitle.ToolTip = entry.Signature;
        if (keepSourceSelection)
            ShowSourceLine(Editor.TextArea.Caret.Line);
        else
            NavigateSource(entry.NavigationSource with { Length = 0 });
        var result = flow.Graph;
        diagram = result;
        nodes = result.Nodes.ToDictionary(node => node.Id);
        NodesBox.ItemsSource = result.Nodes;
        mermaid = flow.Mermaid;
        UpdateAnnotationKey();
        UpdateDiagramReviewCount();
        showList = previewUnavailable;
        SetState("フロー図を取得できません", "診断を確認するか、別の解析対象を選んでください。");
        RefreshDiagnostics();
        UpdateSurface();
        if (returnTo is not null && nodes.TryGetValue(returnTo, out var caller))
            JumpToPreviewNode(caller, navigateSource: true);
        if (restored is not null)
            RestoreFileState(restored);
        RequestRender();
        ShowAnnotations();
        SetStatus(result.IsPartial ? "部分解析 · 診断を確認してください。"
            : $"{result.Nodes.Count:N0} ノード  /  {result.Edges.Count:N0} 遷移" +
                (source is not null ? "  ·  単純な代入値は図から省略"
                    : razorSource is not null ? "  ·  画面イベントと送信先" : ""), result.IsPartial);
    }

    private void ResetProject()
    {
        ResetFile();
        project?.Dispose();
        project = null;
        csharpSources.Clear();
        flowCache.Clear();
        FilesBox.ItemsSource = null;
        FileCount.Text = "対象ファイル";
    }

    private void ResetFile(bool preserveHistory = false)
    {
        var saved = SaveFileState();
        if (!preserveHistory) callReviews.Clear();
        else if (saved) RememberCallReview();
        fileStatePath = null;
        annotationFiles = null;
        annotationHistory.Clear();
        ResetSourceAnnotations();
        source = null;
        razorSource = null;
        javaScriptSource = null;
        webSource = null;
        sourceGuides.WebBrackets = [];
        currentFile = null;
        MethodsBox.ItemsSource = null;
        MethodCount.Text = "メソッド";
        Filter.Clear();
        if (!preserveHistory) history.Clear();
        SetSourceBrackets([], [], null);
        Editor.Clear();
        GoToPanel.Visibility = Visibility.Collapsed;
        SourceTitle.Text = "ソース";
        SourceTitle.ToolTip = null;
        SourceLocation.Text = "—";
        UpdateSourcePresentation();
        ResetDiagram();
        RefreshDiagnostics();
    }

    private void ResetDiagram()
    {
        ++version;
        ++diagramRevision;
        diagramSearch = null;
        restoreDiagramSearch = false;
        if (navigationMenu is { } menu) menu.IsOpen = false;
        navigationMenu = null;
        callerSearch = null;
        BackButton.ToolTip = "今の処理の呼び出し元へ移動 (Alt+←)";
        ZoomLabel.Text = "—";
        diagram = null;
        method = null;
        mermaid = null;
        AnnotationKey = null;
        UpdateDiagramReviewCount();
        viewport = null;
        nodes.Clear();
        NodesBox.ItemsSource = null;
        selectedNode = null;
        rendered = false;
        pendingNodeCenter = false;
        fitAfterRender = false;
        renderedLayout = null;
        activeAnchors = null;
        grayCalculation = null;
        markCalculation = null;
        ShowDefinitionView(DefinitionView.Direct);
        ClearDeclarationCandidates();
        NodeLabel.Text = "ノードを選ぶとソース行へ移動";
        NodeLabel.ToolTip = null;
        NavigationStatus.Text = "";
        NavigationStatus.Visibility = Visibility.Collapsed;
        FollowButton.ToolTip = "呼び出しノードを選択してください。";
        FlowTitle.Text = "制御フロー";
        FlowTitle.ToolTip = null;
        UpdateSurface();
    }

    private void FileFilterChanged(object sender, TextChangedEventArgs args)
    {
        if (FilesBox?.ItemsSource is not { } files) return;
        CollectionViewSource.GetDefaultView(files).Refresh();
        UpdateFileCount();
    }

    private void UpdateFileCount() =>
        FileCount.Text = $"対象ファイル  ·  {FilesBox.Items.Count:N0} / {project?.Files.Count ?? 0:N0}";

    private void FilterChanged(object sender, TextChangedEventArgs args)
    {
        if (MethodsBox?.ItemsSource is not { } entries) return;
        var retained = MethodsBox.SelectedItem;
        var view = CollectionViewSource.GetDefaultView(entries);
        view.Refresh();
        if (retained is not null && view.Contains(retained))
            MethodsBox.SelectedItem = retained;
        UpdateMethodCount();
    }

    private void UpdateMethodCount() => MethodCount.Text =
        $"{EntryTypeLabel}  ·  {MethodsBox.Items.Count:N0} / {CurrentEntries.Count:N0}";

    private void NodeChanged(object sender, SelectionChangedEventArgs args)
    {
        if (!selectingFromSource && NodesBox.SelectedItem is FlowNode node)
            SelectNode(node);
    }

    private void SelectNode(FlowNode node, bool navigateSource = true)
    {
        selectedNode = node;
        NodeLabel.Text = node.Label + (node.IsReachable ? "" : "  ·  到達不能");
        var navigation = NavigationHint(node);
        NodeLabel.ToolTip = $"{NodeLabel.Text}\n{navigation}";
        FollowButton.ToolTip = navigation;
        NavigationStatus.Text = CanFollow(node) && DefinitionPath(node) is { } targetPath
            ? $"{(node.IsDefinitionCandidate ? "部分解析の定義候補" : node.TargetMethod is null ? "宣言のみ" : "定義")}: {Path.GetFileName(targetPath)}"
            : navigation;
        NavigationStatus.ToolTip = navigation;
        NavigationStatus.Visibility = Visibility.Visible;
        if (navigateSource && node.Source is { } range) NavigateSource(range);
        FollowButton.IsEnabled = !busy && CanFollow(node);
    }

    private void NavigateSource(SourceRange location)
    {
        if (!IsCurrentSource(location)) return;
        var offset = Math.Clamp(location.Offset, 0, Editor.Document.TextLength);
        var length = Math.Clamp(location.Length, 0, Editor.Document.TextLength - offset);
        var position = Editor.Document.GetLocation(offset);
        RevealSourceOffset(offset);
        Editor.Select(offset, length);
        Editor.ScrollTo(position.Line, position.Column);
        ShowSourceLine(position.Line);
    }

    private void ShowSourceLine(int line) =>
        SourceLocation.Text = $"L{line}  /  {Editor.LineCount:N0} 行";

    private async void Follow(object sender, RoutedEventArgs args) => await FollowSelectedAsync();

    private async Task FollowSelectedAsync()
    {
        if (busy || selectedNode is not { } caller || !CanFollow(caller)) return;
        var options = AvailableTargets(caller).ToArray();
        if (options.Length > 1)
        {
            ShowNavigationChoices(FollowButton, options, option => $"{option.Label}  ·  {Path.GetFileName(option.FilePath)}",
                option => FollowTargetAsync(caller with { TargetMethod = option.Method, TargetFilePath = option.FilePath }));
            return;
        }
        if (options.Length == 1)
            caller = caller with { TargetMethod = options[0].Method, TargetFilePath = options[0].FilePath };
        await FollowTargetAsync(caller);
    }

    private async Task FollowTargetAsync(FlowNode caller)
    {
        if (busy || selectedNode?.Id != caller.Id || method is not { } entry || currentFile is not { } file
            || FindTargetFile(caller) is not { } targetFile) return;
        var origin = (file, entry.Id, caller.Id, razorSource, javaScriptSource, definitionView);
        if (caller.TargetMethod is not { } target)
        {
            await NavigateDeclarationAsync(targetFile, caller.TargetDeclaration!, caller, () => history.Push(origin));
            return;
        }
        if (targetFile == file && target == entry.Id)
        {
            history.Push(origin);
            NavigateSource(entry.NavigationSource with { Length = 0 });
            if (diagram?.Nodes.FirstOrDefault(node => node.Kind == NodeKind.Start) is { } start)
                JumpToPreviewNode(start, navigateSource: false, keepList: true);
            SetStatus("同じメソッドの開始位置へ移動しました。");
            SetBusy(false);
            return;
        }
        await NavigateEntryAsync(targetFile, target, razorContext: razorSource, jsContext: javaScriptSource,
            commitHistory: () => history.Push(origin));
    }

    private async void Back(object? sender, RoutedEventArgs args) => await FindOrReturnToCallerAsync();

    private void Copy(object sender, RoutedEventArgs args)
    {
        if (mermaid is null) return;
        try { Clipboard.SetText(mermaid); SetStatus("Mermaid をクリップボードにコピーしました。"); }
        catch (ExternalException) { SetStatus("クリップボードを使用できません。時間をおいて再試行してください。", true); }
    }

    private void Save(object sender, RoutedEventArgs args)
    {
        if (mermaid is null) return;
        var dialog = new SaveFileDialog
        {
            Filter = "Mermaid (*.mmd)|*.mmd", DefaultExt = ".mmd", AddExtension = true, FileName = "flow.mmd",
            Title = "Mermaid 図を保存"
        };
        if (dialog.ShowDialog(this) != true) return;
        try { File.WriteAllText(dialog.FileName, mermaid); SetStatus("Mermaid 図を保存しました。"); }
        catch (IOException) { SetStatus("保存できません。保存先のファイルと空き容量を確認してください。", true); }
        catch (UnauthorizedAccessException) { SetStatus("保存先への書き込み権限を確認してください。", true); }
    }

    private void ToggleTheme(object sender, RoutedEventArgs args)
    {
        dark = !dark;
        ApplyTheme();
        if (!Theme.Save(dark)) SetStatus("テーマ設定を保存できません。", true);
        if (rendered && !previewUnavailable && diagram is { } graph && UseLargeLayout(graph))
            preview.Send(new { type = "theme", version, theme = dark ? "dark" : "light" });
        else
            RequestRender(preserveViewport: true);
    }

    private void ApplyTheme()
    {
        Theme.Apply(this, Editor, dark, currentFile switch
        {
            { IsRazor: true } or { IsHtml: true } => "HTML",
            { IsCss: true } => "CSS",
            { IsJavaScript: true } => "JavaScript",
            _ => "C#"
        });
        var transformers = Editor.TextArea.TextView.LineTransformers;
        transformers.Remove(editorAnnotations);
        editorAnnotations.Dark = dark;
        sourceGuides.Dark = dark;
        transformers.Add(editorAnnotations);
        Editor.TextArea.TextView.Redraw();
        ThemeButton.Content = dark ? "◐  ダーク" : "☼  ライト";
    }

    private void OnPreviewMessage(string type, JsonElement value, int requestVersion)
    {
        if (closed) return;
        if (type == "process-error")
        {
            SetPreviewUnavailable("WebView2 のプロセスを利用できません。再起動後に再試行できます。");
            return;
        }
        if (requestVersion != version) return;
        switch (type)
        {
            case "viewport" when value.Deserialize<PreviewViewport>() is { IsValid: true } saved:
                viewport = saved;
                break;
            case "viewport-interaction":
                ++viewportInteraction;
                break;
            case "zoom":
                ZoomLabel.Text = $"{value.GetDouble():0.###}%";
                break;
            case "node" when value.GetString() is { } id && nodes.TryGetValue(id, out var node):
                SelectNode(node);
                break;
            case "back":
                Back(this, new RoutedEventArgs());
                break;
            case "annotate" when rendered:
                ChangeAnnotation(value);
                break;
            case "search-query" when rendered && value.ValueKind == JsonValueKind.String:
                diagramSearch = SearchText(value.GetString());
                restoreDiagramSearch = false;
                break;
            case "error":
                showList = true;
                rendered = false;
                UpdateSurface();
                diagnostics.Add("Mermaid プレビューの描画に失敗しました。ノード一覧と出力を利用できます。");
                UpdateDiagnosticList();
                SetStatus("Mermaid の描画に失敗しました。", true);
                break;
            case "rendered":
                if (previewTiming is { } timing && timing.Version == requestVersion)
                {
                    FlowTiming.Log.Record("preview-ready", timing.Started, requestVersion);
                    previewTiming = null;
                }
                rendered = true;
                renderedLayout = value.ValueKind == JsonValueKind.String ? value.GetString() : null;
                UpdateSurface();
                if (selectedNode is { } selected)
                    preview.Send(new { type = "select", id = selected.Id, center = pendingNodeCenter });
                else if (fitAfterRender) preview.Send(new { type = "fit" });
                fitAfterRender = false;
                pendingNodeCenter = false;
                ShowAnnotations();
                RestorePreviewSearch();
                break;
        }
    }

    private async void RequestRender(bool preserveViewport = false)
    {
        if (!ready || previewUnavailable || mermaid is null || diagram is not { } graph) return;
        var useMermaid = !UseLargeLayout(graph);
        var light = !dark;
        var revision = diagramRevision;
        var savedViewport = viewport;
        var restoredSelection = selectedNode?.Id;
        var requestVersion = ++version;
        var token = lifetime.Token;
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        previewTiming = (requestVersion, started);
        rendered = false;
        UpdateSurface();
        try
        {
            var json = await Task.Run(() => JsonSerializer.Serialize(new
            {
                type = "render", version = requestVersion,
                text = useMermaid ? MermaidWriter.Write(graph, light: light, includeSourceLines: false, token: token) : null,
                preserveViewport, diagramRevision = revision, viewport = savedViewport,
                expectedLayout = useMermaid ? "mermaid" : "large", restoredSelection,
                theme = light ? "light" : "dark",
                nodes = graph.Nodes.Select(node => new
                {
                    id = node.Id, label = node.Label, kind = node.Kind.ToString().ToLowerInvariant(), reachable = node.IsReachable
                }),
                edges = graph.Edges.Select(edge => new
                {
                    from = edge.From, to = edge.To, label = edge.Label, reachable = edge.IsReachable
                })
            }), token);
            if (!closed && !previewUnavailable && requestVersion == version)
            {
                FlowTiming.Log.Record("preview-payload", started, requestVersion);
                preview.SendJson(json);
            }
        }
        catch (Exception)
        {
            if (!closed && !previewUnavailable && requestVersion == version)
                SetPreviewUnavailable("プレビューを準備できません。ノード一覧と Mermaid 出力は利用できます。");
        }
    }

    private bool UseLargeLayout(FlowDiagram graph) => IsLargeLayout(graph, mermaid);
    private static bool IsLargeLayout(FlowDiagram graph, string? text) => graph.Nodes.Count > MaxPreviewNodes
        || graph.Edges.Count > MaxPreviewEdges || text?.Length > MaxPreviewCharacters;

    private void ToggleList(object sender, RoutedEventArgs args)
    {
        showList = !showList;
        UpdateSurface();
        if (showList && selectedNode is { } node)
        {
            NodesBox.SelectedItem = node;
            NodesBox.ScrollIntoView(node);
        }
        else if (selectedNode is { } selected)
            preview.Send(new { type = "select", id = selected.Id, center = true });
    }

    private void FindInPreview(object sender, RoutedEventArgs args)
    {
        if (!rendered) return;
        showList = false;
        UpdateSurface();
        Web.Focus();
        preview.Send(new { type = "search" });
    }

    private void Fit(object sender, RoutedEventArgs args)
    {
        ++viewportInteraction;
        preview.Send(new { type = "fit" });
    }
    private void Zoom(object sender, RoutedEventArgs args)
    {
        ++viewportInteraction;
        preview.Send(new { type = "zoom", factor = sender == ZoomIn ? 1.18 : 1 / 1.18 });
    }

    private void SetBusy(bool value)
    {
        busy = value;
        OpenButton.IsEnabled = !value;
        ReloadButton.IsEnabled = !value && path is not null;
        TraceSettingsButton.IsEnabled = !value;
        SettingsBox.IsEnabled = !value && SettingsBox.Items.Count > 1;
        BrowserPane.IsEnabled = !value;
        OpenCandidateButton.IsEnabled = !value && CandidateBox.SelectedItem is ImplementationCandidate;
        CandidateBox.IsEnabled = !value;
        UpdateSurface();
    }

    private void UpdateSurface()
    {
        var hasGraph = mermaid is not null;
        var webVisible = hasGraph && ready && !showList && !previewUnavailable;
        var listVisible = hasGraph && (showList || !ready || previewUnavailable);
        EmptyState.Visibility = !webVisible && !listVisible ? Visibility.Visible : Visibility.Collapsed;
        // The composition control needs a layout pass to initialize before it can signal readiness.
        PreviewSurface.Opacity = webVisible ? 1 : 0;
        PreviewSurface.IsHitTestVisible = Web.Focusable = webVisible && rendered;
        NodesBox.Visibility = listVisible ? Visibility.Visible : Visibility.Collapsed;
        CopyButton.IsEnabled = SaveButton.IsEnabled = hasGraph && !busy;
        CancelOperationButton.Visibility = operationCancellation is null ? Visibility.Collapsed : Visibility.Visible;
        CancelOperationButton.IsEnabled = operationCancellation is { IsCancellationRequested: false };
        BackButton.IsEnabled = !busy && CanFindCaller;
        FollowButton.IsEnabled = !busy && selectedNode is { } node && CanFollow(node);
        JumpBracketButton.IsEnabled = !busy && sourceBrackets.Count > 0;
        PreviousUnannotatedButton.IsEnabled = NextUnannotatedButton.IsEnabled = !busy && CurrentEntries.Count > 0;
        ListButton.Content = showList ? "図" : "一覧";
        ListButton.IsEnabled = hasGraph && ready && !previewUnavailable;
        AnnotationsButton.IsEnabled = !busy && hasGraph;
        PreviewSearchButton.IsEnabled = webVisible && rendered;
        ZoomIn.IsEnabled = ZoomOut.IsEnabled = FitButton.IsEnabled = webVisible && rendered;
    }

    private void SetState(string title, string help)
    {
        EmptyTitle.Text = title;
        EmptyHelp.Text = help;
        UpdateSurface();
    }

    private void SetStatus(string message, bool attention = false)
    {
        StatusText.Text = message;
        StatusDot.SetResourceReference(TextBlock.ForegroundProperty, attention ? "WarningBrush" : "GoodBrush");
    }

    private static bool IsPartial(string notice) => notice.StartsWith("解析は部分的", StringComparison.Ordinal);

    private void RefreshDiagnostics()
    {
        var previewIssue = diagnostics.FirstOrDefault(text => text.StartsWith("WebView2", StringComparison.Ordinal));
        diagnostics.Clear();
        if (project is not null) diagnostics.AddRange(project.Notices);
        if (source is not null) diagnostics.AddRange(source.Notices);
        if (razorSource is not null) diagnostics.AddRange(razorSource.Notices);
        if (javaScriptSource is not null) diagnostics.AddRange(javaScriptSource.Notices);
        if (diagram is not null) diagnostics.AddRange(diagram.Notices);
        if (previewIssue is not null) diagnostics.Add(previewIssue);
        if (diagram is { } graph && UseLargeLayout(graph))
            diagnostics.Add("大きな図を軽量レイアウトで表示します。全体の Mermaid は .mmd に保存できます。");
        UpdateDiagnosticList();
    }

    private void UpdateDiagnosticList()
    {
        DiagnosticsBox.ItemsSource = diagnostics.Distinct().ToArray();
        DiagnosticButton.Content = $"診断  ·  {DiagnosticsBox.Items.Count}";
    }

    private void ShowLicenses(object sender, RoutedEventArgs args)
    {
        const string prefix = "Notices.";
        var assembly = typeof(MainWindow).Assembly;
        var choices = new ComboBox { Margin = new Thickness(0, 0, 0, 8),
            ItemsSource = assembly.GetManifestResourceNames().Where(name => name.StartsWith(prefix, StringComparison.Ordinal))
                .Select(name => name[prefix.Length..]).Order(StringComparer.Ordinal).ToArray() };
        var text = new RichTextBox { IsReadOnly = true, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        text.SetResourceReference(BackgroundProperty, "CanvasBrush");
        text.SetResourceReference(ForegroundProperty, "TextBrush");
        var panel = new DockPanel { Margin = new Thickness(12) };
        DockPanel.SetDock(choices, Dock.Top);
        panel.Children.Add(choices);
        panel.Children.Add(text);
        var window = new Window { Owner = this, Title = "ライセンスと第三者通知", Width = 730, Height = 540,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Content = panel };
        foreach (var key in Resources.Keys)
            window.Resources[key] = Resources[key];
        window.SetResourceReference(BackgroundProperty, "WindowBrush");
        choices.SelectionChanged += (_, _) =>
        {
            if (choices.SelectedItem is not string item) return;
            using var stream = assembly.GetManifestResourceStream(prefix + item)!;
            text.Document.Blocks.Clear();
            var document = new TextRange(text.Document.ContentStart, text.Document.ContentEnd);
            if (item.EndsWith(".rtf", StringComparison.Ordinal))
                document.Load(stream, DataFormats.Rtf);
            else
            {
                using var reader = new StreamReader(stream);
                document.Text = reader.ReadToEnd();
            }
            text.ScrollToHome();
        };
        choices.SelectedItem = "THIRD-PARTY-NOTICES.md";
        window.ShowDialog();
    }

    private void ToggleDiagnostics(object sender, RoutedEventArgs args) =>
        DiagnosticsBox.Visibility = DiagnosticsBox.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;

    protected override void OnPreviewKeyDown(KeyEventArgs args)
    {
        if (args.Key == Key.Escape && operationCancellation is not null)
        {
            args.Handled = true;
            CancelOperation(this, args);
            return;
        }

        if (args.Key == Key.O && Keyboard.Modifiers == ModifierKeys.Control)
        {
            args.Handled = true;
            OpenProject(this, args);
        }
        else if (args.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control && Web.IsKeyboardFocusWithin)
        {
            args.Handled = true;
            FindInPreview(this, args);
        }
        else if (args.Key == Key.G && Keyboard.Modifiers == ModifierKeys.Control
            && (Editor.IsKeyboardFocusWithin || GoToPanel.IsKeyboardFocusWithin))
        {
            args.Handled = true;
            OpenGoToLine();
        }
        else if (args.Key == Key.OemCloseBrackets && Keyboard.Modifiers == ModifierKeys.Control
            && Editor.IsKeyboardFocusWithin && JumpBracketButton.IsEnabled)
        {
            args.Handled = true;
            JumpToMatchingBracket();
        }
        else if (args.Key == Key.F12 && Keyboard.Modifiers == ModifierKeys.None && FollowButton.IsEnabled)
        {
            args.Handled = true;
            Follow(this, args);
        }
        else if (args.SystemKey == Key.Left && Keyboard.Modifiers == ModifierKeys.Alt)
        {
            args.Handled = true;
            Back(this, args);
        }
        base.OnPreviewKeyDown(args);
    }
}
