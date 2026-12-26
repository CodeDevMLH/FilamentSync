using BambuMan.Shared.Managers;
using BambuMan.Shared.Resolvers;
using BambuMan.Shared.Services;
using BambuMan.UI.LocalInventory;
using BambuMan.UI.Logs;
using BambuMan.UI.Main;
using BambuMan.UI.Scan;
using BambuMan.UI.Settings;
using BarcodeScanning;
using CommunityToolkit.Maui;
using Microsoft.Extensions.Logging;
using Serilog;
using Serilog.Events;

namespace BambuMan
{
    public static class MauiProgram
    {
        public static MauiApp CreateMauiApp()
        {
#if ANDROID
            MainApplication.InitBuildVersion();
            MainApplication.SetupSerilog();
#endif
            var builder = MauiApp.CreateBuilder();

            builder
                .UseMauiApp<App>()
                .UseMauiCommunityToolkit(options =>
                {
                    options.SetShouldSuppressExceptionsInBehaviors(true);
                    options.SetShouldSuppressExceptionsInConverters(true);
                })
                .UseBarcodeScanning()
                .ConfigureFonts(fonts =>
                {
                    fonts.AddFont("OpenSans-Regular.ttf", "OpenSansRegular");
                    fonts.AddFont("OpenSans-Semibold.ttf", "OpenSansSemibold");
                });

            var services = builder.Services;

            services.AddMauiBlazorWebView();
#if DEBUG
            services.AddBlazorWebViewDeveloperTools();
#endif

            AddUi(services);
            AddServices(services);

#if ANDROID
            MainApplication.SetupImplementations(services);
#endif

#if DEBUG
            builder.Logging.AddDebug();
#endif
            builder.Logging.AddSerilog(Log.Logger, dispose: true);

            var app = builder.Build();

            AppContainer.Services = app.Services;

            return app;
        }

        private static void AddUi(IServiceCollection services)
        {
            // The scan page state outlives the page: Blazor rebuilds pages on every navigation.
            services.AddSingleton<MainPageViewModel>();
            services.AddSingleton<ScannerService>();

            services.AddTransient<SettingsPageViewModel>();
            services.AddTransient<LogsPageViewModel>();
            services.AddTransient<ScanPage>();
            services.AddTransient<LocalInventoryPageViewModel>();

            services.AddSingleton<AppNavigation>();
            services.AddSingleton<ToastService>();
            services.AddSingleton<QrScanService>();

            services.AddHttpClient();
        }

        private static void AddServices(IServiceCollection services)
        {
            services.AddSingleton<LogService>();
            services.AddSingleton<TagApiService>();

            services.AddSingleton<IFilamentOverrideService>(sp =>
            {
                var service = new FilamentOverrideService(sp.GetRequiredService<TagApiService>(), sp.GetRequiredService<ILogger<FilamentOverrideService>>())
                {
                    CacheDirectory = FileSystem.AppDataDirectory
                };

                // Read the cached set eagerly so an offline launch still gets the newest overrides we've seen.
                service.LoadCache();

                return service;
            });

            services.AddSingleton<ILocalInventoryStore>(_ => new LocalInventoryStore { Directory = FileSystem.AppDataDirectory });
            services.AddSingleton<FilamentCatalogService>(sp => new FilamentCatalogService(sp.GetRequiredService<IHttpClientFactory>().CreateClient())
            {
                CacheDirectory = FileSystem.AppDataDirectory
            });

            services.AddSingleton<SpoolmanManager>();
            services.AddSingleton<BambuddyManager>();
            services.AddSingleton<NoBackendManager>();
            services.AddSingleton<BaseManager>(sp => sp.GetRequiredService<SpoolmanManager>());
            services.AddSingleton<BaseManager>(sp => sp.GetRequiredService<BambuddyManager>());
            services.AddSingleton<BaseManager>(sp => sp.GetRequiredService<NoBackendManager>());
            services.AddSingleton<IInventoryBackendResolver, InventoryBackendResolver>();
            services.AddSingleton<InventoryService>();
        }

        public static void SetupSerilog(LoggerConfiguration loggerConfiguration, string? version, string? packageName)
        {
            loggerConfiguration = loggerConfiguration
                .Enrich.WithProperty("PackageName", packageName)
                .Enrich.WithProperty("Version", version)
                .Enrich.FromGlobalLogContext()
                .Filter.ByExcluding(e => e.Properties.TryGetValue("SourceContext", out var value) && value.ToString().Contains("Microsoft.Maui.Controls.Xaml.Diagnostics.BindingDiagnostics"))
                .Filter.ByExcluding(e => e.Properties.TryGetValue("SourceContext", out var value) && value.ToString().Contains("Microsoft.Maui.Controls.Platform.AlertManager"))
                .Filter.ByExcluding(e => e.Exception?.Message.Contains("Font asset not found") ?? false)
                .Filter.ByExcluding(e => e.Level == LogEventLevel.Warning && e.Properties.TryGetValue("SourceContext", out var ctx) && ctx.ToString().Contains("SpoolmanManager"));

            Log.Logger = loggerConfiguration.CreateLogger();
        }
    }
}
