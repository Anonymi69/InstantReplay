using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace InstantReplay.Core;

/// <summary>
/// Reads presentation duration from MP4 files, including fragmented MP4 recordings
/// where the movie header duration is zero and the real length is the sum of
/// sample durations in the track run boxes. Malformed/truncated files return false
/// so playback can reject them before handing them to Media Foundation.
/// </summary>
public static class Mp4DurationReader
{
    private const int MaxPayloadBytes = 8 * 1024 * 1024;

    public static double TryReadSeconds(string path)
    {
        TryReadSeconds(path, out double seconds, out _);
        return seconds;
    }

    public static bool TryReadSeconds(string path, out double seconds, out bool usable)
    {
        seconds = 0;
        usable = false;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);

            long length = stream.Length;
            uint movieTimescale = 0;
            long headerTicks = 0;
            var trackTimescales = new Dictionary<uint, uint>();
            var trackTicks = new Dictionary<uint, long>();
            var defaultDurations = new Dictionary<uint, uint>();
            bool hasMoov = false;
            bool hasMoof = false;

            var boxes = EnumerateBoxes(stream, 0, length).ToList();
            foreach (var box in boxes)
            {
                if (box.Type == "moov")
                {
                    hasMoov = true;
                    ReadMovieBox(stream, box, ref movieTimescale, ref headerTicks,
                        trackTimescales, defaultDurations);
                }
                else if (box.Type == "moof")
                {
                    hasMoof = true;
                    ReadFragmentBox(stream, box, trackTicks, defaultDurations);
                }
            }

            double headerSeconds = headerTicks > 0 && movieTimescale > 0
                ? headerTicks / (double)movieTimescale
                : 0;
            double fragmentSeconds = MaxTrackSeconds(trackTicks, trackTimescales, movieTimescale);
            seconds = Math.Max(headerSeconds, fragmentSeconds);

