using System.Configuration;
using System.Data;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Serilog;
using Serilog.Events;
using LanScreenStreaming.Core.Logging;
using LanScreenStreaming.Core.Session;
using LanScreenStreaming.Core.Server;
using LanScreenStreaming.Core.Client;
using LanScreenStreaming.Core.Capture;
using LanScreenStreaming.Core.Encoding;
using LanScreenStreaming.Core.Decoding;
using LanScreenStreaming.App.ViewModels;
using LanScreenStreaming.App.Security;
using LanScreenStreaming.Core.Security;

namespace LanScreenStreaming.App;

/// <summary>
/// Interaction logic for App.xaml
/// </summary>
public partial class App : Application
{
    private IHost? _host;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // Add global exception handlers
        AppDomain.CurrentDomain.UnhandledException += OnUnhandledException;
        DispatcherUnhandledException += OnDispatcherUnhandledException;

        try
        {
            // Step 1: Configure Serilog
            System.Diagnostics.Debug.WriteLine("Step 1: Configuring Serilog...");
            
            var inMemorySink = new InMemoryLogSink();
            
            var logPath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "LanScreenStreaming",
                "logs",
                "app-.log"
            );

            var logDirectory = Path.GetDirectoryName(logPath);
            if (!string.IsNullOrEmpty(logDirectory) && !Directory.Exists(logDirectory))
            {
                Directory.CreateDirectory(logDirectory);
            }

            Log.Logger = new LoggerConfiguration()
                .MinimumLevel.Debug()
                .Enrich.FromLogContext()
                .WriteTo.File(
                    path: logPath,
                    rollingInterval: RollingInterval.Day,
                    retainedFileCountLimit: 7,
                    outputTemplate: "[{Timestamp:yyyy-MM-dd HH:mm:ss.fff}] [{Level:u3}] [{SourceContext}] {Message:lj}{NewLine}{Exception}"
                )
                .WriteTo.Sink(inMemorySink)
                .CreateLogger();

            Log.Information("Step 1: Serilog configured successfully");
            System.Diagnostics.Debug.WriteLine("Step 1: Serilog configured successfully");

            // Step 2: Build DI container
            Log.Information("Step 2: Building DI container...");
            System.Diagnostics.Debug.WriteLine("Step 2: Building DI container...");

