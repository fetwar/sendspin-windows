// <copyright file="CallbackTraceRecorder.cs" company="Sendspin Windows Client">
// Licensed under the MIT License. See LICENSE file in the project root.
// </copyright>

using System.Diagnostics;
using System.Globalization;
using NAudio.CoreAudioApi;
using Sendspin.SDK.Synchronization;

namespace Sendspin.Windows.Services.Audio.Diagnostics;

/// <summary>
/// Records the timing of every WASAPI render callback to a binary file, for diagnosing sync
/// correction that misfires on a particular device. Diagnostic only: it changes nothing about
/// what is played or how it is corrected.
/// </summary>
/// <remarks>
/// <para>
/// Three record kinds share one file. Callback records come from the audio thread through
/// <see cref="Record"/>. Poll records come from this class's own thread, which samples the endpoint
/// buffer's fill level and the device clock about once a millisecond so the moments the audio
/// engine takes data can be placed between callbacks. Marker records tie performance-counter time
/// to wall-clock time and carry the device's constants.
/// </para>
/// <para>
/// The audio thread only ever writes to a lock-free ring; a background thread does the file I/O.
/// A full ring drops the record and counts it, it never blocks.
/// </para>
/// <para>
/// File layout (little-endian): a 56-byte header, then records of
/// <c>[type:u8][0:u8][payloadLength:u16][payload]</c>. <c>tools/diag/callback_trace.py</c> reads it.
/// </para>
/// </remarks>
public sealed class CallbackTraceRecorder : IDisposable
{
    /// <summary>The file format version written to the header.</summary>
    public const int FormatVersion = 1;

    /// <summary>Length of the file header in bytes.</summary>
    public const int HeaderLength = 56;

    /// <summary>Record type of a <see cref="CallbackTraceRecord"/>.</summary>
    public const byte RecordTypeCallback = 1;

    /// <summary>Record type of a <see cref="PollTraceRecord"/>.</summary>
    public const byte RecordTypePoll = 2;

    /// <summary>Record type of a marker.</summary>
    public const byte RecordTypeMarker = 3;

    /// <summary>Payload length of a callback record.</summary>
    public const int CallbackPayloadLength = 192;

    /// <summary>Payload length of a poll record.</summary>
    public const int PollPayloadLength = 32;

    /// <summary>Payload length of a marker record.</summary>
    public const int MarkerPayloadLength = 72;

    /// <summary>Marker kind: an output was attached (first marker of a generation).</summary>
    public const int MarkerDeviceAttached = 1;

    /// <summary>Marker kind: written about once a second.</summary>
    public const int MarkerPeriodic = 2;

    /// <summary>Marker kind: last record of a cleanly closed file.</summary>
    public const int MarkerClosing = 3;

    private const int WriterIntervalMs = 100;

    // Poll samples that show no change in the buffer's fill level are thinned to one in this many.
    private const int PollKeepEvery = 20;

    private static readonly byte[] Magic = "SSCBTRC1"u8.ToArray();

    private readonly SpscRing<CallbackTraceRecord> _callbackRing = new(4096);
    private readonly SpscRing<PollTraceRecord> _pollRing = new(16384);
    private readonly object _deviceLock = new();
    private readonly FileStream _stream;
    private readonly BinaryWriter _writer;
    private readonly Thread _writerThread;
    private readonly Thread? _pollThread;
    private readonly long _maxBytes;
    private readonly int _pollIntervalMicroseconds;

    // Guarded by _deviceLock, so a device can be detached with no probe still in flight.
    private AudioClient? _pollClient;
    private AudioClockClient? _pollClock;
    private int _generation;

    private CallbackTraceDevice? _device;
    private long _droppedCallbackRecords;
    private long _droppedPollRecords;
    private long _bytesWritten;
    private volatile bool _stopping;
    private volatile bool _closed;
    private int _disposed;

