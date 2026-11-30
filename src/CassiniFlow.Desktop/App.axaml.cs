using System;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using CassiniFlow.Desktop.Localization;
using CassiniFlow.Desktop.Services;
using CassiniFlow.Desktop.Theme;
using CassiniFlow.Desktop.ViewModels;
using CassiniFlow.Desktop.Views;
using CassiniFlow.Application.UseCases;
using CassiniFlow.Domain.Localization;
using CassiniFlow.Domain.Ports.Inbound;
using CassiniFlow.Domain.Ports.Outbound;
using CassiniFlow.Domain.Services;
using CassiniFlow.Infrastructure.Adapters;
using CassiniFlow.Infrastructure.Factories;
using CassiniFlow.Infrastructure.Serialization;
using Microsoft.Extensions.DependencyInjection;

namespace CassiniFlow.Desktop;

public partial class App : Avalonia.Application
{
    public static IServiceProvider Services { get; private set; } = null!;

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        var services = new ServiceCollection();
        ConfigureServices(services);
        Services = services.BuildServiceProvider();

        var localization = Services.GetRequiredService<IAstroLocalization>();
        var userSettings = Services.GetRequiredService<IUserSettingsService>();
        var themeService = Services.GetRequiredService<IThemeService>();

        Loc.Localization = localization;
        Loc.UserSettings = userSettings;
        Loc.LoadSettings();
        themeService.Initialize();

        AppDomain.CurrentDomain.UnhandledException += (s, e) =>
        {
            if (e.ExceptionObject is Exception ex)
            {
                var error = CassiniFlowErrorExplainer.Explain(ex, Loc.Localization);
                try
                {
                    Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                    {
                        if ((ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow?.DataContext is MainWindowViewModel vm)
                        {
                            vm.ShowError(error);
                        }
                    });
                }
                catch { }
            }
        };

