using System.Diagnostics;
using System.Runtime.Versioning;

namespace PrinterChooser;

/// <summary>Messages for whoever looks after the computer: standard error, or the Windows event log.</summary>
internal static class Log
{
    private static string? _eventSource;

    [SupportedOSPlatform("windows")]
    public static void UseEventLog(string source) => _eventSource = source;

    public static void Write(string message)
    {
        // Parts of a message can come from other users, who must not be able to forge lines.
        message = string.Concat(message.Select(c => char.IsControl(c) ? ' ' : c));
        Console.Error.WriteLine($"printer-chooser: {message}");
        if (!OperatingSystem.IsWindows() || _eventSource is not { } source) return;
        try { EventLog.WriteEntry(source, message, EventLogEntryType.Warning); }
        catch (Exception) { } // logging must never be the reason for a failure
    }
}
