// <copyright file="CallbackTraceRecords.cs" company="Sendspin Windows Client">
// Licensed under the MIT License. See LICENSE file in the project root.
// </copyright>

namespace Sendspin.Windows.Services.Audio.Diagnostics;

/// <summary>
/// One render callback, as seen from the outermost sample provider handed to WASAPI.
/// </summary>
/// <remarks>
/// Field order is the on-disk order (see <see cref="CallbackTraceRecorder"/> and
/// <c>tools/diag/callback_trace.py</c>). All <c>Qpc</c> fields are raw
/// <see cref="System.Diagnostics.Stopwatch.GetTimestamp"/> ticks.
/// </remarks>
public struct CallbackTraceRecord
{
    /// <summary>Probe status bit: <see cref="Padding"/> was read.</summary>
    public const int StatusPadding = 1;

    /// <summary>Probe status bit: the device clock position was read.</summary>
    public const int StatusDeviceClock = 2;

    /// <summary>Probe status bit: the SDK buffer statistics were read.</summary>
    public const int StatusBufferStats = 4;

    /// <summary>Flag bit: the SDK had a one-shot hard sync queued when the callback returned.</summary>
    public const int FlagHardSyncPending = 1;

    /// <summary>Flag bit: the SDK's hard-sync stall detector was standing the snap tier down.</summary>
    public const int FlagHardSyncStalled = 2;

    /// <summary>Flag bit: the SDK reported playback as active.</summary>
    public const int FlagPlaybackActive = 4;

    /// <summary>Ticks on entry, before anything else runs.</summary>
    public long QpcStart;

    /// <summary>Ticks when the wrapped chain returned.</summary>
    public long QpcEnd;

    /// <summary>Ticks after the device and SDK probes, so their cost is visible.</summary>
    public long QpcProbed;

    /// <summary>Which output attachment this callback belongs to.</summary>
    public int Generation;

    /// <summary>Samples (not frames) WASAPI asked for.</summary>
    public int SamplesRequested;

    /// <summary>Samples the wrapped chain reported.</summary>
    public int SamplesReturned;

    /// <summary>Frames queued in the endpoint buffer after the read, before this block is released into it. -1 if unread.</summary>
    public int Padding;

    /// <summary>Which probes succeeded (the <c>Status*</c> bits).</summary>
    public int ProbeStatus;

    /// <summary>The <c>Flag*</c> bits.</summary>
    public int Flags;

    /// <summary>IAudioClock position, in units of the clock frequency carried by the marker records.</summary>
    public ulong DevicePosition;

    /// <summary>The performance-counter time IAudioClock paired with that position, in 100 ns units.</summary>
    public ulong DeviceQpc100Ns;

    /// <summary>The SDK's raw sync error after this read.</summary>
    public long SyncErrorMicroseconds;

    /// <summary>The SDK's smoothed sync error after this read (what the correction tiers gate on).</summary>
    public double SmoothedSyncErrorMicroseconds;

    /// <summary>Samples the SDK counts as read since playback start (skips included).</summary>
    public long SamplesReadSinceStart;

    /// <summary>Samples the SDK counts as output since playback start.</summary>
    public long SamplesOutputSinceStart;

    /// <summary>Total samples read from the SDK buffer.</summary>
    public long TotalSamplesRead;

    /// <summary>Samples dropped for sync so far.</summary>
    public long SamplesDroppedForSync;

    /// <summary>Samples inserted for sync so far.</summary>
    public long SamplesInsertedForSync;

    /// <summary>One-shot hard syncs so far.</summary>
    public long HardSyncCount;

    /// <summary>Re-anchors so far.</summary>
    public long ReanchorCount;

    /// <summary>Buffer underruns so far.</summary>
    public long UnderrunCount;

    /// <summary>The SDK's elapsed time since playback start, as used in its error.</summary>
    public double ElapsedSinceStartMs;

    /// <summary>The SDK's clock-drift term.</summary>
    public double ClockDriftMs;

    /// <summary>Audio buffered in the SDK.</summary>
    public double BufferedMs;

    /// <summary>The playback rate the SDK buffer reports.</summary>
    public double TargetPlaybackRate;

    /// <summary>The rate the SDK correction source applied.</summary>
    public double SourcePlaybackRate;

    /// <summary>The SDK's correction mode, as its enum's integer value.</summary>
    public int CorrectionMode;

    /// <summary>Unused; keeps the record a multiple of eight bytes.</summary>
    public int Reserved;
}

/// <summary>
/// One sample from the polling thread: how full the endpoint buffer was, and where the device
/// clock was, at a moment that is not tied to a render callback.
/// </summary>
public struct PollTraceRecord
{
    /// <summary>Ticks just before the padding was read.</summary>
    public long Qpc;

    /// <summary>Frames queued in the endpoint buffer.</summary>
    public int Padding;

    /// <summary>Which probes succeeded (the <see cref="CallbackTraceRecord"/> <c>Status*</c> bits).</summary>
    public int ProbeStatus;

    /// <summary>IAudioClock position.</summary>
    public ulong DevicePosition;

    /// <summary>The performance-counter time IAudioClock paired with that position, in 100 ns units.</summary>
    public ulong DeviceQpc100Ns;
}