            // A complete file should end exactly on a top-level box boundary. A truncated
            // tail means the recorder was killed mid-write; MF often hangs on those files.
            bool complete = boxes.Count > 0 && boxes[boxes.Count - 1].PayloadEnd == length;
            usable = seconds > 0 && complete && (hasMoov || hasMoof);
            return usable;
        }
        catch
        {
            seconds = 0;
            usable = false;
            return false;
        }
    }

    private static double MaxTrackSeconds(Dictionary<uint, long> trackTicks,
        Dictionary<uint, uint> trackTimescales, uint movieTimescale)
    {
        double max = 0;
        foreach (var entry in trackTicks)
        {
            uint timescale = trackTimescales.TryGetValue(entry.Key, out uint trackScale) && trackScale > 0
                ? trackScale
                : movieTimescale;
            if (timescale == 0 || entry.Value <= 0) continue;

            double seconds = entry.Value / (double)timescale;
            if (seconds > max) max = seconds;
        }
        return max;
    }

    private static void ReadMovieBox(FileStream stream, Box box, ref uint movieTimescale, ref long headerTicks,
        Dictionary<uint, uint> trackTimescales, Dictionary<uint, uint> defaultDurations)
    {
        foreach (var child in EnumerateBoxes(stream, box.PayloadStart, box.PayloadEnd))
        {
            if (child.Type == "mvhd")
            {
                byte[] data = ReadPayload(stream, child);
                if (data.Length >= 32 && data[0] == 0)
                {
                    if (movieTimescale == 0) movieTimescale = ReadUInt32(data, 12);
                    if (headerTicks == 0) headerTicks = ReadUInt32(data, 16);
                }
                else if (data.Length >= 36 && data[0] == 1)
                {
                    if (movieTimescale == 0) movieTimescale = ReadUInt32(data, 20);
                    if (headerTicks == 0) headerTicks = (long)ReadUInt64(data, 24);
                }
            }
            else if (child.Type == "mvex")
            {
                foreach (var mvexChild in EnumerateBoxes(stream, child.PayloadStart, child.PayloadEnd))
                {
                    if (mvexChild.Type != "trex") continue;
                    byte[] data = ReadPayload(stream, mvexChild);
                    // trex: version/flags, track_ID, default_sample_description_index,
                    // default_sample_duration, ...
                    if (data.Length < 16) continue;
                    uint trackId = ReadUInt32(data, 4);
                    uint duration = ReadUInt32(data, 12);
                    if (trackId != 0 && duration != 0) defaultDurations[trackId] = duration;
                }
            }
            else if (child.Type == "trak")
            {
                uint trackId = 0;
                uint mediaTimescale = 0;
                foreach (var trackChild in EnumerateBoxes(stream, child.PayloadStart, child.PayloadEnd))
                {
                    if (trackChild.Type == "tkhd")
                    {
                        byte[] data = ReadPayload(stream, trackChild);
                        if (data.Length >= 16 && data[0] == 0)
                            trackId = ReadUInt32(data, 12);
                        else if (data.Length >= 24 && data[0] == 1)
                            trackId = ReadUInt32(data, 20);
                    }
                    else if (trackChild.Type == "mdia")
                    {
                        foreach (var mediaChild in EnumerateBoxes(stream, trackChild.PayloadStart, trackChild.PayloadEnd))
                        {
                            if (mediaChild.Type != "mdhd") continue;
                            byte[] data = ReadPayload(stream, mediaChild);
                            if (data.Length >= 16 && data[0] == 0)
                                mediaTimescale = ReadUInt32(data, 12);
                            else if (data.Length >= 24 && data[0] == 1)
                                mediaTimescale = ReadUInt32(data, 20);
                        }
                    }
                }

                if (trackId != 0 && mediaTimescale != 0)
                    trackTimescales[trackId] = mediaTimescale;
                if (movieTimescale == 0 && mediaTimescale != 0)
                    movieTimescale = mediaTimescale;
            }
        }
    }

    private static void ReadFragmentBox(FileStream stream, Box box, Dictionary<uint, long> trackTicks,
        IReadOnlyDictionary<uint, uint> defaultDurations)
    {
        foreach (var child in EnumerateBoxes(stream, box.PayloadStart, box.PayloadEnd))
        {
            if (child.Type != "traf") continue;

            uint trackId = 0;
            uint defaultDuration = 0;
            foreach (var trackChild in EnumerateBoxes(stream, child.PayloadStart, child.PayloadEnd))
            {
                if (trackChild.Type == "tfhd")
                {
                    byte[] data = ReadPayload(stream, trackChild);
                    // tfhd payload: version + flags (3 bytes), track_ID, optional fields.
                    if (data.Length < 8) continue;
                    trackId = ReadUInt32(data, 4);
                    int flags = (data[1] << 16) | (data[2] << 8) | data[3];
                    int offset = 8;
                    if ((flags & 0x000001) != 0) offset += 8; // base-data-offset
                    if ((flags & 0x000002) != 0) offset += 4; // sample-description-index
                    if ((flags & 0x000008) != 0 && offset + 4 <= data.Length)
                        defaultDuration = ReadUInt32(data, offset);
                }
                else if (trackChild.Type == "trun")
                {
                    byte[] data = ReadPayload(stream, trackChild);
                    uint fallback = defaultDuration;
                    if (fallback == 0 && trackId != 0 &&
                        defaultDurations.TryGetValue(trackId, out uint trexDuration))
                        fallback = trexDuration;

                    long ticks = ReadTrackRunTicks(data, fallback);
                    if (ticks > 0)
                    {
                        trackTicks.TryGetValue(trackId, out long existing);
                        trackTicks[trackId] = existing + ticks;
                    }
                }
            }
        }
    }

    private static long ReadTrackRunTicks(byte[] data, uint defaultDuration)
    {
        if (data.Length < 8) return 0;

        int version = data[0];
        int flags = (data[1] << 16) | (data[2] << 8) | data[3];
        int offset = 4;
        uint sampleCount = ReadUInt32(data, offset);
        offset += 4;

        if ((flags & 0x000001) != 0) offset += 4; // data_offset
        if ((flags & 0x000004) != 0) offset += 4; // first_sample_flags
        if (offset > data.Length) return 0;

        bool hasDuration = (flags & 0x000100) != 0;
        if (!hasDuration && defaultDuration == 0) return 0;

        int stride = 0;
        if (hasDuration) stride += 4;
        if ((flags & 0x000200) != 0) stride += 4; // sample_size
        if ((flags & 0x000400) != 0) stride += 4; // sample_flags
        if ((flags & 0x000800) != 0) stride += 4; // sample_composition_time_offset

        // Bound the loop by the bytes actually present. A corrupt sample_count (up to
        // 4 billion) must never be allowed to drive an unbounded read loop.
        long availableSamples = stride > 0 ? (data.Length - offset) / stride : 0;
        if (sampleCount > availableSamples) return 0;
        int count = (int)sampleCount;

        long total = 0;
        for (int i = 0; i < count; i++)
        {
            uint duration = defaultDuration;
            if (hasDuration)
            {
                duration = ReadUInt32(data, offset);
                offset += 4;
            }
            if ((flags & 0x000200) != 0) offset += 4;
            if ((flags & 0x000400) != 0) offset += 4;
            if ((flags & 0x000800) != 0) offset += 4;
            if (offset > data.Length) return 0;
            total += duration;
        }
        return version == 0 || version == 1 ? total : 0;
    }

    private static byte[] ReadPayload(FileStream stream, Box box)
    {
        long length = box.PayloadEnd - box.PayloadStart;
        if (length <= 0 || length > MaxPayloadBytes) return Array.Empty<byte>();
        var data = new byte[(int)length];
        stream.Position = box.PayloadStart;
        int read = 0;
        while (read < data.Length)
        {
            int n = stream.Read(data, read, data.Length - read);
            if (n <= 0) break;
            read += n;
        }
        return read == data.Length ? data : Array.Empty<byte>();
    }

    private static IEnumerable<Box> EnumerateBoxes(FileStream stream, long start, long end)
    {
        long position = start;
        while (position + 8 <= end)
        {
            stream.Position = position;
            byte[] header = ReadBytes(stream, 8);
            if (header.Length < 8) yield break;

            long size = ReadUInt32(header, 0);
            string type = Encoding.ASCII.GetString(header, 4, 4);
            int headerSize = 8;

            if (size == 1)
            {
                byte[] extended = ReadBytes(stream, 8);
                if (extended.Length < 8) yield break;
                size = (long)ReadUInt64(extended, 0);
                headerSize = 16;
            }
            else if (size == 0)
            {
                size = end - position;
            }

            if (size < headerSize || position + size > end) yield break;

            yield return new Box(type, position + headerSize, position + size);
            position += size;
        }
    }

    private static byte[] ReadBytes(FileStream stream, int count)
    {
        var data = new byte[count];
        int read = 0;
        while (read < count)
        {
            int n = stream.Read(data, read, count - read);
            if (n <= 0) break;
            read += n;
        }
        return read == count ? data : Array.Empty<byte>();
    }

    private static uint ReadUInt32(byte[] data, int offset) =>
        (uint)((data[offset] << 24) | (data[offset + 1] << 16) | (data[offset + 2] << 8) | data[offset + 3]);

    private static ulong ReadUInt64(byte[] data, int offset) =>
        ((ulong)ReadUInt32(data, offset) << 32) | ReadUInt32(data, offset + 4);

    private readonly struct Box
    {
        public Box(string type, long payloadStart, long payloadEnd)
        {
            Type = type;
            PayloadStart = payloadStart;
            PayloadEnd = payloadEnd;
        }

        public string Type { get; }
        public long PayloadStart { get; }
        public long PayloadEnd { get; }
    }
}
