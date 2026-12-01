using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

internal sealed record SourceFixture(string Case, string Path, int Lines, string Sha256);

internal static class Fixtures
{
    public const int Seed = 61;
    private const string OfflineNuGet = "<configuration><packageSources><clear /></packageSources></configuration>";

    public static void Generate(string root, bool completeRazor = false)
    {
        if (Directory.Exists(root)) throw new InvalidOperationException("Choose a fresh fixture directory.");
        Directory.CreateDirectory(Path.Combine(root,"Pages"));
        Directory.CreateDirectory(Path.Combine(root,"wwwroot"));
        File.WriteAllText(Path.Combine(root, "NuGet.Config"), OfflineNuGet);
        File.WriteAllText(Path.Combine(root,"Synthetic.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk.Web">
              <PropertyGroup>
                <TargetFramework>net9.0</TargetFramework>
                <OutputType>Library</OutputType>
                <RootNamespace>ReviewFixtures</RootNamespace>
              </PropertyGroup>
            </Project>
            """);
        File.Copy(Path.GetFullPath("global.json"), Path.Combine(root,"global.json"));
        var random=new Random(Seed);
        var manifest=new List<SourceFixture>();
        Write("csharp","Review.cs",Fit(count => CSharp("Review",count),5000),5000);
        Write("razor","Pages/Review.cshtml",Fit(Razor,5000),5000);
        Write("javascript","wwwroot/review.js",Fit(JavaScript,5000),5000);
        Write("small","Small.cs",Fit(count => CSharp("Small",count),150),150);
        Write("giant","Giant.cs","static class Giant {\n    static void Work(int value) {}\n    static void Run(int value) {\n" +
            string.Concat(Enumerable.Range(0, 999).Select(i => $"        if (value > {i}) {{\n            Work(value);\n        }} else {{\n            Work({i});\n        }}\n")) +
            "    }\n}\n",5000);
        File.WriteAllText(Path.Combine(root,"manifest.json"),JsonSerializer.Serialize(manifest,new JsonSerializerOptions { WriteIndented=true }));

        void Write(string name,string relative,string body,int target)
        {
            body=body.Replace("\r\n","\n").TrimEnd()+"\n";
            var lines=body.Count(ch=>ch=='\n');
            if (lines>target || target-lines>120) throw new InvalidDataException($"{name}: generated {lines} meaningful lines; expected {target} ± padding allowance.");
            var comment=relative.EndsWith(".cshtml",StringComparison.Ordinal) ? "@* padding *@\n" : "// padding\n";
            body+=string.Concat(Enumerable.Repeat(comment,target-lines));
            var data=Encoding.UTF8.GetBytes(body);
            File.WriteAllBytes(Path.Combine(root,relative),data);
            manifest.Add(new(name,relative,target,Convert.ToHexString(SHA256.HashData(data))));
        }


        string Fit(Func<int,string> create,int target)
        {
            var head = create(0).Count(ch => ch == '\n');
            var unit = create(1).Count(ch => ch == '\n') - head;
            return create((target - head) / unit);
        }
        string CSharp(string name,int count) => $"static class {name} {{\n    static void Trace(int item, string label) {{}}\n    static void Ignored(int item) {{}}\n" +
            string.Concat(Enumerable.Range(0,count).Select(i => $$"""
                    static int Review{{i:D3}}(int value)
                    {
                        var sum = 0;
                        if (value > {{random.Next(2,20)}})
                        {
                            Trace(value, "very long synthetic condition description for review validation and repeatable offsets");
                            Ignored(value);
                        }
                        else
                        {
                            Trace(0, "negative");
                        }
                        for (var index = 0; index < 4; index++)
                        {
                            if (index == value)
                            {
                                Trace(index, "continue");
                                continue;
                            }
                            sum += Local(index);
                            Trace(sum, "loop");
                        }
                        switch (value % 3)
                        {
                            case 0:
                                Trace(sum, "zero");
                                break;
                            case 1:
                                Trace(sum, "one");
                                break;
                            default:
                                Trace(sum, "other");
                                break;
                        }
                        try
                        {
                            Trace(sum, "try");
                            Ignored(sum);
                        }
                        finally
                        {
                            Trace(sum, "finally");
                        }
                        return Local(sum);
                        int Local(int item)
                        {
                            if (item == 1) Trace(item, "local");
                            return item + 1;
                        }
                    }
                """+"\n")) + "}\n";

        // The original @page intentionally lacks a PageModel. Keep it for partial-analysis
        // and lifetime stress. A regular Razor view exercises the same body with complete input.
        string Razor(int count) => (completeRazor ? "@* Synthetic Razor view *@\n" : "@page\n")
            + "@using System\n<script src=\"~/review.js\"></script>\n" +
            string.Concat(Enumerable.Range(0,count).Select(i => $$"""
                <section id="s{{i:D3}}">
                    <input id="field{{i:D3}}" onchange="view{{i:D3}}(1)" onclick="view{{i:D3}}(2)" />
                    @if (DateTime.UtcNow.Day > {{random.Next(2,20)}})
                    {
                        <text><p>synthetic branch with static text</p></text>
                    }
                    else
                    {
                        @:<p>alternate synthetic branch</p>
                    }
                    @for (var row = 0; row < 3; row++)
                    {
                        <p>Row @row</p>
                    }
                    <script language="javascript">
                        function view{{i:D3}}(value)
                        {
                            let count = 0;
                            if (value > 2)
                            {
                                review{{i:D3}}(value)
                            }
                            else
                            {
                                alert("alternate action")
                            }
                            for (let row = 0; row < 3; row++)
                            {
                                if (row == value) continue;
                                count += row;
                                review{{i:D3}}(row);
                            }
                            let render = review{{i:D3}};
                            if (value === 1)
                            {
                                render = alert;
                                render(count);
                            }
                            else
                            {
                                render(0);
                            }
                            return count;
                        }
                        $("#field{{i:D3}}").bind("change", function (event)
                        {
                            view{{i:D3}}(1);
                        });
                    </script>
                </section>
                """+"\n"));

        string JavaScript(int count) => "function fixtureSink(x, label) { return x; }\n" +
            string.Concat(Enumerable.Range(0,count).Select(i => $$"""
                function review{{i:D3}}(value)
                {
                    let count = 0;
                    if (value > {{random.Next(2,20)}})
                    {
                        fixtureSink(value, "a long and stable synthetic JavaScript label used for review benchmarking")
                    }
                    else
                    {
                        fixtureSink(0, "alternate");
                    }
                    for (let row = 0; row < 7; row++)
                    {
                        if (row == value)
                        {
                            fixtureSink(row, "continue");
                            continue;
                        }
                        count += row;
                        fixtureSink(count, "loop");
                    }
                    switch (value % 3)
                    {
                        case 0:
                            fixtureSink(count, "zero");
                            break;
                        case 1:
                            fixtureSink(count, "one");
                            break;
                        default:
                            fixtureSink(count, "other");
                            break;
                    }
                    let write = fixtureSink;
                    if (value === 1)
                    {
                        write = alert;
                        write(count);
                    }
                    else
                    {
                        write(count, "stable branch");
                    }
                    return count;
                }
                $("#field{{i:D3}}").bind("change", function (event)
                {
                    review{{i:D3}}(1)
                });
                """+"\n"));
    }

    public static SourceFixture Read(string root,string name)
    {
        var config = Path.Combine(root, "NuGet.Config");
        if (!File.Exists(config) || File.ReadAllText(config).Trim() != OfflineNuGet)
            throw new InvalidDataException("Regenerate the isolated synthetic fixture (expected its offline NuGet.Config).");
        var manifest=JsonSerializer.Deserialize<SourceFixture[]>(File.ReadAllText(Path.Combine(root,"manifest.json")))!;
        var fixture=manifest.Single(item=>item.Case==name);
        var bytes=File.ReadAllBytes(Path.Combine(root,fixture.Path));
        if (Convert.ToHexString(SHA256.HashData(bytes))!=fixture.Sha256 ||
            bytes.Count(b=>b=='\n')!=fixture.Lines)
            throw new InvalidDataException("Synthetic source differs from its manifest.");
        return fixture;
    }
}
