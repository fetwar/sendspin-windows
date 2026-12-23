// <copyright file="CallbackTraceTests.cs" company="Sendspin Windows Client">
// Licensed under the MIT License. See LICENSE file in the project root.
// </copyright>

using System.Text;
using NAudio.Wave;
using Sendspin.Windows.Services.Audio.Diagnostics;
using Xunit;

namespace Sendspin.Windows.Services.Tests.Audio;

/// <summary>
/// The callback trace is a diagnostic that runs on the audio thread, so what matters is that it
/// passes audio through untouched and that the file it writes can be read back record for record.
/// </summary>
public class CallbackTraceTests
{
    [Fact]
    public void Ring_ReturnsItemsInOrder_AndRefusesWhenFull()
    {
        var ring = new SpscRing<PollTraceRecord>(4);

        for (var i = 0; i < 4; i++)
        {
            Assert.True(ring.TryWrite(new PollTraceRecord { Padding = i }));
        }

        Assert.False(ring.TryWrite(new PollTraceRecord { Padding = 99 }));

        for (var i = 0; i < 4; i++)
        {
            Assert.True(ring.TryRead(out var item));
            Assert.Equal(i, item.Padding);
        }

        Assert.False(ring.TryRead(out _));
        Assert.True(ring.TryWrite(new PollTraceRecord { Padding = 5 }));
        Assert.True(ring.TryRead(out var last));
        Assert.Equal(5, last.Padding);
    }

    [Fact]
    public void Provider_PassesAudioThrough_AndRecordsEachCallback()
    {
        var path = TracePath("provider");
        var inner = new RampSampleProvider();
        int[] requests = [960, 960, 1920, 960];

        using (var recorder = new CallbackTraceRecorder(path, pollIntervalMicroseconds: 0))
        {
            var provider = new CallbackTraceSampleProvider(inner, recorder);
            provider.SetDevice(recorder.AttachDevice(null, 48000, 2));

            var expected = 0f;
            foreach (var count in requests)
            {
                var buffer = new float[count + 8];
                var read = provider.Read(buffer, 8, count);

                Assert.Equal(count, read);
                for (var i = 0; i < count; i++)
                {
                    Assert.Equal(expected, buffer[8 + i]);
                    expected += 1f;
                }
            }

            Assert.Same(inner.WaveFormat, provider.WaveFormat);
        }

        var trace = TraceFile.Read(path);

        Assert.Equal(requests, trace.Callbacks.Select(c => c.SamplesRequested).ToArray());
        Assert.All(trace.Callbacks, c =>
        {
            Assert.Equal(c.SamplesRequested, c.SamplesReturned);
            Assert.Equal(1, c.Generation);
            Assert.Equal(-1, c.Padding);
            Assert.Equal(0, c.ProbeStatus);
            Assert.True(c.QpcEnd >= c.QpcStart);
            Assert.True(c.QpcProbed >= c.QpcEnd);
        });
        Assert.True(trace.Callbacks.Zip(trace.Callbacks.Skip(1)).All(p => p.Second.QpcStart >= p.First.QpcStart));
    }

    [Fact]
    public void File_RoundTripsEveryField_AndIsFramedByMarkers()
    {
        var path = TracePath("roundtrip");
        var record = new CallbackTraceRecord
        {
            QpcStart = 1001,
            QpcEnd = 1002,
            QpcProbed = 1003,
            Generation = 7,
            SamplesRequested = 960,
            SamplesReturned = 958,
            Padding = 4320,
            ProbeStatus = 7,
            Flags = 5,
            DevicePosition = 123456789012UL,
            DeviceQpc100Ns = 987654321098UL,
            SyncErrorMicroseconds = -9970,
            SmoothedSyncErrorMicroseconds = -5012.5,
            SamplesReadSinceStart = 11,
            SamplesOutputSinceStart = 12,
            TotalSamplesRead = 13,
            SamplesDroppedForSync = 14,
            SamplesInsertedForSync = 15,
            HardSyncCount = 16,
            ReanchorCount = 17,
            UnderrunCount = 18,
            ElapsedSinceStartMs = 19.5,
            ClockDriftMs = -0.25,
            BufferedMs = 3500.75,
            TargetPlaybackRate = 1.00001,
            SourcePlaybackRate = 0.99999,
            CorrectionMode = 1,
            Reserved = 0,
        };

        const int count = 300;
        using (var recorder = new CallbackTraceRecorder(path, pollIntervalMicroseconds: 0))
        {
            recorder.AttachDevice(null, 48000, 2);
            for (var i = 0; i < count; i++)
            {
                var r = record;
                r.QpcStart += i;
                recorder.Record(in r);
            }

            Assert.Equal(0L, recorder.DroppedRecords);
        }

        var trace = TraceFile.Read(path);

        Assert.Equal(CallbackTraceRecorder.FormatVersion, trace.Version);
        Assert.Equal(System.Diagnostics.Stopwatch.Frequency, trace.StopwatchFrequency);
        Assert.Equal(count, trace.Callbacks.Count);
        Assert.Equal(record, trace.Callbacks[0]);
        Assert.Equal(record.QpcStart + count - 1, trace.Callbacks[^1].QpcStart);

        Assert.NotEmpty(trace.Markers);
        Assert.Equal(CallbackTraceRecorder.MarkerClosing, trace.Markers[^1].Kind);
        Assert.Contains(trace.Markers, m => m.Kind == CallbackTraceRecorder.MarkerDeviceAttached && m.Generation == 1 && m.SampleRate == 48000 && m.Channels == 2);
    }

