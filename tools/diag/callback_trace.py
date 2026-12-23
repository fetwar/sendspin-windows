#!/usr/bin/env python3
"""Reader for the callback trace files (.sscbt) written by CallbackTraceRecorder.

Standard library only.

    python callback_trace.py summary <file.sscbt>
    python callback_trace.py csv <file.sscbt> <output-directory>

`summary` prints what the file holds and a first look at the render callbacks.
`csv` writes callbacks.csv, polls.csv and markers.csv for use in other tools.

The layout mirrors src/Sendspin.Windows.Services/Audio/Diagnostics/CallbackTraceRecorder.cs:
a 56-byte header, then records of [type:u8][0:u8][payloadLength:u16][payload], little-endian.
"""

import collections
import csv
import datetime
import os
import statistics
import struct
import sys

MAGIC = b"SSCBTRC1"
HEADER = struct.Struct("<8siiqqqqii")

TYPE_CALLBACK, TYPE_POLL, TYPE_MARKER = 1, 2, 3

CALLBACK = struct.Struct("<qqqiiiiiiQQqdqqqqqqqqdddddii")
CALLBACK_FIELDS = (
    "qpc_start qpc_end qpc_probed generation samples_requested samples_returned padding "
    "probe_status flags device_position device_qpc_100ns sync_error_us smoothed_sync_error_us "
    "samples_read_since_start samples_output_since_start total_samples_read "
    "samples_dropped_for_sync samples_inserted_for_sync hard_sync_count reanchor_count "
    "underrun_count elapsed_since_start_ms clock_drift_ms buffered_ms target_playback_rate "
    "source_playback_rate correction_mode reserved"
).split()

POLL = struct.Struct("<qiiQQ")
POLL_FIELDS = "qpc padding probe_status device_position device_qpc_100ns".split()

MARKER = struct.Struct("<qqqiiiiiiQqq")
MARKER_FIELDS = (
    "qpc utc_ticks sdk_time_us generation kind buffer_frames sample_rate channels reserved "
    "clock_frequency dropped_callback_records dropped_poll_records"
).split()

Callback = collections.namedtuple("Callback", CALLBACK_FIELDS)
Poll = collections.namedtuple("Poll", POLL_FIELDS)
Marker = collections.namedtuple("Marker", MARKER_FIELDS)

STATUS_PADDING, STATUS_DEVICE_CLOCK, STATUS_BUFFER_STATS = 1, 2, 4
MARKER_KINDS = {1: "attached", 2: "periodic", 3: "closing"}
CORRECTION_MODES = {0: "None", 1: "Resampling", 2: "Dropping", 3: "Inserting"}

# .NET ticks (100 ns since 0001-01-01) at the Unix epoch.
DOTNET_EPOCH_TICKS = 621355968000000000


class Trace:
    def __init__(self, path):
        with open(path, "rb") as handle:
            data = handle.read()

        if len(data) < HEADER.size:
            raise ValueError("file is shorter than a trace header")

        (magic, self.version, self.header_length, self.qpc_frequency, self.start_qpc,
         self.start_utc_ticks, self.utc_offset_ticks, self.poll_interval_us, _) = HEADER.unpack_from(data, 0)
        if magic != MAGIC:
            raise ValueError("not a callback trace file (bad magic)")
        if self.version != 1:
            raise ValueError("unsupported trace version %d" % self.version)

        self.callbacks, self.polls, self.markers = [], [], []
        self.truncated = False
        self.unknown_records = 0

        offset = self.header_length
        while offset + 4 <= len(data):
            record_type, _, length = struct.unpack_from("<BBH", data, offset)
            offset += 4
            if offset + length > len(data):
                # The application was killed mid-write; everything before this is intact.
                self.truncated = True
                break
            if record_type == TYPE_CALLBACK and length == CALLBACK.size:
                self.callbacks.append(Callback._make(CALLBACK.unpack_from(data, offset)))
            elif record_type == TYPE_POLL and length == POLL.size:
                self.polls.append(Poll._make(POLL.unpack_from(data, offset)))
            elif record_type == TYPE_MARKER and length == MARKER.size:
                self.markers.append(Marker._make(MARKER.unpack_from(data, offset)))
            else:
                self.unknown_records += 1
            offset += length

    def seconds(self, qpc):
        """Seconds since the trace started, for a raw performance-counter value."""
        return (qpc - self.start_qpc) / self.qpc_frequency

    def local_time(self, qpc):
        """Local wall-clock time for a raw performance-counter value (for matching log lines)."""
        ticks = self.start_utc_ticks + self.utc_offset_ticks + int(self.seconds(qpc) * 10_000_000)
        return datetime.datetime(1970, 1, 1) + datetime.timedelta(
            microseconds=(ticks - DOTNET_EPOCH_TICKS) / 10)


def percentile(sorted_values, fraction):
    if not sorted_values:
        return float("nan")
    index = min(len(sorted_values) - 1, max(0, int(round(fraction * (len(sorted_values) - 1)))))
    return sorted_values[index]


