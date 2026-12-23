// <copyright file="HighResolutionWaitTimer.cs" company="Sendspin Windows Client">
// Licensed under the MIT License. See LICENSE file in the project root.
// </copyright>

using System.Runtime.InteropServices;

namespace Sendspin.Windows.Services.Audio.Diagnostics;

/// <summary>
/// Sub-millisecond waits from a high-resolution waitable timer (Windows 10 1803 and later). Unlike
/// <c>timeBeginPeriod</c> it does not change the system-wide timer resolution, which a diagnostic
/// must not do: that would alter the scheduling it is there to observe.
/// </summary>
internal sealed class HighResolutionWaitTimer : IDisposable
{
    private const uint CreateWaitableTimerHighResolution = 0x00000002;
    private const uint TimerAllAccess = 0x001F0003;
    private const uint MaxWaitMs = 100;

    private IntPtr _handle;

    private HighResolutionWaitTimer(IntPtr handle)
    {
        _handle = handle;
    }

    /// <summary>
    /// Creates the timer, or returns null where the system does not support it.
    /// </summary>
    /// <returns>The timer, or null.</returns>
    public static HighResolutionWaitTimer? TryCreate()
    {
        try
        {
            var handle = CreateWaitableTimerExW(IntPtr.Zero, IntPtr.Zero, CreateWaitableTimerHighResolution, TimerAllAccess);
            return handle == IntPtr.Zero ? null : new HighResolutionWaitTimer(handle);
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// Blocks for about the given time.
    /// </summary>
    /// <param name="microseconds">How long to wait.</param>
    public void Wait(int microseconds)
    {
        // Negative = relative, in 100 ns units.
        var dueTime = -(long)microseconds * 10;
        if (_handle == IntPtr.Zero || !SetWaitableTimer(_handle, ref dueTime, 0, IntPtr.Zero, IntPtr.Zero, false))
        {
            Thread.Sleep(1);
            return;
        }

        _ = WaitForSingleObject(_handle, MaxWaitMs);
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        var handle = _handle;
        _handle = IntPtr.Zero;
        if (handle != IntPtr.Zero)
        {
            _ = CloseHandle(handle);
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateWaitableTimerExW(IntPtr timerAttributes, IntPtr timerName, uint flags, uint desiredAccess);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWaitableTimer(
        IntPtr timer,
        ref long dueTime,
        int period,
        IntPtr completionRoutine,
        IntPtr argToCompletionRoutine,
        [MarshalAs(UnmanagedType.Bool)] bool resume);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);
}
