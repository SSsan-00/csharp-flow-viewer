using System.Collections;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Flow.Analysis;
using Flow.Desktop;
using Flow.Model;

internal static class Program
{
    private const BindingFlags Members = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private static readonly Type WindowType = typeof(MainWindow);
    private static readonly string[] Cases = ["csharp", "razor", "javascript"];
    private static string FileName(int id) => (id % 3) switch
    {
        0 => $"Lifetime{id:D2}.cs",
        1 => $"Pages/Lifetime{id:D2}.cshtml",
        _ => $"wwwroot/lifetime{id:D2}.js"
    };

    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            if (args is ["generate", var path])
            {
                Fixtures.Generate(path);
                var originals = Cases.Select(kind => Fixtures.Read(path, kind)).ToArray();
                for (int id = 0; id < 21; id++)
                {
                    var source = File.ReadAllText(Path.Combine(path, originals[id % 3].Path));
                    if (id % 3 == 0) source = source.Replace("static class Review {", $"static class Lifetime{id:D2} {{", StringComparison.Ordinal);
                    if (source.Count(ch => ch == '\n') != 5000) throw new InvalidDataException("Expected a 5000-line source.");
                    File.WriteAllText(Path.Combine(path, FileName(id)), source);
                }
                return 0;
            }
            if (args is not ["run", var root, var output, var sha, var sdk]) throw new ArgumentException("Use Run.ps1");
            IsolatedViewer.Redirect(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(output))!, "viewer-data"));
            var assembly = WindowType.Assembly;
            var info = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            if (!(info?.Contains(sha, StringComparison.OrdinalIgnoreCase) ?? false))
                throw new InvalidDataException($"Assembly '{info}' does not identify requested revision {sha}.");
            using var log = new StreamWriter(new FileStream(output, FileMode.CreateNew, FileAccess.Write, FileShare.Read)) { AutoFlush = true };
            void Write(object value) => log.WriteLine(JsonSerializer.Serialize(value));
            Write(new { phase = "host", sha, sdk, info, assemblySha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(assembly.Location))),
                framework = RuntimeInformation.FrameworkDescription, os = RuntimeInformation.OSDescription, processors = Environment.ProcessorCount,
                serverGC = GCSettings.IsServerGC, gcLatency = GCSettings.LatencyMode.ToString(), start = DateTimeOffset.UtcNow,
                files = Enumerable.Range(0,21).Select(i => new { path = FileName(i), sha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Path.Combine(root,FileName(i))))) }) });
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            app.Resources.MergedDictionaries.Add(new ResourceDictionary
                { Source = new Uri($"pack://application:,,,/{assembly.GetName().Name};component/Styles.xaml") });
            var dispatcher = Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
            var frame = new DispatcherFrame();
            Task task = Exercise(root, Write);
            _ = task.ContinueWith(_ => dispatcher.BeginInvoke((Action)(() => frame.Continue = false)), TaskScheduler.Default);
            Dispatcher.PushFrame(frame);
            task.GetAwaiter().GetResult();
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
    }

    private static object? Prop(object owner, string name) => owner.GetType().GetProperty(name, Members)!.GetValue(owner);
    private static object? Field(object owner, string name) => owner.GetType().GetField(name, Members)!.GetValue(owner);
    private static void Set(object owner, string name, object? val) => owner.GetType().GetField(name, Members)!.SetValue(owner,val);
    private static object? Call(object owner, string name, params object?[] args) => owner.GetType().GetMethod(name, Members)!.Invoke(owner, args);
    private static Task Idle() => Dispatcher.CurrentDispatcher.InvokeAsync(() => {}, DispatcherPriority.ApplicationIdle).Task;
    private static void Collect()
    {
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking:true, compacting:true);
        GC.WaitForPendingFinalizers();
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking:true, compacting:true);
    }

    private static async Task Exercise(string root, Action<object> write)
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromMinutes(35));
        var ct = stop.Token;
        using var project = await ProjectLoader.OpenAsync(Path.Combine(root,"Synthetic.csproj"),new("Release","net9.0"),ct);
        var files = Enumerable.Range(0,21).Select(i => project.Files.Single(f => f.Path.Equals(Path.GetFullPath(FileName(i),root),StringComparison.OrdinalIgnoreCase))).ToArray();
        var w = new MainWindow();
        foreach (var startup in new[] { "StartPreview", "RestoreProject" })
            w.Loaded -= (RoutedEventHandler)WindowType.GetMethod(startup, Members)!.CreateDelegate(typeof(RoutedEventHandler),w);
        Set(w,"previewUnavailable",true);
        Set(w,"project",project);
        Set(w,"path",Path.Combine(root,"Synthetic.csproj"));
        var reviews = new List<WeakReference>();
        var anchorProjections = new List<WeakReference>();
        var inflight = new List<Task>();
        var importer = WindowType.GetMethod("ImportAnnotationsFromFile",Members);
        int started = 0, livePeak = 0, annotations = 0, imports = 0, settings = 0, interruptions = 0, reacquired = 0, aba = 0;
        object Review() => Field(w,"sourceReview")!;
        void Observe()
        {
            inflight.RemoveAll(t => t.IsCompleted);
            if (Review() is { } r && Prop(r,"Snapshot") is { } snapshot && Prop(snapshot,"Task") is Task t && !t.IsCompleted && !inflight.Contains(t))
            {
                inflight.Add(t);
                started++;
            }
            livePeak = Math.Max(livePeak, inflight.Count);
        }
        async Task Ready()
        {
            while ((bool)Field(w,"busy")! || (bool)Prop(Review(),"Updating")!)
            {
                ct.ThrowIfCancellationRequested();
                await Task.Delay(3,ct);
            }
            await Idle();
            var work = Prop(Review(),"Snapshot");
            if (work == null || Prop(work,"Task") is not Task { IsCompletedSuccessfully:true })
                throw new InvalidOperationException("Missing completed file snapshot.");
            Observe();
        }
        async Task Open(int id)
        {
            var file = files[id];
            object loaded = await Read(file);
            Call(w,"ResetFile",false);
            var statePath = (string)Call(w,"GetFileStatePath",file)!;
            Call(w,"ApplyLoadedFile",file,loaded,statePath,null);
            reviews.Add(new(Review()));
            Observe();
        }
        async Task<object> Read(ProjectFile f)
        {
            var task = (Task)Call(w,"ReadNavigationSourceAsync",f,null,null,ct)!;
            await task;
            return Prop(task,"Result")!;
        }
        void ResetTracking(ProjectFile file, object loaded)
        {
            Set(w,"excludedCalls",new CallExclusions(settings % 2 == 0 ? ["Ignored"] : []));
            Call(w,"ResetSourceAnnotations");
            Call(Field(w,"flowCache")!,"Clear");
            Call(w,"StartSourceReview",file,loaded);
            settings++;
            reviews.Add(new(Review()));
            Observe();
        }
        async Task Edit()
        {
            var entries = ((IEnumerable)Prop(Prop(Review(),"Loaded")!,"Entries")!).Cast<MethodEntry>();
            var counts = (IDictionary)Prop(Review(),"Entries")!;
            var entry = entries.First(e => ((FlowNode[])Prop(Prop(counts[e.Id]!,"Sites")!,"Candidates")!).Length>=2);
            var nodes = (FlowNode[])Prop(Prop(counts[entry.Id]!,"Sites")!,"Candidates")!;
            ((ListBox)Field(w,"MethodsBox")!).SelectedItem = entry;
            await Ready();
            var key = (string)Prop(w,"AnnotationKey")!;
            var id = nodes[0].Id;
            foreach (var action in new[]{"mark","clear"})
            {
                Call(w,"ChangeAnnotation",JsonSerializer.SerializeToElement(new {id,action}));
                Observe();
                await Ready();
                var state = ((Dictionary<string,NodeAnnotations>)Field(w,"annotationHistory")!)[key];
                if (state.Marked.Contains(id) != (action=="mark")) throw new InvalidOperationException("Annotation transition was not applied.");
                annotations++;
            }
            // The cleared root has a durable edit receipt. Import an untouched second root.
            id = nodes[1].Id;
            // Exercise the import's validated-state transition without displaying an OS file dialog.
            var json = JsonSerializer.Serialize(new { Version=1, Diagram=key, Annotations=new NodeAnnotations { GrayRoots=[id] } });
            if (importer is not null)
            {
                var path = Path.Combine(root,"synthetic-import.json");
                File.WriteAllText(path,json);
                importer.Invoke(w,[key,path]);
            }
            else ApplyBaselineImport();
            void ApplyBaselineImport()
            {
            var import = JsonSerializer.Deserialize(json,WindowType.GetNestedType("AnnotationFile",BindingFlags.NonPublic)!)!;
            if (!Equals(key,Prop(import,"Diagram")) || !(bool)((IDictionary)Field(w,"nodes")!).Contains(id)) throw new InvalidDataException("Import preconditions not met.");
            ((Dictionary<string,NodeAnnotations>)Field(w,"annotationHistory")!)[key] = (NodeAnnotations)Prop(import,"Annotations")!;
            Call(w,"InvalidateUnannotatedEntry",key);
            Call(w,"ShowAnnotations");
            }
            Observe();
            await Ready();
            if (!((Dictionary<string,NodeAnnotations>)Field(w,"annotationHistory")!)[key].GrayRoots.Contains(id)) throw new InvalidDataException("Import state lost.");
            imports++;
            if (WindowType.GetField("activeAnchors", Members)?.GetValue(w) is { } active)
                anchorProjections.Add(new(active));
        }

        using var process = Process.GetCurrentProcess();
        var watch = Stopwatch.StartNew();
        void Sample(int visit, int file, string phase)
        {
            Observe();
            process.Refresh();
            write(new {phase, visit, file, elapsedMs=watch.Elapsed.TotalMilliseconds,
                managedBytes=GC.GetTotalMemory(false), allocatedBytes=GC.GetTotalAllocatedBytes(true),
                workingSet=process.WorkingSet64, privateBytes=process.PrivateMemorySize64, cpuMs=process.TotalProcessorTime.TotalMilliseconds,
                gc=Enumerable.Range(0,3).Select(GC.CollectionCount), observedPending=inflight.Count, observedPendingPeak=livePeak,
                reviews=reviews.Count, reviewRefsAlive=reviews.Count(r=>r.IsAlive), flowCacheCount=((IDictionary)Field(Field(w,"flowCache")!,"entries")!).Count,
                csharpSources=((IDictionary)Field(w,"csharpSources")!).Count });
        }
        // Do not pin old analyses: this key contains a SourceFile; only inspect it through a weak reference.
        WeakReference? witness = null;
        WeakReference? oldPrepared = null;
        int witnessId = -1;
        object? FindPrepared(object? identity, int id)
        {
            if (identity == null || id < 0) return null;
            var entries = (IDictionary)Field(Field(w,"flowCache")!,"entries")!;
            foreach (DictionaryEntry kv in entries)
                if (kv.Key is ITuple k && ReferenceEquals(k[0],identity) && (int)k[2]! == id)
                    return Prop(Prop(kv.Value!,"Value")!,"Value");
            return null;
        }
        void Remember()
        {
            var identity=Prop(Prop(Review(),"Loaded")!,"Identity")!;
            var cache=(IDictionary)Field(Field(w,"flowCache")!,"entries")!;
            var k=cache.Keys.Cast<ITuple>().First(it => ReferenceEquals(it[0],identity));
            witnessId=(int)k[2]!;
            witness=new(identity);
            oldPrepared=new(FindPrepared(identity,witnessId)!);
        }
        async Task ProveReanalysis(int file)
        {
            // The previous visit verified eviction before this file was reopened.
            var loaded = Prop(Review(),"Loaded")!;
            var task = (Task)Call(w,"PrepareFlowAsync",loaded,witnessId,ct)!;
            await task;
            var result = Prop(task,"Result")!;
            if (ReferenceEquals(result,oldPrepared!.Target) || !ReferenceEquals(FindPrepared(Prop(loaded,"Identity"),witnessId),result))
                throw new InvalidOperationException($"Entry {file}/{witnessId} not reanalysed and cached.");
            reacquired++;
        }
        try
        {
            var sequence = new[] {0,1,0}.Concat(Enumerable.Range(0,105).Select(i=> (i+1)%21)).ToArray();
            for(int visit=0;visit<sequence.Length;visit++)
            {
                int id=sequence[visit];
                await Open(id);
                if (visit > 3 && visit%23==1)
                {
                    if (!inflight.Any(t=>!t.IsCompleted)) throw new InvalidOperationException("Interrupt must occur during analysis.");
                    var token=(CancellationToken)Prop(Review(),"Token")!;
                    Call(w,"ResetFile",false);
                    if (!token.IsCancellationRequested) throw new InvalidOperationException("Superseded review not cancelled.");
                    await Open(id);
                    interruptions++;
                }
                await Ready();
                if (visit is 0 or 1 or 4) MeasureIndex(Review(),files[id],write);
                if (visit==2) { aba++; Remember(); }
                // Test the witness just before the revisit rebuild rather than after automatic restoration of its cache key.
                if (visit==22 && id==20 && FindPrepared(witness!.Target,witnessId)!=null)
                    throw new InvalidOperationException("First graph remained cached after 20 file switches.");
                if (visit==23 && id==0) await ProveReanalysis(id);
                if (visit%23==7) await Edit();
                if (visit>23 && visit%23==11) { ResetTracking(files[id],Prop(Review(),"Loaded")!); await Ready(); }
                Sample(visit,id,"settled");
                if ((visit+1)%21==0)
                {
                    await Idle();
                    Collect();
                    Sample(visit,id,"afterFullGC");
                }
            }
            Set(w,"fileStatePath",null);
            Call(w,"ResetFile",false);
            for(int round=0;round<3;round++) { await Idle(); await Task.Delay(10,ct); Collect(); Sample(sequence.Length,-1,"retiredFullGC"); }
            if (reacquired==0 || livePeak==0 || inflight.Any(t=>!t.IsCompleted)) throw new InvalidOperationException("Missing eviction or unsettled aggregate task.");
            if (oldPrepared!.IsAlive || anchorProjections.Any(reference => reference.IsAlive) || reviews.Any(reference => reference.IsAlive))
                throw new InvalidOperationException("A retired diagram, annotation projection or file review remained live.");
            write(new {phase="complete",opens=sequence.Length,switches=sequence.Length-1,distinct=files.Length,aba,
                annotations,imports,importScope=importer is null ? "emulated post-validation transition" : "actual JSON import without OS file picker",settings,interruptions,reacquired,observedStartedPending=started,observedPeak=livePeak,lastAlive=reviews.Count(r=>r.IsAlive),
                oldPreparedAlive=oldPrepared.IsAlive, anchorProjections=anchorProjections.Count, anchorProjectionsAlive=anchorProjections.Count(reference => reference.IsAlive)});
        }
        finally
        {
            Set(w,"fileStatePath",null);
            Set(w,"project",null); // owned by this probe, and no project session state to persist
            w.Close();
        }
    }

    // Separate the immutable aggregate from per-entry graphs, cache, WPF and source buffers.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void MeasureIndex(object review, ProjectFile file, Action<object> write)
    {
        var navigation=WindowType.Assembly.GetType("Flow.Desktop.UnannotatedNodeNavigation",true)!;
        var rowType=navigation.GetNestedType("ReviewEntry",BindingFlags.NonPublic)!;
        var build=navigation.GetMethod("BuildSnapshot",BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Static)!;
        var ready=(IDictionary)Prop(review,"Entries")!;
        var entries=((IEnumerable)Prop(Prop(review,"Loaded")!,"Entries")!).Cast<MethodEntry>().ToArray();
        var rows=Array.CreateInstance(rowType,entries.Length);
        for(int i=0;i<entries.Length;i++)
            rows.SetValue(Activator.CreateInstance(rowType,[entries[i].Id,entries[i].Source,Prop(ready[entries[i].Id]!,"Sites")]),i);
        object?[] args=[rows,false,file.IsJavaScript || file.IsRazor,CancellationToken.None];
        _=build.Invoke(null,args); // warm reflection and JIT
        object[] copies=new object[12];
        Collect();
        long before=GC.GetTotalMemory(false);
        var start=GC.GetAllocatedBytesForCurrentThread();
        for(int i=0;i<copies.Length;i++) copies[i]=build.Invoke(null,args)!;
        long allocated=GC.GetAllocatedBytesForCurrentThread()-start;
        Collect();
        long live=GC.GetTotalMemory(false)-before;
        var targets=(Array)Prop(copies[0],"Targets")!;
        write(new {phase="isolatedIndex",file=file.Label,entries=entries.Length,targets=targets.Length,copies=copies.Length,
            allocatedBytesPerBuild=allocated/copies.Length,retainedHeapDeltaPerCopy=live/copies.Length});
        GC.KeepAlive(copies);
        GC.KeepAlive(rows);
    }
}