    /// <summary>
    /// Initializes a new instance of the <see cref="CallbackTraceRecorder"/> class and starts recording.
    /// </summary>
    /// <param name="filePath">The file to create.</param>
    /// <param name="pollIntervalMicroseconds">How often the polling thread samples; 0 turns it off.</param>
    /// <param name="maxBytes">Recording stops once the file reaches this size.</param>
    public CallbackTraceRecorder(string filePath, int pollIntervalMicroseconds = 1000, long maxBytes = 1L << 30)
    {
        FilePath = filePath;
        _pollIntervalMicroseconds = Math.Max(0, pollIntervalMicroseconds);
        _maxBytes = maxBytes;

        _stream = new FileStream(filePath, FileMode.Create, FileAccess.Write, FileShare.Read, 1 << 16);
        _writer = new BinaryWriter(_stream);
        WriteHeader();

        _writerThread = new Thread(WriterLoop) { IsBackground = true, Name = "CallbackTraceWriter" };
        _writerThread.Start();

        if (_pollIntervalMicroseconds > 0)
        {
            _pollThread = new Thread(PollLoop) { IsBackground = true, Name = "CallbackTracePoller" };
            _pollThread.Start();
        }
    }

    /// <summary>
    /// Gets the file being written.
    /// </summary>
    public string FilePath { get; }

    /// <summary>
    /// Gets the number of records discarded because a ring was full.
    /// </summary>
    public long DroppedRecords =>
        Interlocked.Read(ref _droppedCallbackRecords) + Interlocked.Read(ref _droppedPollRecords);

    /// <summary>
    /// Creates a recorder writing a new timestamped file in <paramref name="directory"/>.
    /// </summary>
    /// <param name="directory">The directory to write to; created if missing.</param>
    /// <param name="pollIntervalMicroseconds">How often the polling thread samples; 0 turns it off.</param>
    /// <param name="maxBytes">Recording stops once the file reaches this size.</param>
    /// <param name="error">Why no recorder was created, when the result is null.</param>
    /// <returns>The recorder, or null if the file could not be created.</returns>
    public static CallbackTraceRecorder? TryCreate(
        string directory,
        int pollIntervalMicroseconds,
        long maxBytes,
        out Exception? error)
    {
        try
        {
            Directory.CreateDirectory(directory);
            var name = "callback-trace-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + ".sscbt";
            error = null;
            return new CallbackTraceRecorder(Path.Combine(directory, name), pollIntervalMicroseconds, maxBytes);
        }
        catch (Exception ex)
        {
            error = ex;
            return null;
        }
    }

    /// <summary>
    /// Records one render callback. Called on the audio thread; never blocks.
    /// </summary>
    /// <param name="record">The record.</param>
    public void Record(in CallbackTraceRecord record)
    {
        if (_closed)
        {
            return;
        }

        if (!_callbackRing.TryWrite(in record))
        {
            Interlocked.Increment(ref _droppedCallbackRecords);
        }
    }

    /// <summary>
    /// Starts a new generation for a freshly initialized output and, if polling is on, points the
    /// polling thread at it.
    /// </summary>
    /// <param name="client">The initialized audio client, or null when it could not be reached.</param>
    /// <param name="sampleRate">The rate the client's frame counts are in.</param>
    /// <param name="channels">Channels per frame.</param>
    /// <returns>What the callback wrapper needs to probe the device for itself.</returns>
    public CallbackTraceDevice AttachDevice(AudioClient? client, int sampleRate, int channels)
    {
        var bufferFrames = 0;
        ulong clockFrequency = 0;
        AudioClockClient? clock = null;

        if (client != null)
        {
            try
            {
                bufferFrames = client.BufferSize;
            }
            catch (Exception)
            {
                bufferFrames = 0;
            }

            try
            {
                clock = client.AudioClockClient;
                clockFrequency = clock.Frequency;
            }
            catch (Exception)
            {
                clock = null;
                clockFrequency = 0;
            }
        }

        lock (_deviceLock)
        {
            _generation++;
            var device = new CallbackTraceDevice(client, clock, _generation, bufferFrames, sampleRate, channels, clockFrequency);
            _pollClient = _pollIntervalMicroseconds > 0 ? client : null;
            _pollClock = _pollIntervalMicroseconds > 0 ? clock : null;
            Volatile.Write(ref _device, device);
            return device;
        }
    }

    /// <summary>
    /// Stops the polling thread touching the current device. Returns only once no probe is in
    /// flight, so the caller may dispose the device straight after.
    /// </summary>
    public void DetachDevice()
    {
        lock (_deviceLock)
        {
            _pollClient = null;
            _pollClock = null;
        }
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        DetachDevice();
        _stopping = true;
        _pollThread?.Join(1000);

        // The writer thread closes the file itself on its way out.
        _writerThread.Join(3000);
    }

