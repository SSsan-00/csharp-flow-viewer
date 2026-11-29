using System.Net;
using System.Xml.Linq;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.Repositories;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.DependencyInjection;

namespace Flow.RenderOracle;

// 合成ページだけを提供するテスト用 ASP.NET Core アプリ。
// 製品アセンブリには依存しない。外部アドレスに公開しない。
public static class Program
{
    public static WebApplication CreateApp()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ApplicationName = typeof(Program).Assembly.GetName().Name,
            ContentRootPath = AppContext.BaseDirectory,
            EnvironmentName = "Production",
            Args = []
        });
        // Kestrel の環境別設定から別の endpoint を追加しない。
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.Configure(new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build(), reloadOnChange: false);
            // ポート 0 により OS が空きポートを割り当てる。
            options.Listen(IPAddress.Loopback, 0);
        });
        builder.Services.AddDataProtection();
        builder.Services.Configure<KeyManagementOptions>(options => options.XmlRepository = new MemoryKeys());
        builder.Services.AddRazorPages();
        var app = builder.Build();
        app.MapRazorPages();
        return app;
    }

    public static async Task Main() => await CreateApp().RunAsync();

    // The hosted key manager preloads its repository even when no request uses a key.
    private sealed class MemoryKeys : IXmlRepository
    {
        private readonly List<XElement> keys = [];

        public IReadOnlyCollection<XElement> GetAllElements()
        {
            lock (keys) return keys.Select(key => new XElement(key)).ToArray();
        }

        public void StoreElement(XElement element, string friendlyName)
        {
            lock (keys) keys.Add(new XElement(element));
        }
    }
}

public sealed class OracleModel : PageModel
{
    [BindProperty(SupportsGet = true)]
    public bool ShowActions { get; set; }

    [BindProperty(SupportsGet = true)]
    public int Count { get; set; }
}