        TaskScheduler.UnobservedTaskException += (s, e) =>
        {
            var error = CassiniFlowErrorExplainer.Explain(e.Exception, Loc.Localization);
            try
            {
                Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    if (Services?.GetService<MainWindowViewModel>() is { } vm)
                    {
                        vm.ShowError(error);
                    }
                });
            }
            catch { }
            e.SetObserved();
        };

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var vm = Services.GetRequiredService<MainWindowViewModel>();
            string? liveVideoArg = null;
            bool liveAutoStart = false;
            var args = desktop.Args ?? [];
            for (int i = 0; i < args.Length; i++)
            {
                if (string.Equals(args[i], "--live-video", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                {
                    liveVideoArg = args[++i];
                }
                else if (string.Equals(args[i], "--live-autostart", StringComparison.OrdinalIgnoreCase))
                {
                    liveAutoStart = true;
                }
            }

            var mainWindow = new MainWindow
            {
                DataContext = vm
            };

            if (!string.IsNullOrWhiteSpace(liveVideoArg))
            {
                mainWindow.Opened += (_, _) =>
                {
                    if (vm.IsTutorialActive)
                    {
                        vm.IsTutorialActive = false;
                    }
                    vm.WorkflowMode = Domain.Models.StackingWorkflowMode.LiveStacking;
                    if (vm.LoadLiveVideoFile(liveVideoArg) && liveAutoStart && !vm.IsLiveStackingActive)
                    {
                        vm.ToggleStartLiveStacking();
                    }
                };
            }

            desktop.MainWindow = mainWindow;
        }
        base.OnFrameworkInitializationCompleted();
    }

    private static void ConfigureServices(IServiceCollection services)
    {
        services.AddSingleton<IAstroLocalization, AstroLocalizationService>();
        services.AddSingleton<IUserSettingsService, JsonUserSettingsService>();
        services.AddSingleton<IThemeService, ThemeService>();
        services.AddSingleton<ICalibrationFrameProvider, CalibrationFrameProviderService>();
        services.AddSingleton<IStackingPipelineUseCase, MultiZoneStackingPipelineRunner>();
        services.AddSingleton<IRunPipelineUseCase, PipelineRunner>();
        services.AddSingleton<ICelestialTargetClassifier, CelestialTargetClassifierService>();
        services.AddSingleton<IUpdateCheckerService, GitHubReleaseUpdateChecker>();
        services.AddSingleton<IQualityTimelineScanner, QualityTimelineScanner>();
        services.AddSingleton<IQualityTimelineUseCase, QualityTimelineUseCase>();
        services.AddSingleton<IProfileSerializer, ProfileSerializer>();
        services.AddSingleton<IMediaReaderFactory, MediaReaderFactory>();
        services.AddSingleton<ISurfaceCorrelator, OpenCvSurfaceCorrelator>();
        services.AddSingleton<ILiveSnapshotExporter, LiveSnapshotExporterAdapter>();
        services.AddSingleton<ISerRecorderFactory, SerRecorderFactoryAdapter>();
        services.AddSingleton<ILiveCaptureProfileStore, Infrastructure.Serialization.JsonLiveCaptureProfileStore>();
        services.AddSingleton<ICameraProvider, ZwoAsiHardwareCameraDriver>();
        services.AddSingleton<ICameraProvider, OptionalNativeSdkCameraDriver>();
        services.AddSingleton<AscomAlpacaCameraDriver>(sp =>
        {
            var settings = sp.GetRequiredService<IUserSettingsService>().Current;
            return new AscomAlpacaCameraDriver(settings.AlpacaHost, settings.AlpacaPort);
        });
        services.AddSingleton<ICameraProvider>(sp => sp.GetRequiredService<AscomAlpacaCameraDriver>());
        services.AddSingleton<ICameraProvider, LocalVideoCameraDriver>();
        services.AddSingleton<ICameraProvider, SyntheticCameraDriver>();
        services.AddSingleton<ICameraDriver, CompositeCameraDriver>();
        services.AddSingleton<ILiveStackingUseCase, LiveStackingSessionUseCase>();

        // Lot 4 : Matériel d'observatoire (Monture, Focuser, Roue à filtres) & Automatisation planétaire
        services.AddSingleton<AscomAlpacaMountDriver>(sp =>
        {
            var settings = sp.GetRequiredService<IUserSettingsService>().Current;
            return new AscomAlpacaMountDriver(settings.AlpacaHost, settings.AlpacaPort);
        });
        services.AddSingleton<SimulatedMountDriver>();
        services.AddSingleton<IMountDriver>(sp => new CompositeMountDriver(
        [
            sp.GetRequiredService<AscomAlpacaMountDriver>(),
            sp.GetRequiredService<SimulatedMountDriver>()
        ]));

        services.AddSingleton<AscomAlpacaFocuserDriver>(sp =>
        {
            var settings = sp.GetRequiredService<IUserSettingsService>().Current;
            return new AscomAlpacaFocuserDriver(settings.AlpacaHost, settings.AlpacaPort);
        });
        services.AddSingleton<SimulatedFocuserDriver>();
        services.AddSingleton<IFocuserDriver>(sp => new CompositeFocuserDriver(
        [
            sp.GetRequiredService<AscomAlpacaFocuserDriver>(),
            sp.GetRequiredService<SimulatedFocuserDriver>()
        ]));

        services.AddSingleton<ZwoEfwFilterWheelDriver>();
        services.AddSingleton<AscomAlpacaFilterWheelDriver>(sp =>
        {
            var settings = sp.GetRequiredService<IUserSettingsService>().Current;
            return new AscomAlpacaFilterWheelDriver(settings.AlpacaHost, settings.AlpacaPort);
        });
        services.AddSingleton<SimulatedFilterWheelDriver>();
        services.AddSingleton<IFilterWheelDriver>(sp => new CompositeFilterWheelDriver(
        [
            sp.GetRequiredService<ZwoEfwFilterWheelDriver>(),
            sp.GetRequiredService<AscomAlpacaFilterWheelDriver>(),
            sp.GetRequiredService<SimulatedFilterWheelDriver>()
        ]));

        services.AddSingleton<IObservatoryAutomationUseCase, ObservatoryAutomationUseCase>();

        services.AddTransient<TutorialViewModel>();
        services.AddTransient<AlignmentOptionsViewModel>();
        services.AddTransient<StackingOptionsViewModel>();
        services.AddTransient<SettingsViewModel>();
        services.AddTransient<MainWindowViewModel>();
    }
}