            var appData = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "LanScreenStreaming");

            _host = Host.CreateDefaultBuilder()
                .ConfigureServices((context, services) =>
                {
                    Log.Information("Step 2.1: Registering InMemoryLogSink...");
                    services.AddSingleton(inMemorySink);
                    
                    Log.Information("Step 2.2: Registering LoggingService...");
                    services.AddSingleton<Core.Logging.LoggingService>();
                    
                    Log.Information("Step 2.3: Configuring logging...");
                    services.AddLogging(loggingBuilder =>
                    {
                        loggingBuilder.ClearProviders();
                        loggingBuilder.AddSerilog(Log.Logger, dispose: true);
                    });

                    Log.Information("Step 2.4: Registering core services...");
                    services.AddSingleton<Core.Services.ValidationService>();
                    services.AddSingleton<Core.Services.SettingsService>();

                    Log.Information("Step 2.4b: Registering diagnostics...");
                    services.AddSingleton<Core.Diagnostics.StreamingMetrics>();

                    Log.Information("Step 2.4c: Registering TLS trust store...");
                    services.AddSingleton<ITlsTrustStore>(
                        new FileTlsTrustStore(Path.Combine(appData, "trusted-servers.json")));

                    Log.Information("Step 2.5: Registering session management services...");
                    services.AddSingleton<SessionManager>();
                    services.AddSingleton<StreamServer>();
                    services.AddSingleton<StreamClient>();

                    Log.Information("Step 2.6: Registering video pipeline implementations...");
                    services.AddSingleton<IScreenCapturer, WgcCapturer>();
                    services.AddSingleton<IVideoEncoder, MediaFoundationEncoder>();
                    services.AddSingleton<IVideoDecoder, MediaFoundationDecoder>();

                    Log.Information("Step 2.7: Registering ViewModels...");
                    services.AddSingleton<BroadcastViewModel>();
                    services.AddSingleton<ReceiveViewModel>();
                    services.AddSingleton<LogViewModel>();
                    services.AddSingleton<SettingsViewModel>();
                    services.AddSingleton<MainViewModel>();
                })
                .Build();

            Log.Information("Step 2: DI container built successfully");
            System.Diagnostics.Debug.WriteLine("Step 2: DI container built successfully");

            // Step 3: Get ViewModels from DI
            Log.Information("Step 3: Getting ViewModels from DI...");
            System.Diagnostics.Debug.WriteLine("Step 3: Getting ViewModels from DI...");

            var mainViewModel = _host.Services.GetRequiredService<MainViewModel>();
            var broadcastViewModel = _host.Services.GetRequiredService<BroadcastViewModel>();
            var receiveViewModel = _host.Services.GetRequiredService<ReceiveViewModel>();
            var settingsViewModel = _host.Services.GetRequiredService<SettingsViewModel>();
            var logViewModel = _host.Services.GetRequiredService<LogViewModel>();

            Log.Information("Step 3: ViewModels retrieved successfully");
            System.Diagnostics.Debug.WriteLine("Step 3: ViewModels retrieved successfully");

            // Step 3b: Configure the broadcaster TLS certificate (self-signed,
            // persisted so viewer fingerprints remain stable across restarts).
            try
            {
                var certificate = SelfSignedCertificateProvider.LoadOrCreate(
                    Path.Combine(appData, "server.pfx"));
                _host.Services.GetRequiredService<StreamServer>().TlsCertificate = certificate;
                Log.Information("TLS certificate loaded for control plane (fingerprint {Fingerprint})",
                    SelfSignedCertificateProvider.Fingerprint(certificate));
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Failed to load TLS certificate; control plane will run plaintext");
            }

            // Step 4: Create and show MainWindow
            Log.Information("Step 4: Creating MainWindow...");
            System.Diagnostics.Debug.WriteLine("Step 4: Creating MainWindow...");

            var mainWindow = new MainWindow(mainViewModel, broadcastViewModel, receiveViewModel, 
                                           settingsViewModel, logViewModel);

            Log.Information("Step 4: MainWindow created successfully");
            System.Diagnostics.Debug.WriteLine("Step 4: MainWindow created successfully");

            // Step 5: Show MainWindow
            Log.Information("Step 5: Showing MainWindow...");
            System.Diagnostics.Debug.WriteLine("Step 5: Showing MainWindow...");

            mainWindow.Show();

            Log.Information("Step 5: MainWindow displayed successfully");
            System.Diagnostics.Debug.WriteLine("Step 5: MainWindow displayed successfully");
            Log.Information("Application startup completed successfully");
        }
        catch (Exception ex)
        {
            Log.Fatal(ex, "Application startup failed at unknown step");
            System.Diagnostics.Debug.WriteLine($"CRASH: {ex.GetType().Name}: {ex.Message}\n{ex.StackTrace}");
            
            var errorMessage = $"Application failed to start:\n\n{ex.GetType().Name}: {ex.Message}\n\nStack Trace:\n{ex.StackTrace}";
            
            MessageBox.Show(
                errorMessage,
                "Startup Error",
                MessageBoxButton.OK,
                MessageBoxImage.Error
            );
            Shutdown(1);
        }
    }

    private void OnUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        var exception = e.ExceptionObject as Exception;
        Log.Fatal(exception, "Unhandled exception occurred");
        System.Diagnostics.Debug.WriteLine($"UNHANDLED EXCEPTION: {exception?.GetType().Name}: {exception?.Message}\n{exception?.StackTrace}");
        
        MessageBox.Show(
            $"Unhandled exception:\n\n{exception?.GetType().Name}: {exception?.Message}\n\n{exception?.StackTrace}",
            "Fatal Error",
            MessageBoxButton.OK,
            MessageBoxImage.Error
        );
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Log.Fatal(e.Exception, "Dispatcher unhandled exception occurred");
        System.Diagnostics.Debug.WriteLine($"DISPATCHER EXCEPTION: {e.Exception.GetType().Name}: {e.Exception.Message}\n{e.Exception.StackTrace}");
        
        MessageBox.Show(
            $"Dispatcher unhandled exception:\n\n{e.Exception.GetType().Name}: {e.Exception.Message}\n\n{e.Exception.StackTrace}",
            "UI Error",
            MessageBoxButton.OK,
            MessageBoxImage.Error
        );
        
        e.Handled = true;
    }

    protected override void OnExit(ExitEventArgs e)
    {
        Log.Information("Application shutting down");
        
        _host?.Dispose();
        Log.CloseAndFlush();
        
        base.OnExit(e);
    }
}


