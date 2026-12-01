using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows.Controls;
using Flow.Desktop;
using Flow.Model;

internal static class ClearRestart
{
    public static void CopyCommittedState(string previousV1, string statePath)
    {
        var earlier = Path.GetFullPath(Path.Combine(previousV1, "..", "profile", "file-states", "v2"));
        var target = Path.Combine(Path.GetDirectoryName(statePath)!, "v2");
        CopyV2(earlier, target);
    }

    internal static void CopyV2(string earlier, string target)
    {
        foreach (var file in Directory.EnumerateFiles(earlier, "*.json", SearchOption.AllDirectories))
        {
            var copy = Path.Combine(target, Path.GetRelativePath(earlier, file));
            Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
            File.Copy(file, copy);
        }
    }

    public static async Task<object> CheckAsync(string stage, MainWindow window, int entryId, string key,
        string audit, string original, string statePath, string output, string seeds)
    {
        const BindingFlags members = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
        var type = window.GetType();
        var history = (Dictionary<string, NodeAnnotations>)type.GetField("annotationHistory", members)!.GetValue(window)!;
        var status = (TextBlock)type.GetField("StatusText", members)!.GetValue(window)!;
        var export = Path.Combine(output, "marked-export.json");
        var checks = new List<string>();
        if (stage == "candidate-clear")
        {
            Check("original mark", marked: true, gray: false);
            Call("ExportAnnotationsToFile", key, export);
            Change("gray");
            await Import(original);
            Check("current gray survives importing the old mark", marked: false, gray: true);
            Change("clear");
            Check("clear the current gray", marked: false, gray: false);
        }
        else
        {
            Check("cleared roots stay absent on restart", marked: false, gray: false);
            File.Copy(Path.Combine(seeds, "..", "marked-export.json"), export);
        }
        foreach (var (path, label) in new[] { (original, "v1"), (export, "v2"), (original, "v1 repeat") })
        {
            await Import(path);
            Check("cleared roots stay absent on " + label + " import", marked: false, gray: false);
        }
        if (stage == "candidate-cleared-reopen")
            await TransferChecks.VerifyAsync(window, output);
        var originalBytes = File.ReadAllBytes(original);
        var digest = Convert.ToHexString(SHA256.HashData(originalBytes));
        var archives = Path.Combine(Path.GetDirectoryName(statePath)!, "v2", "originals");
        var backup = Directory.EnumerateFiles(archives, digest + ".json", SearchOption.AllDirectories).Single();
        if (!originalBytes.SequenceEqual(File.ReadAllBytes(statePath)) || !originalBytes.SequenceEqual(File.ReadAllBytes(backup)))
            throw new InvalidDataException("The UI changed the v1 original or its archived bytes.");
        checks.Add("v1 original and archive byte equality");
        return new
        {
            stage, entryId, key, audit, checks,
            originalSha256 = digest,
            exportSha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(export)))
        };

        void Change(string action) => Call("ChangeAnnotation", JsonSerializer.SerializeToElement(new { id = audit, action }));
        void Call(string name, params object[] args) => type.GetMethod(name, members)!.Invoke(window, args);
        async Task Import(string path)
        {
            status.Text = "";
            Call("ImportAnnotationsFromFile", key, path);
            var watch = Stopwatch.StartNew();
            while (!status.Text.StartsWith("注釈の読込結果", StringComparison.Ordinal))
            {
                if (watch.Elapsed > TimeSpan.FromSeconds(60))
                    throw new TimeoutException("Waiting for import to publish: " + status.Text);
                await Task.Delay(10);
            }
        }
        void Check(string operation, bool marked, bool gray)
        {
            var roots = history.GetValueOrDefault(key) ?? new();
            if (!roots.Marked.SetEquals(marked ? [audit] : []) || !roots.GrayRoots.SetEquals(gray ? [audit] : []))
                throw new InvalidDataException(operation + ": mark=[" + string.Join(',', roots.Marked)
                    + "], gray=[" + string.Join(',', roots.GrayRoots) + "]");
            checks.Add(operation);
            Console.WriteLine("PASS " + operation);
        }
    }
}
