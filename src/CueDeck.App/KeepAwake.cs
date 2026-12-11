using System.Diagnostics;
using System.Runtime.InteropServices;

namespace CueDeck.App;

/// <summary>Stops the computer from sleeping and the screen from turning off while CueDeck runs live.</summary>
public sealed class KeepAwake : IDisposable
{
    private const uint Continuous = 0x80000000, SystemRequired = 1, DisplayRequired = 2;

    private Process? _caffeinate;

    /// <summary>Call from the UI thread: Windows ties the request to the thread that made it.</summary>
    public void Set(bool on)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                SetThreadExecutionState(on ? Continuous | SystemRequired | DisplayRequired : Continuous);
            }
            else if (OperatingSystem.IsMacOS())
            {
                if (on && _caffeinate is null)
                {
                    // -w ends it with CueDeck, also after a crash.
                    _caffeinate = Process.Start(new ProcessStartInfo("/usr/bin/caffeinate", ["-d", "-i", "-w", Environment.ProcessId.ToString()]) { UseShellExecute = false });
                }
                else if (!on && _caffeinate is { } running)
                {
                    _caffeinate = null;
                    running.Kill();
                    running.Dispose();
                }
            }
        }
        // The show runs without it.
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException) { }
    }

    public void Dispose() => Set(false);

    [DllImport("kernel32.dll")]
    private static extern uint SetThreadExecutionState(uint flags);
}
