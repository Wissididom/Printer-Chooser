using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;

namespace PrinterChooser;

internal sealed class App(JobReceiver receiver) : Application
{
    public override void Initialize()
    {
        Name = "Printer Chooser";
        RequestedThemeVariant = ThemeVariant.Default; // follow the system
        Styles.Add(new FluentTheme());
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime lifetime) return;

        var quit = new NativeMenuItem("Quit");
        quit.Click += (_, _) => lifetime.Shutdown();
        TrayIcon.SetIcons(this,
        [
            new TrayIcon { Icon = LoadIcon(), ToolTipText = "Printer Chooser", Menu = new NativeMenu { quit } },
        ]);

        lifetime.Exit += (_, _) =>
        {
            while (receiver.Jobs.TryRead(out var job)) job.Dispose();
        };
        Dispatcher.UIThread.Post(AskForEachJob);
        base.OnFrameworkInitializationCompleted();
    }

    public static WindowIcon LoadIcon() => new(typeof(App).Assembly.GetManifestResourceStream("icon.png")!);

    /// <summary>Asks about one job at a time.</summary>
    private async void AskForEachJob()
    {
        await foreach (var job in receiver.Jobs.ReadAllAsync())
        {
            using (job)
            {
                var closed = new TaskCompletionSource();
                var window = new ChooserWindow(job);
                window.Closed += (_, _) => closed.SetResult();
                window.Show();
                window.Activate();
                await closed.Task;
                if (window.IsDecided) job.Complete();
            }
        }
    }
}