    private void WriteHeader()
    {
        _writer.Write(Magic);
        _writer.Write(FormatVersion);
        _writer.Write(HeaderLength);
        _writer.Write(Stopwatch.Frequency);
        _writer.Write(Stopwatch.GetTimestamp());
        var utcNow = DateTime.UtcNow;
        _writer.Write(utcNow.Ticks);
        _writer.Write(TimeZoneInfo.Local.GetUtcOffset(utcNow).Ticks);
        _writer.Write(_pollIntervalMicroseconds);
        _writer.Write(0);
        _writer.Flush();
        _bytesWritten = HeaderLength;
    }

    private void WriterLoop()
    {
        var lastMarkerGeneration = -1;
        var lastMarkerQpc = 0L;

        try
        {
            while (true)
            {
                // Read before draining, so the pass that sees the stop request still drains fully.
                var stopping = _stopping;

                var device = Volatile.Read(ref _device);
                var generation = device?.Generation ?? 0;
                var now = Stopwatch.GetTimestamp();
                if (generation != lastMarkerGeneration)
                {
                    WriteMarker(MarkerDeviceAttached, device);
                    lastMarkerGeneration = generation;
                    lastMarkerQpc = now;
                }
                else if (now - lastMarkerQpc >= Stopwatch.Frequency)
                {
                    WriteMarker(MarkerPeriodic, device);
                    lastMarkerQpc = now;
                }

                while (_callbackRing.TryRead(out var callback))
                {
                    WriteCallback(in callback);
                }

                while (_pollRing.TryRead(out var poll))
                {
                    WritePoll(in poll);
                }

                if (stopping || _bytesWritten >= _maxBytes)
                {
                    WriteMarker(MarkerClosing, device);
                    break;
                }

                _writer.Flush();
                Thread.Sleep(WriterIntervalMs);
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Callback trace writer stopped: {ex}");
        }
        finally
        {
            _closed = true;
            try
            {
                _writer.Flush();
                _writer.Dispose();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Callback trace close failed: {ex}");
            }
        }
    }

    private void WriteRecordHeader(byte type, int payloadLength)
    {
        _writer.Write(type);
        _writer.Write((byte)0);
        _writer.Write((ushort)payloadLength);
        _bytesWritten += 4 + payloadLength;
    }

    private void WriteMarker(int kind, CallbackTraceDevice? device)
    {
        WriteRecordHeader(RecordTypeMarker, MarkerPayloadLength);
        _writer.Write(Stopwatch.GetTimestamp());
        _writer.Write(DateTime.UtcNow.Ticks);
        _writer.Write(HighPrecisionTimer.Shared.GetCurrentTimeMicroseconds());
        _writer.Write(device?.Generation ?? 0);
        _writer.Write(kind);
        _writer.Write(device?.BufferFrames ?? 0);
        _writer.Write(device?.SampleRate ?? 0);
        _writer.Write(device?.Channels ?? 0);
        _writer.Write(0);
        _writer.Write(device?.ClockFrequency ?? 0UL);
        _writer.Write(Interlocked.Read(ref _droppedCallbackRecords));
        _writer.Write(Interlocked.Read(ref _droppedPollRecords));
    }

    private void WriteCallback(in CallbackTraceRecord r)
    {
        WriteRecordHeader(RecordTypeCallback, CallbackPayloadLength);
        _writer.Write(r.QpcStart);
        _writer.Write(r.QpcEnd);
        _writer.Write(r.QpcProbed);
        _writer.Write(r.Generation);
        _writer.Write(r.SamplesRequested);
        _writer.Write(r.SamplesReturned);
        _writer.Write(r.Padding);
        _writer.Write(r.ProbeStatus);
        _writer.Write(r.Flags);
        _writer.Write(r.DevicePosition);
        _writer.Write(r.DeviceQpc100Ns);
        _writer.Write(r.SyncErrorMicroseconds);
        _writer.Write(r.SmoothedSyncErrorMicroseconds);
        _writer.Write(r.SamplesReadSinceStart);
        _writer.Write(r.SamplesOutputSinceStart);
        _writer.Write(r.TotalSamplesRead);
        _writer.Write(r.SamplesDroppedForSync);
        _writer.Write(r.SamplesInsertedForSync);
        _writer.Write(r.HardSyncCount);
        _writer.Write(r.ReanchorCount);
        _writer.Write(r.UnderrunCount);
        _writer.Write(r.ElapsedSinceStartMs);
        _writer.Write(r.ClockDriftMs);
        _writer.Write(r.BufferedMs);
        _writer.Write(r.TargetPlaybackRate);
        _writer.Write(r.SourcePlaybackRate);
        _writer.Write(r.CorrectionMode);
        _writer.Write(r.Reserved);
    }

    private void WritePoll(in PollTraceRecord r)
    {
        WriteRecordHeader(RecordTypePoll, PollPayloadLength);
        _writer.Write(r.Qpc);
        _writer.Write(r.Padding);
        _writer.Write(r.ProbeStatus);
        _writer.Write(r.DevicePosition);
        _writer.Write(r.DeviceQpc100Ns);
    }

    private void PollLoop()
    {
        using var timer = HighResolutionWaitTimer.TryCreate();
        var lastPadding = int.MinValue;
        var unchanged = 0;

        while (!_stopping && !_closed)
        {
            if (timer != null)
            {
                timer.Wait(_pollIntervalMicroseconds);
            }
            else
            {
                Thread.Sleep(Math.Max(1, _pollIntervalMicroseconds / 1000));
            }

            var record = default(PollTraceRecord);
            var sampled = false;

            lock (_deviceLock)
            {
                var client = _pollClient;
                if (client != null)
                {
                    try
                    {
                        record.Qpc = Stopwatch.GetTimestamp();
                        record.Padding = client.CurrentPadding;
                        record.ProbeStatus = CallbackTraceRecord.StatusPadding;

                        var clock = _pollClock;
                        if (clock != null && clock.GetPosition(out var position, out var qpcPosition))
                        {
                            record.DevicePosition = position;
                            record.DeviceQpc100Ns = qpcPosition;
                            record.ProbeStatus |= CallbackTraceRecord.StatusDeviceClock;
                        }

                        sampled = true;
                    }
                    catch (Exception)
                    {
                        // The device went away (invalidated, or mid-teardown). Stop until the next attach.
                        _pollClient = null;
                        _pollClock = null;
                    }
                }
            }

            if (!sampled)
            {
                lastPadding = int.MinValue;
                Thread.Sleep(50);
                continue;
            }

            if (record.Padding == lastPadding && ++unchanged < PollKeepEvery)
            {
                continue;
            }

            lastPadding = record.Padding;
            unchanged = 0;
            if (!_pollRing.TryWrite(in record))
            {
                Interlocked.Increment(ref _droppedPollRecords);
            }
        }
    }
}

/// <summary>
/// One attached output, as the callback wrapper needs it: the device handles to probe and the
/// generation number its records carry.
/// </summary>
public sealed class CallbackTraceDevice
{
    /// <summary>
    /// Initializes a new instance of the <see cref="CallbackTraceDevice"/> class.
    /// </summary>
    /// <param name="client">The initialized audio client, if reachable.</param>
    /// <param name="clock">Its device clock, if available.</param>
    /// <param name="generation">The attachment's generation number.</param>
    /// <param name="bufferFrames">The endpoint buffer size in frames.</param>
    /// <param name="sampleRate">The rate frame counts are in.</param>
    /// <param name="channels">Channels per frame.</param>
    /// <param name="clockFrequency">The device clock's frequency (position units per second).</param>
    public CallbackTraceDevice(
        AudioClient? client,
        AudioClockClient? clock,
        int generation,
        int bufferFrames,
        int sampleRate,
        int channels,
        ulong clockFrequency)
    {
        Client = client;
        Clock = clock;
        Generation = generation;
        BufferFrames = bufferFrames;
        SampleRate = sampleRate;
        Channels = channels;
        ClockFrequency = clockFrequency;
    }

    /// <summary>Gets the initialized audio client, if reachable.</summary>
    public AudioClient? Client { get; }

    /// <summary>Gets the device clock, if available.</summary>
    public AudioClockClient? Clock { get; }

    /// <summary>Gets the attachment's generation number.</summary>
    public int Generation { get; }

    /// <summary>Gets the endpoint buffer size in frames.</summary>
    public int BufferFrames { get; }

    /// <summary>Gets the rate frame counts are in.</summary>
    public int SampleRate { get; }

    /// <summary>Gets the channels per frame.</summary>
    public int Channels { get; }

    /// <summary>Gets the device clock's frequency.</summary>
    public ulong ClockFrequency { get; }
}