def describe(label, values, unit=""):
    if not values:
        print("  %-28s (none)" % label)
        return
    ordered = sorted(values)
    print("  %-28s min %.3f  p1 %.3f  median %.3f  p99 %.3f  max %.3f %s" % (
        label, ordered[0], percentile(ordered, 0.01), statistics.median(ordered),
        percentile(ordered, 0.99), ordered[-1], unit))


def summary(path):
    trace = Trace(path)
    print("file            %s" % path)
    print("format version  %d" % trace.version)
    print("qpc frequency   %d Hz" % trace.qpc_frequency)
    print("started (local) %s" % trace.local_time(trace.start_qpc))
    print("poll interval   %d us" % trace.poll_interval_us)
    print("records         %d callbacks, %d polls, %d markers%s%s" % (
        len(trace.callbacks), len(trace.polls), len(trace.markers),
        ", TRUNCATED tail" if trace.truncated else "",
        ", %d unknown" % trace.unknown_records if trace.unknown_records else ""))

    if trace.markers:
        last = trace.markers[-1]
        print("last marker     %s, dropped %d callback / %d poll records" % (
            MARKER_KINDS.get(last.kind, last.kind), last.dropped_callback_records, last.dropped_poll_records))

    for marker in trace.markers:
        if marker.kind == 1:
            print("attach          generation %d at %s: buffer %d frames, %d Hz, %d ch, device clock %d Hz" % (
                marker.generation, trace.local_time(marker.qpc).time(), marker.buffer_frames,
                marker.sample_rate, marker.channels, marker.clock_frequency))

    channels = {m.generation: (m.channels or 2) for m in trace.markers if m.kind == 1}
    by_generation = collections.defaultdict(list)
    for callback in trace.callbacks:
        by_generation[callback.generation].append(callback)

    for generation, callbacks in sorted(by_generation.items()):
        ch = channels.get(generation, 2)
        span = trace.seconds(callbacks[-1].qpc_start) - trace.seconds(callbacks[0].qpc_start)
        print()
        print("generation %d: %d callbacks over %.1f s (%s to %s)" % (
            generation, len(callbacks), span,
            trace.local_time(callbacks[0].qpc_start).time(), trace.local_time(callbacks[-1].qpc_start).time()))

        intervals = [(b.qpc_start - a.qpc_start) * 1000.0 / trace.qpc_frequency
                     for a, b in zip(callbacks, callbacks[1:])]
        describe("callback interval", intervals, "ms")
        describe("time in chain", [(c.qpc_end - c.qpc_start) * 1000.0 / trace.qpc_frequency for c in callbacks], "ms")
        describe("time in probes", [(c.qpc_probed - c.qpc_end) * 1000.0 / trace.qpc_frequency for c in callbacks], "ms")

        frames = collections.Counter(c.samples_requested // ch for c in callbacks)
        print("  frames requested             %s" % ", ".join(
            "%d x%d" % (size, count) for size, count in frames.most_common(8)))

        with_stats = [c for c in callbacks if c.probe_status & STATUS_BUFFER_STATS]
        if with_stats:
            describe("raw sync error", [c.sync_error_us / 1000.0 for c in with_stats], "ms")
            describe("smoothed sync error", [c.smoothed_sync_error_us / 1000.0 for c in with_stats], "ms")
            hard_syncs = with_stats[-1].hard_sync_count - with_stats[0].hard_sync_count
            print("  hard syncs in this span      %d (counter %d -> %d)" % (
                hard_syncs, with_stats[0].hard_sync_count, with_stats[-1].hard_sync_count))
            modes = collections.Counter(c.correction_mode for c in with_stats)
            print("  correction mode              %s" % ", ".join(
                "%s x%d" % (CORRECTION_MODES.get(mode, mode), count) for mode, count in modes.most_common()))

        with_clock = [c for c in callbacks if c.probe_status & STATUS_DEVICE_CLOCK]
        print("  device clock readings        %d of %d callbacks" % (len(with_clock), len(callbacks)))
        with_padding = [c for c in callbacks if c.probe_status & STATUS_PADDING]
        if with_padding:
            padding = collections.Counter(c.padding for c in with_padding)
            print("  padding after read           %s" % ", ".join(
                "%d x%d" % (size, count) for size, count in padding.most_common(8)))

    return 0


def export_csv(path, directory):
    trace = Trace(path)
    os.makedirs(directory, exist_ok=True)
    for name, fields, rows, time_field in (
            ("callbacks.csv", CALLBACK_FIELDS, trace.callbacks, "qpc_start"),
            ("polls.csv", POLL_FIELDS, trace.polls, "qpc"),
            ("markers.csv", MARKER_FIELDS, trace.markers, "qpc")):
        with open(os.path.join(directory, name), "w", newline="") as handle:
            writer = csv.writer(handle)
            writer.writerow(["t_seconds"] + fields)
            for row in rows:
                writer.writerow(["%.7f" % trace.seconds(getattr(row, time_field))] + list(row))
        print("wrote %s (%d rows)" % (os.path.join(directory, name), len(rows)))
    return 0


def main(argv):
    if len(argv) == 3 and argv[1] == "summary":
        return summary(argv[2])
    if len(argv) == 4 and argv[1] == "csv":
        return export_csv(argv[2], argv[3])
    print(__doc__)
    return 2


if __name__ == "__main__":
    sys.exit(main(sys.argv))
