// <copyright file="CallbackTraceSampleProvider.cs" company="Sendspin Windows Client">
// Licensed under the MIT License. See LICENSE file in the project root.
// </copyright>

using System.Diagnostics;
using NAudio.Wave;
using Sendspin.SDK.Audio;

namespace Sendspin.Windows.Services.Audio.Diagnostics;

/// <summary>
/// Sits outermost in the output chain and records each WASAPI render callback: when it ran, how
/// much it asked for, how full the endpoint buffer was, where the device clock was, and what the
/// SDK made of it. It passes the audio through untouched.
/// </summary>
/// <remarks>
/// Only one timestamp is taken before the wrapped chain runs. Everything else is read afterwards,
/// so the time the SDK samples for its own sync error is not delayed by the probes.
/// </remarks>
public sealed class CallbackTraceSampleProvider : ISampleProvider
{
    private readonly ISampleProvider _inner;
    private readonly CallbackTraceRecorder _recorder;
    private readonly ITimedAudioBuffer? _buffer;
    private readonly SyncCorrectedSampleSource? _correctedSource;
    private CallbackTraceDevice? _device;

    /// <summary>
    /// Initializes a new instance of the <see cref="CallbackTraceSampleProvider"/> class.
    /// </summary>
    /// <param name="inner">The chain to wrap.</param>
    /// <param name="recorder">Where records go.</param>
    /// <param name="buffer">The SDK buffer whose statistics to sample, if any.</param>
    /// <param name="correctedSource">The SDK correction source whose applied rate to sample, if any.</param>
    public CallbackTraceSampleProvider(
        ISampleProvider inner,
        CallbackTraceRecorder recorder,
        ITimedAudioBuffer? buffer = null,
        SyncCorrectedSampleSource? correctedSource = null)
    {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentNullException.ThrowIfNull(recorder);

        _inner = inner;
        _recorder = recorder;
        _buffer = buffer;
        _correctedSource = correctedSource;
    }

    /// <inheritdoc/>
    public WaveFormat WaveFormat => _inner.WaveFormat;

    /// <summary>
    /// Supplies the device to probe, once the output this provider was handed to is initialized.
    /// </summary>
    /// <param name="device">The attached device.</param>
    public void SetDevice(CallbackTraceDevice? device)
    {
        Volatile.Write(ref _device, device);
    }

    /// <inheritdoc/>
    public int Read(float[] buffer, int offset, int count)
    {
        var record = default(CallbackTraceRecord);
        record.QpcStart = Stopwatch.GetTimestamp();

        var read = _inner.Read(buffer, offset, count);

        record.QpcEnd = Stopwatch.GetTimestamp();
        record.SamplesRequested = count;
        record.SamplesReturned = read;
        record.Padding = -1;

        try
        {
            Probe(ref record);
        }
        catch (Exception)
        {
            // A diagnostic must never take the audio thread down. Whatever was read is still recorded.
        }

        record.QpcProbed = Stopwatch.GetTimestamp();
        _recorder.Record(in record);
        return read;
    }

    private void Probe(ref CallbackTraceRecord record)
    {
        var device = Volatile.Read(ref _device);
        if (device != null)
        {
            record.Generation = device.Generation;

            // This thread belongs to the output that owns these handles, and that output joins it
            // before releasing them, so no lock is needed here.
            var client = device.Client;
            if (client != null)
            {
                try
                {
                    record.Padding = client.CurrentPadding;
                    record.ProbeStatus |= CallbackTraceRecord.StatusPadding;
                }
                catch (Exception)
                {
                    record.Padding = -1;
                }
            }

            var clock = device.Clock;
            if (clock != null)
            {
                try
                {
                    if (clock.GetPosition(out var position, out var qpcPosition))
                    {
                        record.DevicePosition = position;
                        record.DeviceQpc100Ns = qpcPosition;
                        record.ProbeStatus |= CallbackTraceRecord.StatusDeviceClock;
                    }
                }
                catch (Exception)
                {
                    record.DevicePosition = 0;
                }
            }
        }

        if (_correctedSource != null)
        {
            record.SourcePlaybackRate = _correctedSource.PlaybackRate;
        }

        var stats = _buffer?.GetStats();
        if (stats != null)
        {
            record.SyncErrorMicroseconds = stats.SyncErrorMicroseconds;
            record.SmoothedSyncErrorMicroseconds = stats.SmoothedSyncErrorMicroseconds;
            record.SamplesReadSinceStart = stats.SamplesReadSinceStart;
            record.SamplesOutputSinceStart = stats.SamplesOutputSinceStart;
            record.TotalSamplesRead = stats.TotalSamplesRead;
            record.SamplesDroppedForSync = stats.SamplesDroppedForSync;
            record.SamplesInsertedForSync = stats.SamplesInsertedForSync;
            record.HardSyncCount = stats.HardSyncCount;
            record.ReanchorCount = stats.ReanchorCount;
            record.UnderrunCount = stats.UnderrunCount;
            record.ElapsedSinceStartMs = stats.ElapsedSinceStartMs;
            record.ClockDriftMs = stats.ClockDriftMs;
            record.BufferedMs = stats.BufferedMs;
            record.TargetPlaybackRate = stats.TargetPlaybackRate;
            record.CorrectionMode = (int)stats.CurrentCorrectionMode;
            record.ProbeStatus |= CallbackTraceRecord.StatusBufferStats;

            if (stats.HardSyncStalled)
            {
                record.Flags |= CallbackTraceRecord.FlagHardSyncStalled;
            }

            if (stats.IsPlaybackActive)
            {
                record.Flags |= CallbackTraceRecord.FlagPlaybackActive;
            }
        }

        if (_buffer != null && _buffer.IsHardSyncPending)
        {
            record.Flags |= CallbackTraceRecord.FlagHardSyncPending;
        }
    }
}
