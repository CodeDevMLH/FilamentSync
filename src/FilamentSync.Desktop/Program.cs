using BambuMan.Shared.Interfaces;
using BambuMan.Shared.Managers;
using BambuMan.Shared.Resolvers;
using BambuMan.Shared.Services;
using FilamentSync.Desktop.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Photino.Blazor;

namespace FilamentSync.Desktop;

public static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        // Ensure Photino.Blazor always resolves wwwroot/ regardless of shortcut or CLI working directory
        if (!string.IsNullOrWhiteSpace(AppContext.BaseDirectory) && Directory.Exists(AppContext.BaseDirectory))
            Directory.SetCurrentDirectory(AppContext.BaseDirectory);

        var appBuilder = PhotinoBlazorAppBuilder.CreateDefault(args);

        appBuilder.Services.AddLogging(logging => logging.SetMinimumLevel(Microsoft.Extensions.Logging.LogLevel.Information));
        appBuilder.Services.AddHttpClient();

        var settingsService = new DesktopSettingsService();
        appBuilder.Services.AddSingleton(settingsService);
        appBuilder.Services.AddSingleton<DesktopToastService>();
        appBuilder.Services.AddSingleton<PcscNfcReader>();
        appBuilder.Services.AddSingleton<TagApiService>();

        appBuilder.Services.AddSingleton<IFilamentOverrideService>(sp =>
        {
            var svc = new FilamentOverrideService(
                sp.GetRequiredService<TagApiService>(),
                sp.GetRequiredService<ILogger<FilamentOverrideService>>())
            {
                CacheDirectory = settingsService.DataDirectory
            };
            svc.LoadCache();
            return svc;
        });

        appBuilder.Services.AddSingleton<ILocalInventoryStore>(_ => new LocalInventoryStore
        {
            Directory = settingsService.DataDirectory
        });

        appBuilder.Services.AddSingleton(sp => new FilamentCatalogService(sp.GetRequiredService<IHttpClientFactory>().CreateClient())
        {
            CacheDirectory = settingsService.DataDirectory
        });

        appBuilder.Services.AddSingleton<SpoolmanManager>();
        appBuilder.Services.AddSingleton<BambuddyManager>();
        appBuilder.Services.AddSingleton<NoBackendManager>();
        appBuilder.Services.AddSingleton<BaseManager>(sp => sp.GetRequiredService<SpoolmanManager>());
        appBuilder.Services.AddSingleton<BaseManager>(sp => sp.GetRequiredService<BambuddyManager>());
        appBuilder.Services.AddSingleton<BaseManager>(sp => sp.GetRequiredService<NoBackendManager>());
        appBuilder.Services.AddSingleton<IInventoryBackendResolver, InventoryBackendResolver>();
        appBuilder.Services.AddSingleton<DesktopScannerService>();

        appBuilder.RootComponents.Add<App>("app");

        var app = appBuilder.Build();

        app.MainWindow
            .SetTitle("FilamentSync")
            .SetSize(1120, 780)
            .SetMinSize(640, 520)
            .Center();

        var iconFile = OperatingSystem.IsWindows() ? "filamentsync.ico" : "logo.png";
        var iconPath = Path.Combine(AppContext.BaseDirectory, iconFile);
        if (File.Exists(iconPath)) app.MainWindow.SetIconFile(iconPath);

        AppDomain.CurrentDomain.UnhandledException += (_, error) =>
            Console.Error.WriteLine($"Unhandled exception: {error.ExceptionObject}");

        var scanner = app.Services.GetRequiredService<DesktopScannerService>();
        _ = Task.Run(() => scanner.InitializeAsync());

        app.Run();
        scanner.Dispose();
    }
}
