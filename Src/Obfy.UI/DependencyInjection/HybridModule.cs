using Autofac;
using Microsoft.Extensions.Logging;
using Obfy.App.Features.App;
using Obfy.App.Services;
using Obfy.App.Sessions;
using Obfy.Interop;
using Obfy.UI.Services;
using Obfy.UI.ViewModels;
using Obfy.UI.Views;
using Obfy.WebView;

namespace Obfy.UI.DependencyInjection;

/// <summary>Registers the hybrid shell: the bridge, the web view, the theme and the shell window.</summary>
public class HybridModule : Module
{
    protected override void Load(ContainerBuilder builder)
    {
        builder.RegisterType<IpcLogger>().AsSelf().SingleInstance();
        builder.RegisterType<ApiRegistry>().AsSelf().SingleInstance();

        builder.RegisterType<ApiBridge>()
            .AsSelf()
            .As<IApiBridge>()
            .SingleInstance();

        builder.RegisterType<ApiEventAggregator>().AsSelf().SingleInstance();

        builder.RegisterType<WpfUiDispatcher>().As<IUiDispatcher>().SingleInstance();

        // What the application layer publishes events through; resolves the aggregator (and so the web view) on first use.
        builder.RegisterType<ApiEventPublisher>().As<IEventPublisher>().SingleInstance();

        // One web view for the whole app: the aggregator pushes events through it and the shell window hosts it.
        builder.Register(c => new WebViewControl(c.Resolve<ILogger<WebViewControl>>()))
            .AsSelf()
            .As<IWebViewInterop>()
            .SingleInstance();

        builder.RegisterType<AppReadyCoordinator>().AsSelf().SingleInstance();

        // Shared bounded file-system probe so signing-key checks and path collision checks cache dead shares together.
        builder.Register(_ => new BoundedPathProbe()).As<IPathProbe>().SingleInstance();

        // The one set of protection settings the page edits. Handlers are transient; this is what they share.
        builder.RegisterType<ProtectionSession>().AsSelf().SingleInstance();

        // The file list, output folder and symbol-map option; and the one place paths from outside go (it loads a dropped
        // configuration into the protection session).
        builder.RegisterType<InputSession>().AsSelf().SingleInstance();
        builder.RegisterType<InputIntake>().AsSelf().SingleInstance();
        // The run log. The run loop adds lines from a pool thread; the page reads it and follows batched pushes.
        builder.RegisterType<LogBuffer>().AsSelf().SingleInstance();
        // The run's statistics, symbol tree, report and decompile preview. Parsing and decompiling run off the UI thread.
        builder.RegisterType<AssemblyPreviewDecompiler>().As<IAssemblyDecompiler>().SingleInstance();
        builder.RegisterType<ResultsStore>().AsSelf().SingleInstance();
        // Drives a run across the four sessions above; it follows the settings and file sessions, so it is resolved by the first run.get.
        builder.RegisterType<RunCoordinator>().AsSelf().SingleInstance();

        builder.RegisterType<ShellLauncher>().As<IShellLauncher>().SingleInstance();

        builder.RegisterType<FileDialogs>()
            .As<IFileDialogs>()
            .SingleInstance();

        builder.RegisterType<ThemeController>().AsSelf().SingleInstance();
        // Closing, Quit and Restart all go through it: a run in progress is asked about and stopped first.
        builder.RegisterType<ShutdownCoordinator>().AsSelf().SingleInstance();
        builder.RegisterType<ShellViewModel>().AsSelf().SingleInstance();
        builder.RegisterType<ShellWindow>().AsSelf().SingleInstance();

        // The launch splash: a fresh window per start, shown by ApplicationHostService before the shell preloads.
        builder.RegisterType<SplashWindow>().AsSelf().InstancePerDependency();
    }
}
