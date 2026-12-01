using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Razor.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Fixture = Flow.RenderOracle.Program;

namespace Flow.RenderOracle.Tests;

internal sealed record Observation(string Path, string Source, string Html,
    string Script, string[] Before, string[] After, string[] Registrations);

internal static class RenderOracle
{
    // HTTP から取得した本文をそのまま Edge へ渡すための仮想 URL。
    // Route.FulfillAsync で応答するので、このドメインへの実通信は行わない。
    private const string DocumentUrl = "http://flow-oracle.invalid/";

    // jQuery そのものではなく、今回の固定形式 bind("change", handler) だけの代替。
    // 生成 JS とは別に注入し、製品の解析入力には混ぜない。
    private const string LegacyBindStub = """
        window.oracleRegistrations = [];
        window.$ = window.jQuery = function(selector) {
            const element = document.querySelector(selector);
            if (!element) throw new Error("Oracle selector not found: " + selector);
            return { bind: function(eventName, handler) {
                if (eventName !== "change" || typeof handler !== "function")
                    throw new Error("Unsupported synthetic bind");
                element.addEventListener(eventName, handler);
                window.oracleRegistrations.push(selector + ":" + eventName + ":" + handler.name);
            } };
        };
        """;

    public static async Task<Observation> ObserveAsync(TestContext test, string pageName, string query,
        string action, bool legacyBind = false)
    {
        Assert.IsTrue(OperatingSystem.IsWindows(), "Razor render oracle requires Windows and Microsoft Edge.");
        Assert.AreEqual(9, Environment.Version.Major, "Razor render oracle requires .NET 9.");
        // 許可リストにより、任意の業務ソースや任意 URL を実行しない。
        Assert.IsTrue(pageName is "Branches" or "Loops" or "UnsafeAsi" or "Rebind" or "Legacy" or "DynamicBindings" or "LineOutput" or "RawLineOutput");
        var path = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,
            "OracleSources", pageName + ".cshtml"));
        var bytes = await File.ReadAllBytesAsync(path);
        var source = new UTF8Encoding(false, true).GetString(bytes);
        var hash = Convert.ToHexString(SHA256.HashData(bytes));
        var compiled = new RazorCompiledItemLoader().LoadItems(typeof(Fixture).Assembly)
            .Single(item => item.Identifier == $"/Pages/{pageName}.cshtml");
        var checksum = compiled.GetChecksumMetadata().Single(item => item.Identifier == compiled.Identifier);
        var compiledHash = checksum.ChecksumAlgorithm.ToUpperInvariant() switch
        {
            "SHA256" => hash,
            "SHA1" => Convert.ToHexString(SHA1.HashData(bytes)),
            var algorithm => throw new InvalidDataException($"Unknown Razor checksum: {algorithm}")
        };
        Assert.AreEqual(checksum.Checksum.ToUpperInvariant(), compiledHash, "Compiled Razor vs analyzer input mismatch.");
        Assert.AreEqual(pageName == "Loops", source.Contains('\r'), "The fixture line endings changed.");
        var folder = Directory.CreateDirectory(Path.Combine(test.TestRunResultsDirectory!,
            "razor-oracle", Guid.NewGuid().ToString("N"))).FullName;
        async Task Save(string name, byte[] data)
        {
            var file = Path.Combine(folder, name);
            await File.WriteAllBytesAsync(file, data);
            test.AddResultFile(file);
        }
        await Save(pageName + ".cshtml", bytes);
        test.WriteLine($"{pageName}{query}; SHA256={hash}; Razor {checksum.ChecksumAlgorithm}={compiledHash} (compiled Razor and original input)");

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = timeout.Token;
        await using var app = Fixture.CreateApp();
        await app.StartAsync(ct);
        try
        {
            var addresses = app.Services.GetRequiredService<IServer>().Features
                .Get<IServerAddressesFeature>()?.Addresses;
            var origin = new Uri(addresses!.Single());
            Assert.IsTrue(origin.IsLoopback);
            using var handler = new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false };
            using var client = new HttpClient(handler) { BaseAddress = origin };
            using var response = await client.GetAsync("/" + pageName + query, ct);
            response.EnsureSuccessStatusCode();
            Assert.AreEqual("text/html", response.Content.Headers.ContentType?.MediaType);
            Assert.AreEqual("utf-8", response.Content.Headers.ContentType?.CharSet?.ToLowerInvariant());
            var htmlBytes = await response.Content.ReadAsByteArrayAsync(ct);
            var html = Encoding.UTF8.GetString(htmlBytes);
            Assert.IsFalse(string.IsNullOrWhiteSpace(html));
            await Save("rendered.html", htmlBytes);

            // アプリの静的解析器とは異なる本物の Chromium/Edge エンジンで実行。
            // ブラウザーが利用できない場合はテスト失敗。成功や Skip に置き換えない。
            using var playwright = await Playwright.CreateAsync().WaitAsync(ct);
            await using var browser = await playwright.Chromium.LaunchAsync(new()
            {
                Channel = "msedge", Headless = true, Timeout = 20_000,
                Args = ["--disable-background-networking", "--disable-component-update", "--disable-sync",
                    "--host-resolver-rules=MAP * ~NOTFOUND", "--proxy-server=http://127.0.0.1:9"]
            }).WaitAsync(ct);
            await using var context = await browser.NewContextAsync(new()
            {
                ServiceWorkers = ServiceWorkerPolicy.Block, AcceptDownloads = false
            }).WaitAsync(ct);
            var errors = new ConcurrentQueue<string>();
            var page = await context.NewPageAsync().WaitAsync(ct);
            page.SetDefaultTimeout(10_000);
            page.SetDefaultNavigationTimeout(10_000);
            page.PageError += (_, error) => errors.Enqueue(error);
            // HTTP の実レンダリング結果を再構築・補正せず、そのままブラウザーへ。
            await context.RouteAsync("**/*", route => route.Request.Url == DocumentUrl
                ? route.FulfillAsync(new()
                {
                    Status = 200, ContentType = "text/html; charset=utf-8", BodyBytes = htmlBytes,
                    Headers = new Dictionary<string, string>
                    {
                        ["Content-Security-Policy"] = "default-src 'none'; script-src 'unsafe-inline'; connect-src 'none'"
                    }
                })
                : route.AbortAsync()).WaitAsync(ct);
            if (legacyBind) await page.AddInitScriptAsync(LegacyBindStub).WaitAsync(ct);
            var navigation = await page.GotoAsync(DocumentUrl, new() { WaitUntil = WaitUntilState.Load }).WaitAsync(ct);
            Assert.IsNotNull(navigation);
            Assert.AreEqual(200, navigation.Status);
            var script = await page.Locator("script").AllTextContentsAsync().WaitAsync(ct);
            Assert.AreEqual(1, script.Count, "合成ページは script を1個だけ持つこと");
            await Save("rendered.js", Encoding.UTF8.GetBytes(script.Single()));
            var registrations = await page.EvaluateAsync<string[]>("""
                () => [...(window.oracleRegistrations ?? []),
                    ...(typeof document.querySelector("#native")?.onchange === "function" ? ["#native:change"] : [])]
                """).WaitAsync(ct);
            var before = await page.EvaluateAsync<string[]>("() => window.trace.slice()").WaitAsync(ct);
            var after = await page.EvaluateAsync<string[]>(action).WaitAsync(ct);
            var report = new
            {
                Page = pageName, Query = query, Edge = browser.Version, Runtime = Environment.Version.ToString(),
                Os = System.Runtime.InteropServices.RuntimeInformation.OSDescription, SourceSha256 = hash,
                Registrations = registrations, Before = before, After = after, Errors = errors.ToArray()
            };
            var trace = JsonSerializer.SerializeToUtf8Bytes(report, new JsonSerializerOptions { WriteIndented = true });
            await Save("trace.json", trace);
            test.WriteLine(Encoding.UTF8.GetString(trace));
            Assert.AreEqual(0, errors.Count, string.Join(Environment.NewLine, errors));
            return new(path, source, html, script.Single(), before, after, registrations);
        }
        finally
        {
            using var stopTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await app.StopAsync(stopTimeout.Token);
        }
    }
}