    /// <summary>
    /// Where a test writes its trace. CI sets SENDSPIN_TRACE_SAMPLE_DIR so the Python reader in
    /// tools/diag can be run against a file this code produced.
    /// </summary>
    private static string TracePath(string name)
    {
        var directory = Environment.GetEnvironmentVariable("SENDSPIN_TRACE_SAMPLE_DIR");
        if (string.IsNullOrWhiteSpace(directory))
        {
            directory = Path.Combine(Path.GetTempPath(), "sendspin-trace-tests-" + Guid.NewGuid().ToString("N"));
        }

        Directory.CreateDirectory(directory);
        return Path.Combine(directory, name + ".sscbt");
    }

    private sealed class RampSampleProvider : ISampleProvider
    {
        private float _next;

        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(48000, 2);

        public int Read(float[] buffer, int offset, int count)
        {
            for (var i = 0; i < count; i++)
            {
                buffer[offset + i] = _next;
                _next += 1f;
            }

            return count;
        }
    }

    private sealed record Marker(int Generation, int Kind, int BufferFrames, int SampleRate, int Channels);

    /// <summary>
    /// An independent reader of the trace format, mirroring tools/diag/callback_trace.py.
    /// </summary>
    private sealed class TraceFile
    {
        public int Version { get; private set; }

        public long StopwatchFrequency { get; private set; }

        public List<CallbackTraceRecord> Callbacks { get; } = [];

        public List<Marker> Markers { get; } = [];

        public static TraceFile Read(string path)
        {
            var trace = new TraceFile();
            using var stream = File.OpenRead(path);
            using var reader = new BinaryReader(stream);

            Assert.Equal("SSCBTRC1", Encoding.ASCII.GetString(reader.ReadBytes(8)));
            trace.Version = reader.ReadInt32();
            var headerLength = reader.ReadInt32();
            Assert.Equal(CallbackTraceRecorder.HeaderLength, headerLength);
            trace.StopwatchFrequency = reader.ReadInt64();
            stream.Position = headerLength;

            while (stream.Position < stream.Length)
            {
                var type = reader.ReadByte();
                reader.ReadByte();
                var length = reader.ReadUInt16();
                var end = stream.Position + length;

                if (type == CallbackTraceRecorder.RecordTypeCallback)
                {
                    Assert.Equal(CallbackTraceRecorder.CallbackPayloadLength, length);
                    trace.Callbacks.Add(new CallbackTraceRecord
                    {
                        QpcStart = reader.ReadInt64(),
                        QpcEnd = reader.ReadInt64(),
                        QpcProbed = reader.ReadInt64(),
                        Generation = reader.ReadInt32(),
                        SamplesRequested = reader.ReadInt32(),
                        SamplesReturned = reader.ReadInt32(),
                        Padding = reader.ReadInt32(),
                        ProbeStatus = reader.ReadInt32(),
                        Flags = reader.ReadInt32(),
                        DevicePosition = reader.ReadUInt64(),
                        DeviceQpc100Ns = reader.ReadUInt64(),
                        SyncErrorMicroseconds = reader.ReadInt64(),
                        SmoothedSyncErrorMicroseconds = reader.ReadDouble(),
                        SamplesReadSinceStart = reader.ReadInt64(),
                        SamplesOutputSinceStart = reader.ReadInt64(),
                        TotalSamplesRead = reader.ReadInt64(),
                        SamplesDroppedForSync = reader.ReadInt64(),
                        SamplesInsertedForSync = reader.ReadInt64(),
                        HardSyncCount = reader.ReadInt64(),
                        ReanchorCount = reader.ReadInt64(),
                        UnderrunCount = reader.ReadInt64(),
                        ElapsedSinceStartMs = reader.ReadDouble(),
                        ClockDriftMs = reader.ReadDouble(),
                        BufferedMs = reader.ReadDouble(),
                        TargetPlaybackRate = reader.ReadDouble(),
                        SourcePlaybackRate = reader.ReadDouble(),
                        CorrectionMode = reader.ReadInt32(),
                        Reserved = reader.ReadInt32(),
                    });
                }
                else if (type == CallbackTraceRecorder.RecordTypeMarker)
                {
                    Assert.Equal(CallbackTraceRecorder.MarkerPayloadLength, length);
                    reader.ReadInt64();
                    reader.ReadInt64();
                    reader.ReadInt64();
                    var generation = reader.ReadInt32();
                    var kind = reader.ReadInt32();
                    var bufferFrames = reader.ReadInt32();
                    var sampleRate = reader.ReadInt32();
                    var channels = reader.ReadInt32();
                    trace.Markers.Add(new Marker(generation, kind, bufferFrames, sampleRate, channels));
                }

                Assert.True(stream.Position <= end, "A record was read past its declared length.");
                stream.Position = end;
            }

            return trace;
        }
    }
}
