using System.Runtime.Versioning;
using System.ServiceProcess;

namespace PrinterChooser.Service;

/// <summary>The system service: receives everyone's jobs and passes them to their owners' agents.</summary>
internal static class ServiceHost
{
    public const string WindowsName = Program.QueueName;

    private static string SpoolPath =>
        OperatingSystem.IsWindows()
            // Below the profile of the SYSTEM account, which only administrators can open.
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PrinterChooser", "spool")
            : OperatingSystem.IsMacOS() ? "/var/db/printer-chooser/spool" : "/var/lib/printer-chooser/spool";

    public static int Run()
    {
        if (OperatingSystem.IsWindows()) ServiceBase.Run(new WindowsService());
        else RunAsync().GetAwaiter().GetResult();
        return 0;
    }

    private static async Task RunAsync()
    {
        var spool = new JobSpool(SpoolPath);
        var broker = new JobBroker(spool.Load());
        using var receiver = JobReceiver.Start(spool);
        // None of these ends unless something breaks; then the system restarts the service.
        await await Task.WhenAny(AgentLink.AcceptAsync(broker), HoldJobsAsync(receiver, broker), ExpireAsync(broker));
    }

    private static async Task HoldJobsAsync(JobReceiver receiver, JobBroker broker)
    {
        await foreach (var job in receiver.Jobs.ReadAllAsync())
        {
            if (job.Owner.Length == 0) Log.Write("holding a job without a known owner; nobody will be asked about it");
            JobSpool.Save(job);
            broker.Add(job);
        }
    }

    private static async Task ExpireAsync(JobBroker broker)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(5));
        do broker.Expire();
        while (await timer.WaitForNextTickAsync());
    }

    [SupportedOSPlatform("windows")]
    private sealed class WindowsService : ServiceBase
    {
        public WindowsService()
        {
            ServiceName = WindowsName;
            AutoLog = false;
        }

        protected override void OnStart(string[] args)
        {
            Log.UseEventLog(WindowsName);
            _ = Task.Run(async () =>
            {
                try
                {
                    await RunAsync();
                }
                catch (Exception e)
                {
                    Log.Write($"the service failed: {e.Message}");
                }
                // Ending without reporting "stopped" makes Windows restart the service.
                Environment.Exit(1);
            });
        }
    }
}
