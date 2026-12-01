using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using InstantReplay.Services;

namespace InstantReplay.Core
{
    /// <summary>
    /// A writable stream that keeps a time-bounded, fragmented-MP4 replay buffer.
    /// ScreenRecorderLib writes a live fMP4 stream into it; replay saves are made
    /// by copying a keyframe-aligned suffix, without re-encoding.
    /// </summary>
    internal sealed class FragmentedMp4ReplayStream : Stream, IDisposable
    {
        private const int MovieTimescale = 1000;
        private const int SampleNonSyncFlag = 0x00010000;
        private const int TfhdBaseDataOffsetPresent = 0x000001;
        private const int TfhdDefaultSampleDurationPresent = 0x000008;
        private const int TfhdDefaultBaseIsMoof = 0x020000;
        private const int TrunDataOffsetPresent = 0x000001;
        private const int TrunFirstSampleFlagsPresent = 0x000004;
        private const int TrunSampleDurationPresent = 0x000100;
        private const int TrunSampleSizePresent = 0x000200;
        private const int TrunSampleFlagsPresent = 0x000400;
        private const int TrunSampleCompositionOffsetPresent = 0x000800;

        private readonly object _sync = new object();
        private string _filePath;
        private readonly int _ringSeconds;
        private readonly long _byteBudget;
        private readonly List<byte> _pending = new List<byte>();
        private readonly Dictionary<uint, TrackInfo> _tracks = new Dictionary<uint, TrackInfo>();

        private FileStream _file;
        private byte[] _initSegment = Array.Empty<byte>();
        private readonly List<FragmentInfo> _fragments = new List<FragmentInfo>();
        private long _pendingStart;
        private long _position;
        private double _duration;
        private bool _sawFirstMoof;
        private bool _disposed;
        private bool _compacting;
        private bool _saving;
        private int _generation;
        private Task? _compactionTask;

        public FragmentedMp4ReplayStream(int ringSeconds, long byteBudget)
        {
            _ringSeconds = Math.Max(1, ringSeconds);
            _byteBudget = Math.Max(64L * 1024 * 1024, byteBudget);
            _filePath = Path.Combine(Path.GetTempPath(),
                $"instantreplay-ring-{ProcessId}-{Guid.NewGuid():N}.mp4");
            _file = new FileStream(_filePath, FileMode.CreateNew, FileAccess.ReadWrite,
                FileShare.ReadWrite | FileShare.Delete, 1024 * 1024, FileOptions.SequentialScan);
        }

        private static int ProcessId => System.Diagnostics.Process.GetCurrentProcess().Id;

        public double DurationSeconds
        {
            get { lock (_sync) return _duration; }
        }

        public int FragmentCount
        {
            get { lock (_sync) return _fragments.Count; }
        }

        public override bool CanRead => false;
        public override bool CanSeek => true;
        public override bool CanWrite => true;

        public override long Length
        {
            get { lock (_sync) return _file.Length; }
        }

        public override long Position
        {
            get { lock (_sync) return _position; }
            set { lock (_sync) { _position = Math.Max(0, value); } }
        }

        public override void Flush()
        {
            lock (_sync)
            {
                if (!_disposed) _file.Flush();
            }
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            throw new NotSupportedException("The replay buffer stream is write-only.");
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            lock (_sync)
            {
                switch (origin)
                {
                    case SeekOrigin.Begin:
                        _position = offset;
                        break;
                    case SeekOrigin.Current:
                        _position += offset;
                        break;
                    case SeekOrigin.End:
                        _position = _file.Length + offset;
                        break;
                    default:
                        throw new ArgumentOutOfRangeException(nameof(origin));
                }

                if (_position < 0) throw new IOException("Negative stream position.");
                if (_position > _file.Length) _file.SetLength(_position);
                return _position;
            }
        }

        public override void SetLength(long value)
        {
            lock (_sync)
            {
                if (value < 0) throw new ArgumentOutOfRangeException(nameof(value));
                _file.SetLength(value);
                _position = value;
                if (value == 0)
                {
                    Interlocked.Increment(ref _generation);
                    ResetMetadata();
                }
            }
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            if (buffer == null) throw new ArgumentNullException(nameof(buffer));
            if (offset < 0 || count < 0 || offset + count > buffer.Length)
                throw new ArgumentOutOfRangeException();

            lock (_sync)
            {
                if (_disposed) throw new ObjectDisposedException(nameof(FragmentedMp4ReplayStream));
                _file.Position = _position;
                if (_pending.Count == 0) _pendingStart = _position;
                _file.Write(buffer, offset, count);
                for (int i = 0; i < count; i++) _pending.Add(buffer[offset + i]);
                _position += count;
                ProcessPending();
            }
        }

        public void SaveReplay(string outputPath, double secondsBack)
        {
            if (string.IsNullOrWhiteSpace(outputPath)) throw new ArgumentException("Output path is required.", nameof(outputPath));
            if (secondsBack <= 0) throw new ArgumentOutOfRangeException(nameof(secondsBack));

            var directory = Path.GetDirectoryName(Path.GetFullPath(outputPath));
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            var tempOutput = outputPath + ".part";

            Task? compaction;
            lock (_sync)
            {
                if (_disposed) throw new ObjectDisposedException(nameof(FragmentedMp4ReplayStream));
                if (_fragments.Count == 0 || _initSegment.Length == 0)
                    throw new InvalidOperationException("No replay frames are available.");

                // Block new compactions and let an existing one finish before snapshotting.
                // The recorder callback must be free to keep writing while we copy the clip.
                _saving = true;
                compaction = _compactionTask;
            }

            try
            {
                if (compaction != null && !compaction.IsCompleted)
                {
                    try
                    {
                        if (!compaction.Wait(TimeSpan.FromSeconds(10)))
                            throw new IOException("Timed out waiting for replay buffer compaction.");
                    }
                    catch (AggregateException ex)
                    {
                        Logger.Warn($"[Ring] Previous compaction failed before save: {ex.InnerException?.Message ?? ex.Message}");
                    }
                }

                byte[] initSegment;
                List<FragmentInfo> fragments;
                Dictionary<uint, TrackInfo> trackInfos;
                double duration;
                FileStream source;
                lock (_sync)
                {
                    if (_disposed) throw new ObjectDisposedException(nameof(FragmentedMp4ReplayStream));
                    if (_fragments.Count == 0 || _initSegment.Length == 0)
                        throw new InvalidOperationException("No replay frames are available.");

                    // ScreenRecorderLib writes through a buffered FileStream. Flush before a
                    // second handle reads the ring, otherwise the tail can look truncated.
                    // Open the source while holding the lock so a compaction cannot swap
                    // and delete the file between the snapshot and the open.
                    _file.Flush();
                    initSegment = _initSegment.ToArray();
                    fragments = _fragments.Select(CloneFragment).ToList();
                    trackInfos = fragments.SelectMany(fragment => fragment.TrackInfos)
                        .GroupBy(entry => entry.Key)
                        .ToDictionary(group => group.Key, group => group.Last().Value);
                    duration = _duration;
                    source = new FileStream(_filePath, FileMode.Open, FileAccess.Read,
                        FileShare.ReadWrite | FileShare.Delete, 1024 * 1024, FileOptions.SequentialScan);
                }

                try
                {
                    using (source)
                    using (var output = new FileStream(tempOutput, FileMode.Create, FileAccess.Write,
                               FileShare.None, 1024 * 1024, FileOptions.SequentialScan))
                    {
                        WriteReplayCore(source, output, secondsBack, initSegment, fragments, trackInfos, duration);
                    }

                    if (File.Exists(outputPath)) File.Delete(outputPath);
                    File.Move(tempOutput, outputPath);
                }
                catch
                {
                    TryDeleteFile(tempOutput);
                    throw;
                }
            }
            finally
            {
                lock (_sync)
                {
                    _saving = false;
                    if (_pending.Count == 0) CompactIfNeeded();
                }
            }
        }

        private static FragmentInfo CloneFragment(FragmentInfo fragment)
        {
            var copy = new FragmentInfo
            {
                SourceOffset = fragment.SourceOffset,
                Length = fragment.Length,
                MoofLength = fragment.MoofLength,
                MdatHeaderSize = fragment.MdatHeaderSize,
                StartTime = fragment.StartTime,
                EndTime = fragment.EndTime,
                Duration = fragment.Duration,
                TrackInfos = new Dictionary<uint, TrackInfo>(fragment.TrackInfos),
            };
            foreach (var track in fragment.Tracks)
            {
                copy.Tracks.Add(new TrackFragmentInfo
                {
                    TrackId = track.TrackId,
                    TrafIndex = track.TrafIndex,
                    TfhdFlags = track.TfhdFlags,
                    TrunFlags = track.TrunFlags,
                    TrunVersion = track.TrunVersion,
                    BaseDataOffset = track.BaseDataOffset,
                    DataOffset = track.DataOffset,
                    Timescale = track.Timescale,
                    DurationSeconds = track.DurationSeconds,
                    Samples = track.Samples.Select(sample => new SampleInfo
                    {
                        Duration = sample.Duration,
                        Size = sample.Size,
                        Flags = sample.Flags,
                        CompositionOffset = sample.CompositionOffset,
                    }).ToList(),
                });
            }
            return copy;
        }

        private static void WriteReplayCore(FileStream source, FileStream output, double secondsBack,
            byte[] initSegment, List<FragmentInfo> fragments,
            IReadOnlyDictionary<uint, TrackInfo> trackInfos, double duration)
        {
            var copyBuffer = new byte[1024 * 1024];
            double target = Math.Max(0, duration - secondsBack);
            int chosenFragment = -1;
            int chosenSample = -1;
            double chosenTime = target;
            int firstSyncFragment = -1;
            int firstSyncSample = -1;
            double firstSyncTime = 0;

            for (int fi = 0; fi < fragments.Count; fi++)
            {
                var fragment = fragments[fi];
                var video = fragment.Tracks.FirstOrDefault(t => IsVideo(t.TrackId, trackInfos));
                if (video == null) continue;

                double sampleStart = fragment.StartTime;
                for (int si = 0; si < video.Samples.Count; si++)
                {
                    var sample = video.Samples[si];
                    if (IsSyncSample(sample))
                    {
                        if (firstSyncFragment < 0)
                        {
                            firstSyncFragment = fi;
                            firstSyncSample = si;
                            firstSyncTime = sampleStart;
                        }

                        if (sampleStart >= target)
                        {
                            chosenFragment = fi;
                            chosenSample = si;
                            chosenTime = sampleStart;
                            break;
                        }
                    }

                    sampleStart += sample.Duration / (double)video.Timescale;
                }

                if (chosenFragment >= 0) break;
            }

            if (chosenFragment < 0)
            {
                // No keyframe at or after the requested point. Starting inside a GOP
                // produces undecodable output, so fall back to the earliest keyframe.
                if (firstSyncFragment >= 0)
                {
                    chosenFragment = firstSyncFragment;
                    chosenSample = firstSyncSample;
                    chosenTime = firstSyncTime;
                }
                else
                {
                    for (int fi = 0; fi < fragments.Count; fi++)
                    {
                        var fragment = fragments[fi];
                        if (fragment.EndTime >= target) { chosenFragment = fi; break; }
                    }

                    if (chosenFragment < 0) chosenFragment = 0;
                    chosenSample = 0;
                    chosenTime = fragments[chosenFragment].StartTime;
                }
            }

            output.Write(initSegment, 0, initSegment.Length);
            int sequence = 1;

            for (int fi = chosenFragment; fi < fragments.Count; fi++)
            {
                var fragment = fragments[fi];
                var drops = new int[fragment.Tracks.Count];

                if (fi == chosenFragment)
                {
                    for (int ti = 0; ti < fragment.Tracks.Count; ti++)
                    {
                        var track = fragment.Tracks[ti];
                        if (IsVideo(track.TrackId, trackInfos))
                        {
                            drops[ti] = Math.Min(chosenSample, track.Samples.Count);
                        }
                        else
                        {
                            double elapsed = fragment.StartTime;
                            int drop = 0;
                            while (drop < track.Samples.Count)
                            {
                                double sampleEnd = elapsed + track.Samples[drop].Duration / (double)track.Timescale;
                                if (sampleEnd <= chosenTime)
                                {
                                    elapsed = sampleEnd;
                                    drop++;
                                }
                                else break;
                            }
                            drops[ti] = drop;
                        }
                    }
                }

                WriteFragment(source, output, fragment, drops, ref sequence, false, copyBuffer);
            }
        }

        private void ProcessPending()
        {
            int consumed = 0;

            while (true)
            {
                if (_pending.Count - consumed < 8) break;

                uint boxSize32 = ReadUInt32(_pending, consumed);
                string type = ReadAscii(_pending, consumed + 4, 4);
                int header = 8;
                long boxSize = boxSize32;
                if (boxSize32 == 1)
                {
                    if (_pending.Count - consumed < 16) break;
                    boxSize = (long)ReadUInt64(_pending, consumed + 8);
                    header = 16;
                }
                else if (boxSize32 == 0)
                {
                    boxSize = _pending.Count - consumed;
                }

                if (boxSize < header || consumed + boxSize > _pending.Count) break;

                if (!_sawFirstMoof)
                {
                    if (type != "moof")
                    {
                        int length = (int)boxSize;
                        var initBytes = new byte[length];
                        _pending.CopyRange(consumed, initBytes, 0, length);
                        AppendInitSegment(initBytes);
                        consumed += length;
                        continue;
                    }

                    _sawFirstMoof = true;
                }

                if (type != "moof")
                {
                    consumed += (int)boxSize;
                    continue;
                }

                int moofSize = (int)boxSize;
                if (_pending.Count - consumed < moofSize + 8) break;

                uint mdatSize32 = ReadUInt32(_pending, consumed + moofSize);
                string mdatType = ReadAscii(_pending, consumed + moofSize + 4, 4);
                int mdatHeader = 8;
                long mdatSize = mdatSize32;
                if (mdatSize32 == 1)
                {
                    if (_pending.Count - consumed < moofSize + 16) break;
                    mdatSize = (long)ReadUInt64(_pending, consumed + moofSize + 8);
                    mdatHeader = 16;
                }
                else if (mdatSize32 == 0)
                {
                    mdatSize = _pending.Count - consumed - moofSize;
                }

                if (mdatType != "mdat" || mdatSize < mdatHeader) break;
                long fragmentLength = moofSize + mdatSize;
                if (consumed + fragmentLength > _pending.Count) break;

                var moofBytes = new byte[moofSize];
                _pending.CopyRange(consumed, moofBytes, 0, moofSize);
                var fragment = ParseFragment(moofBytes, _pendingStart + consumed, mdatHeader);
                if (fragment.Tracks.Count > 0)
                {
                    fragment.SourceOffset = _pendingStart + consumed;
                    fragment.Length = fragmentLength;
                    fragment.StartTime = _duration;
                    fragment.Duration = fragment.Tracks.Max(t => t.DurationSeconds);
                    fragment.EndTime = _duration + fragment.Duration;
                    _duration = fragment.EndTime;
                    _fragments.Add(fragment);
                }

                consumed += (int)fragmentLength;
            }

            if (consumed > 0)
            {
                _pending.RemoveRange(0, consumed);
                _pendingStart += consumed;
            }

            if (_pending.Count == 0) CompactIfNeeded();
        }

        private void AppendInitSegment(byte[] more)
        {
            if (_initSegment.Length == 0)
            {
                _initSegment = more;
            }
            else
            {
                var merged = new byte[_initSegment.Length + more.Length];
                Buffer.BlockCopy(_initSegment, 0, merged, 0, _initSegment.Length);
                Buffer.BlockCopy(more, 0, merged, _initSegment.Length, more.Length);
                _initSegment = merged;
            }

            ReadTrackInfo(_initSegment);
        }

        private void ReadTrackInfo(byte[] init)
        {
            _tracks.Clear();
            var top = Mp4BoxReader.Read(init, 0, init.Length);
            var moov = top.FirstOrDefault(b => b.Type == "moov");
            if (moov == null) return;

            foreach (var trak in Mp4BoxReader.Read(init, (int)moov.Payload, (int)moov.End).Where(b => b.Type == "trak"))
            {
                var tkhd = Mp4BoxReader.FindChild(init, trak, "tkhd");
                var mdia = Mp4BoxReader.FindChild(init, trak, "mdia");
                var mdhd = mdia == null ? null : Mp4BoxReader.FindChild(init, mdia, "mdhd");
                var hdlr = mdia == null ? null : Mp4BoxReader.FindChild(init, mdia, "hdlr");
                if (tkhd == null || mdhd == null) continue;

                uint version = init[tkhd.Payload];
                long idOffset = tkhd.Payload + (version == 1 ? 20 : 12);
                uint id = ReadUInt32(init, idOffset);

                version = init[mdhd.Payload];
                long timescaleOffset = mdhd.Payload + (version == 1 ? 20 : 12);
                uint timescale = Math.Max(1, ReadUInt32(init, timescaleOffset));

                string handler = string.Empty;
                if (hdlr != null && hdlr.PayloadSize >= 12)
                    handler = ReadAscii(init, hdlr.Payload + 8, 4);

                _tracks[id] = new TrackInfo { Id = id, Timescale = timescale, HandlerType = handler };
            }
        }

        private FragmentInfo ParseFragment(byte[] moof, long moofOffset, int mdatHeaderSize)
        {
            var children = Mp4BoxReader.Read(moof, 8, moof.Length);
            var fragment = new FragmentInfo
            {
                MoofLength = moof.Length,
                MdatHeaderSize = mdatHeaderSize,
                TrackInfos = _tracks.ToDictionary(p => p.Key, p => p.Value)
            };

            int trafIndex = 0;
            foreach (var traf in children.Where(b => b.Type == "traf"))
            {
                var tfhd = Mp4BoxReader.FindChild(moof, traf, "tfhd");
                if (tfhd == null) { trafIndex++; continue; }

                int tfhdFlags = (int)(ReadUInt32(moof, tfhd.Payload) & 0xFFFFFF);
                uint trackId = ReadUInt32(moof, tfhd.Payload + 4);
                long p = tfhd.Payload + 8;
                long baseOffset = moofOffset; // ISO default when no base flag is present
                if ((tfhdFlags & TfhdBaseDataOffsetPresent) != 0)
                {
                    baseOffset = (long)ReadUInt64(moof, p);
                    p += 8;
                }
                else if ((tfhdFlags & TfhdDefaultBaseIsMoof) != 0)
                {
                    baseOffset = moofOffset;
                }

                if ((tfhdFlags & 0x000002) != 0) p += 4; // sample-description-index
                uint defaultDuration = 0;
                if ((tfhdFlags & TfhdDefaultSampleDurationPresent) != 0 && p + 4 <= moof.Length)
                {
                    defaultDuration = ReadUInt32(moof, p);
                    p += 4;
                }

                var samples = new List<SampleInfo>();
                ulong durationSum = 0;
                int version = 0;
                int trunFlags = 0;
                int dataOffset = 0;

                // Keep empty trafs too. ScreenRecorderLib can emit a video traf with tfhd
                // but no trun; dropping it used to shift the audio track to index 0 and
                // made saves copy no samples at all.
                var trun = Mp4BoxReader.FindChild(moof, traf, "trun");
                if (trun != null)
                {
                    version = moof[trun.Payload];
                    trunFlags = (int)(ReadUInt32(moof, trun.Payload) & 0xFFFFFF);
                    long q = trun.Payload + 4;
                    uint sampleCount = ReadUInt32(moof, q);
                    q += 4;
                    if ((trunFlags & TrunDataOffsetPresent) != 0)
                    {
                        dataOffset = ReadInt32(moof, q);
                        q += 4;
                    }

                    uint firstSampleFlags = 0;
                    if ((trunFlags & TrunFirstSampleFlagsPresent) != 0)
                    {
                        firstSampleFlags = ReadUInt32(moof, q);
                        q += 4;
                    }

                    bool hasDuration = (trunFlags & TrunSampleDurationPresent) != 0;
                    bool hasSize = (trunFlags & TrunSampleSizePresent) != 0;
                    bool hasFlags = (trunFlags & TrunSampleFlagsPresent) != 0;
                    bool hasComposition = (trunFlags & TrunSampleCompositionOffsetPresent) != 0;

                    int stride = (hasDuration ? 4 : 0) + (hasSize ? 4 : 0) +
                                 (hasFlags ? 4 : 0) + (hasComposition ? 4 : 0);
                    long available = stride > 0 ? (moof.Length - q) / stride : 0;
                    if (sampleCount > available) sampleCount = 0;

                    for (int i = 0; i < (int)sampleCount; i++)
                    {
                        uint duration = defaultDuration;
                        uint size = 0;
                        uint flags = i == 0 ? firstSampleFlags : 0;
                        int composition = 0;

                        if (hasDuration) { duration = ReadUInt32(moof, q); q += 4; }
                        if (hasSize) { size = ReadUInt32(moof, q); q += 4; }
                        if (hasFlags) { flags = ReadUInt32(moof, q); q += 4; }
                        if (hasComposition) { composition = ReadInt32(moof, q); q += 4; }

                        durationSum += duration;
                        samples.Add(new SampleInfo
                        {
                            Duration = duration,
                            Size = size,
                            Flags = flags,
                            CompositionOffset = composition
                        });
                    }
                }

                TrackInfo info;
                if (!_tracks.TryGetValue(trackId, out info))
                    info = new TrackInfo { Id = trackId, Timescale = 90000, HandlerType = string.Empty };

                // Store offsets in the decomposition WriteFragment expects, without
                // rewriting the source tfhd flags. Base offsets are rewritten in place.
                long payloadStart = moofOffset + moof.Length + mdatHeaderSize;
                long storedBase;
                int storedDataOffset;
                if ((tfhdFlags & TfhdBaseDataOffsetPresent) != 0)
                {
                    storedBase = payloadStart;
                    storedDataOffset = checked((int)(baseOffset + dataOffset - payloadStart));
                }
                else if ((tfhdFlags & TfhdDefaultBaseIsMoof) != 0)
                {
                    storedBase = moofOffset;
                    storedDataOffset = dataOffset;
                }
                else
                {
                    storedBase = 0;
                    storedDataOffset = checked((int)(baseOffset + dataOffset));
                }

                fragment.Tracks.Add(new TrackFragmentInfo
                {
                    TrackId = trackId,
                    TrafIndex = trafIndex,
                    TfhdFlags = tfhdFlags,
                    TrunFlags = trunFlags,
                    TrunVersion = version,
                    BaseDataOffset = storedBase,
                    DataOffset = storedDataOffset,
                    Samples = samples,
                    Timescale = info.Timescale,
                    DurationSeconds = durationSum / (double)info.Timescale
                });
                trafIndex++;
            }

            return fragment;
        }

        private static void WriteFragment(FileStream source, FileStream output, FragmentInfo fragment,
            int[]? drops, ref int sequence, bool updateMetadata, byte[] copyBuffer)
        {
            long outputStart = output.Position;
            var moof = new byte[fragment.MoofLength];
            SeekReadExactly(source, fragment.SourceOffset, moof, 0, moof.Length);

            var children = Mp4BoxReader.Read(moof, 8, moof.Length);
            var mfhd = children.FirstOrDefault(b => b.Type == "mfhd");
            if (mfhd != null && mfhd.PayloadSize >= 8)
                WriteUInt32(moof, mfhd.Payload + 4, (uint)sequence++);

            var trafs = children.Where(b => b.Type == "traf").ToList();
            var plans = new List<SampleCopyPlan>();
            long payloadLength = 0;

            for (int ti = 0; ti < fragment.Tracks.Count && ti < trafs.Count; ti++)
            {
                var track = fragment.Tracks[ti];
                var traf = trafs[ti];
                var tfhd = Mp4BoxReader.FindChild(moof, traf, "tfhd");
                var trun = Mp4BoxReader.FindChild(moof, traf, "trun");
                if (tfhd == null || trun == null) continue;

                int drop = drops == null || ti >= drops.Length ? 0 : Math.Max(0, Math.Min(drops[ti], track.Samples.Count));
                var kept = track.Samples.Skip(drop).ToList();

                long sourceOffset = track.BaseDataOffset + track.DataOffset;
                for (int i = 0; i < drop; i++) sourceOffset += track.Samples[i].Size;

                int relativeOffset = checked((int)payloadLength);
                bool baseIsMoof = (track.TfhdFlags & TfhdDefaultBaseIsMoof) != 0;
                bool basePresent = (track.TfhdFlags & TfhdBaseDataOffsetPresent) != 0;
                int trunDataOffset = relativeOffset;
                if (baseIsMoof) trunDataOffset += moof.Length + fragment.MdatHeaderSize;
                else if (!basePresent) trunDataOffset += checked((int)(outputStart + moof.Length + fragment.MdatHeaderSize));

                long q = trun.Payload + 4;
                WriteUInt32(moof, q, (uint)kept.Count);
                q += 4;
                if ((track.TrunFlags & TrunDataOffsetPresent) != 0)
                {
                    WriteInt32(moof, q, trunDataOffset);
                    q += 4;
                }
                if ((track.TrunFlags & TrunFirstSampleFlagsPresent) != 0) q += 4;

                foreach (var sample in kept)
                {
                    if ((track.TrunFlags & TrunSampleDurationPresent) != 0) { WriteUInt32(moof, q, sample.Duration); q += 4; }
                    if ((track.TrunFlags & TrunSampleSizePresent) != 0) { WriteUInt32(moof, q, sample.Size); q += 4; }
                    if ((track.TrunFlags & TrunSampleFlagsPresent) != 0) { WriteUInt32(moof, q, sample.Flags); q += 4; }
                    if ((track.TrunFlags & TrunSampleCompositionOffsetPresent) != 0)
                    {
                        WriteInt32(moof, q, sample.CompositionOffset);
                        q += 4;
                    }
                }

                long newBase = outputStart + moof.Length + fragment.MdatHeaderSize;
                if (basePresent)
                {
                    WriteUInt64(moof, tfhd.Payload + 8, (ulong)newBase);
                    if (updateMetadata) track.BaseDataOffset = newBase;
                }
                else if (baseIsMoof && updateMetadata)
                {
                    track.BaseDataOffset = outputStart;
                }
                else if (updateMetadata)
                {
                    track.BaseDataOffset = 0;
                }

                plans.Add(new SampleCopyPlan(sourceOffset, kept));
                foreach (var sample in kept) payloadLength += sample.Size;
            }

            output.Write(moof, 0, moof.Length);

            var mdatHeader = new byte[fragment.MdatHeaderSize];
            ulong newMdatSize = (ulong)(mdatHeader.Length + payloadLength);
            if (mdatHeader.Length == 16)
            {
                WriteUInt32(mdatHeader, 0, 1);
                WriteUInt64(mdatHeader, 8, newMdatSize);
            }
            else
            {
                WriteUInt32(mdatHeader, 0, (uint)newMdatSize);
            }
            mdatHeader[mdatHeader.Length - 4] = (byte)'m';
            mdatHeader[mdatHeader.Length - 3] = (byte)'d';
            mdatHeader[mdatHeader.Length - 2] = (byte)'a';
            mdatHeader[mdatHeader.Length - 1] = (byte)'t';

            output.Write(mdatHeader, 0, mdatHeader.Length);

            foreach (var plan in plans)
            {
                long sourceOffset = plan.SourceOffset;
                foreach (var sample in plan.Samples)
                {
                    CopyBytes(source, output, sourceOffset, sample.Size, copyBuffer);
                    sourceOffset += sample.Size;
                }
            }

            if (updateMetadata)
            {
                fragment.SourceOffset = outputStart;
                fragment.Length = moof.Length + mdatHeader.Length + payloadLength;
            }
        }

        private void CompactIfNeeded()
        {
            if (_fragments.Count < 2 || _disposed) return;

            // Keep the logical ring within its configured duration even while a file
            // compaction or save is running. A stuck background pass must not let the
            // replay window grow past the cap.
            double keepSeconds = _ringSeconds + 2.0;
            while (_fragments.Count > 1 && _duration - _fragments[0].StartTime > keepSeconds)
            {
                var first = _fragments[0];
                _duration -= first.Duration;
                _fragments.RemoveAt(0);
                foreach (var fragment in _fragments)
                {
                    fragment.StartTime -= first.Duration;
                    fragment.EndTime -= first.Duration;
                }
            }

            if (_compacting || _saving) return;

            _file.Flush();
            long snapshotLength = _file.Length;
            if (snapshotLength <= 0 || snapshotLength <= _byteBudget) return;

            // Compaction copies every retained sample. Do it off the recorder callback
            // thread so writing keeps up with capture while the copy runs.
            var snapshot = _fragments.ToList();
            var init = _initSegment.ToArray();
            string oldFilePath = _filePath;
            // Reuse a stable base name; appending to the previous compact path
            // once per pass eventually exceeds MAX_PATH and stops compaction.
            string compactPath = StripCompactionSuffix(oldFilePath) + ".compact-" + Guid.NewGuid().ToString("N");
            _compacting = true;
            _compactionTask = Task.Run(() =>
                CompactInBackground(compactPath, oldFilePath, snapshotLength, snapshot, init, _generation));
        }

        private void CompactInBackground(string compactPath, string oldFilePath, long snapshotLength,
            List<FragmentInfo> fragments, byte[] init, int generation)
        {
            FileStream? compact = null;
            FileStream? oldFile = null;
            string? oldPathToDelete = null;
            try
            {
                var copyBuffer = new byte[1024 * 1024];
                var placements = new Dictionary<FragmentInfo, FragmentPlacement>();
                using (var source = new FileStream(oldFilePath, FileMode.Open, FileAccess.Read,
                           FileShare.ReadWrite | FileShare.Delete, 1024 * 1024, FileOptions.SequentialScan))
                {
                    compact = new FileStream(compactPath, FileMode.CreateNew, FileAccess.ReadWrite,
                        FileShare.ReadWrite | FileShare.Delete, 1024 * 1024, FileOptions.SequentialScan);

                    compact.Write(init, 0, init.Length);
                    int sequence = 1;
                    foreach (var fragment in fragments)
                    {
                        long start = compact.Position;
                        WriteFragment(source, compact, fragment, null, ref sequence, false, copyBuffer);
                        placements[fragment] = new FragmentPlacement(start, compact.Position - start);
                    }
                    compact.Flush();
                    long prefixLength = compact.Length;
                    long copiedThrough = snapshotLength;

                    // Copy bytes written during the background pass in chunks without
                    // holding the recorder write lock. Each pass snapshots only the file
                    // length, so the final locked copy is bounded to a few hundred KB.
                    for (int pass = 0; pass < 4; pass++)
                    {
                        long tailEnd;
                        lock (_sync)
                        {
                            if (_disposed || generation != _generation) throw new OperationCanceledException();
                            _file.Flush();
                            tailEnd = _file.Length;
                        }

                        if (tailEnd <= copiedThrough) break;
                        CopyBytes(source, compact, copiedThrough, tailEnd - copiedThrough, copyBuffer);
                        copiedThrough = tailEnd;
                        compact.Flush();

                        long currentLength;
                        lock (_sync) currentLength = _file.Length;
                        if (currentLength - copiedThrough <= 256 * 1024) break;
                    }

                    // Final synchronization and handle swap. The lock is held only for the
                    // small remaining tail copy plus pointer/metadata updates — never for
                    // the full ring copy or file move.
                    lock (_sync)
                    {
                        if (_disposed || generation != _generation) throw new OperationCanceledException();

                        _file.Flush();
                        long finalLength = _file.Length;
                        if (finalLength > copiedThrough)
                            CopyBytes(_file, compact, copiedThrough, finalLength - copiedThrough, copyBuffer);
                        compact.Flush();

                        long delta = compact.Length - snapshotLength;
                        foreach (var fragment in _fragments)
                        {
                            if (placements.TryGetValue(fragment, out var placement))
                            {
                                fragment.SourceOffset = placement.Offset;
                                fragment.Length = placement.Length;
                                foreach (var track in fragment.Tracks)
                                    track.BaseDataOffset = NewBaseOffset(fragment, track, placement.Offset, 0);
                            }
                            else if (fragment.SourceOffset >= snapshotLength)
                            {
                                fragment.SourceOffset += delta;
                                foreach (var track in fragment.Tracks)
                                {
                                    bool basePresent = (track.TfhdFlags & TfhdBaseDataOffsetPresent) != 0;
                                    bool baseIsMoof = (track.TfhdFlags & TfhdDefaultBaseIsMoof) != 0;
                                    if (basePresent || baseIsMoof) track.BaseDataOffset += delta;
                                }
                            }
                        }

                        if (_pendingStart >= snapshotLength) _pendingStart += delta;

                        oldFile = _file;
                        oldPathToDelete = oldFilePath;
                        _file = compact;
                        _filePath = compactPath;
                        _position = _file.Length;
                        compact = null; // ownership transferred to the stream
                        _compacting = false;
                        _compactionTask = null;
                    }

                    oldFile?.Dispose();
                    TryDeleteFile(oldPathToDelete);
                }
            }
            catch (OperationCanceledException)
            {
                compact?.Dispose();
                TryDeleteFile(compactPath);
                lock (_sync)
                {
                    _compacting = false;
                    _compactionTask = null;
                }
            }
            catch (Exception ex)
            {
                Logger.Warn($"[Ring] Background compaction failed: {ex.Message}");
                compact?.Dispose();
                TryDeleteFile(compactPath);
                lock (_sync)
                {
                    _compacting = false;
                    _compactionTask = null;
                }
            }
        }

        private void ResetMetadata()
        {
            _pending.Clear();
            _initSegment = Array.Empty<byte>();
            _fragments.Clear();
            _tracks.Clear();
            _pendingStart = 0;
            _duration = 0;
            _sawFirstMoof = false;
        }

        private bool IsVideo(uint trackId) => IsVideo(trackId, _tracks);

        private static bool IsVideo(uint trackId, IReadOnlyDictionary<uint, TrackInfo> tracks)
        {
            return tracks.TryGetValue(trackId, out TrackInfo? info) &&
                   string.Equals(info.HandlerType, "vide", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsSyncSample(SampleInfo sample)
        {
            return (sample.Flags & SampleNonSyncFlag) == 0;
        }

        private static void SeekReadExactly(FileStream stream, long offset, byte[] buffer, int start, int count)
        {
            stream.Position = offset;
            int read = 0;
            while (read < count)
            {
                int n = stream.Read(buffer, start + read, count - read);
                if (n <= 0) throw new EndOfStreamException("Truncated replay buffer.");
                read += n;
            }
        }

        private static long NewBaseOffset(FragmentInfo fragment, TrackFragmentInfo track,
            long moofOffset, long delta)
        {
            if ((track.TfhdFlags & TfhdBaseDataOffsetPresent) != 0)
                return moofOffset + fragment.MoofLength + fragment.MdatHeaderSize + delta;
            if ((track.TfhdFlags & TfhdDefaultBaseIsMoof) != 0)
                return moofOffset + delta;
            return 0;
        }

        private static void CopyBytes(FileStream source, FileStream output, long offset, long count, byte[] buffer)
        {
            if (count <= 0) return;
            source.Position = offset;
            long remaining = count;
            while (remaining > 0)
            {
                int n = source.Read(buffer, 0, (int)Math.Min(buffer.Length, remaining));
                if (n <= 0) throw new EndOfStreamException("Truncated replay buffer.");
                output.Write(buffer, 0, n);
                remaining -= n;
            }
        }

        private static uint ReadUInt32(IList<byte> data, long offset)
        {
            int i = (int)offset;
            return (uint)((data[i] << 24) | (data[i + 1] << 16) | (data[i + 2] << 8) | data[i + 3]);
        }

        private static int ReadInt32(IList<byte> data, long offset)
        {
            return unchecked((int)ReadUInt32(data, offset));
        }

        private static ulong ReadUInt64(IList<byte> data, long offset)
        {
            return ((ulong)ReadUInt32(data, offset) << 32) | ReadUInt32(data, offset + 4);
        }

        private static void WriteUInt32(byte[] data, long offset, uint value)
        {
            int i = (int)offset;
            data[i] = (byte)(value >> 24);
            data[i + 1] = (byte)(value >> 16);
            data[i + 2] = (byte)(value >> 8);
            data[i + 3] = (byte)value;
        }

        private static void WriteInt32(byte[] data, long offset, int value)
        {
            WriteUInt32(data, offset, unchecked((uint)value));
        }

        private static void WriteUInt64(byte[] data, long offset, ulong value)
        {
            WriteUInt32(data, offset, (uint)(value >> 32));
            WriteUInt32(data, offset + 4, (uint)value);
        }

        private static string ReadAscii(IList<byte> data, long offset, int count)
        {
            var bytes = new byte[count];
            for (int i = 0; i < count; i++) bytes[i] = data[(int)offset + i];
            return Encoding.ASCII.GetString(bytes);
        }

        protected override void Dispose(bool disposing)
        {
            if (_disposed) return;
            if (disposing)
            {
                Task? compaction;
                lock (_sync)
                {
                    _disposed = true;
                    Interlocked.Increment(ref _generation);
                    compaction = _compactionTask;
                    _file.Dispose();
                }

                if (compaction != null)
                {
                    Logger.Debug("[Ring] Waiting up to 2s for background compaction before dispose.");
                    try { compaction.Wait(TimeSpan.FromSeconds(2)); }
                    catch { }
                }

                TryDeleteTempFile();
            }
            base.Dispose(disposing);
        }

        private void TryDeleteTempFile()
        {
            TryDeleteFile(_filePath);
            try
            {
                string basePath = StripCompactionSuffix(_filePath);
                string directory = Path.GetDirectoryName(basePath) ?? Path.GetTempPath();
                string pattern = Path.GetFileName(basePath) + ".compact-*";
                foreach (string path in Directory.GetFiles(directory, pattern))
                    TryDeleteFile(path);
            }
            catch
            {
                // Temporary files are best-effort cleanup.
            }
        }

        private static string StripCompactionSuffix(string path)
        {
            int index = path.LastIndexOf(".compact-", StringComparison.Ordinal);
            return index >= 0 ? path.Substring(0, index) : path;
        }

        private static void TryDeleteFile(string path)
        {
            try
            {
                if (File.Exists(path)) File.Delete(path);
            }
            catch
            {
                // Temporary files are best-effort cleanup.
            }
        }

        private sealed class SampleCopyPlan
        {
            public SampleCopyPlan(long sourceOffset, List<SampleInfo> samples)
            {
                SourceOffset = sourceOffset;
                Samples = samples;
            }

            public long SourceOffset { get; }
            public List<SampleInfo> Samples { get; }
        }

        private readonly struct FragmentPlacement
        {
            public FragmentPlacement(long offset, long length)
            {
                Offset = offset;
                Length = length;
            }

            public long Offset { get; }
            public long Length { get; }
        }

        private sealed class Mp4Box
        {
            public Mp4Box(string type, long start, long size, int headerSize)
            {
                Type = type;
                Start = start;
                Size = size;
                HeaderSize = headerSize;
            }

            public string Type { get; }
            public long Start { get; }
            public long Size { get; }
            public int HeaderSize { get; }
            public long Payload => Start + HeaderSize;
            public long PayloadSize => Size - HeaderSize;
            public long End => Start + Size;
        }

        private static class Mp4BoxReader
        {
            public static List<Mp4Box> Read(byte[] data, int start, int end)
            {
                var result = new List<Mp4Box>();
                int position = start;
                while (position + 8 <= end)
                {
                    uint size32 = ReadUInt32(data, position);
                    string type = ReadAscii(data, position + 4, 4);
                    int header = 8;
                    long size = size32;
                    if (size32 == 1)
                    {
                        if (position + 16 > end) break;
                        size = (long)ReadUInt64(data, position + 8);
                        header = 16;
                    }
                    else if (size32 == 0)
                    {
                        size = end - position;
                    }

                    if (size < header || position + size > end) break;
                    result.Add(new Mp4Box(type, position, size, header));
                    position += (int)size;
                }
                return result;
            }

            public static Mp4Box FindChild(byte[] data, Mp4Box parent, string type)
            {
                return Read(data, (int)parent.Payload, (int)parent.End).FirstOrDefault(b => b.Type == type);
            }
        }

        private sealed class TrackInfo
        {
            public uint Id { get; set; }
            public uint Timescale { get; set; }
            public string HandlerType { get; set; } = string.Empty;
        }

        private sealed class SampleInfo
        {
            public uint Duration { get; set; }
            public uint Size { get; set; }
            public uint Flags { get; set; }
            public int CompositionOffset { get; set; }
        }

        private sealed class TrackFragmentInfo
        {
            public uint TrackId { get; set; }
            public int TrafIndex { get; set; }
            public int TfhdFlags { get; set; }
            public int TrunFlags { get; set; }
            public int TrunVersion { get; set; }
            public long BaseDataOffset { get; set; }
            public int DataOffset { get; set; }
            public uint Timescale { get; set; }
            public double DurationSeconds { get; set; }
            public List<SampleInfo> Samples { get; set; } = new List<SampleInfo>();
        }

        private sealed class FragmentInfo
        {
            public long SourceOffset { get; set; }
            public long Length { get; set; }
            public int MoofLength { get; set; }
            public int MdatHeaderSize { get; set; }
            public double StartTime { get; set; }
            public double EndTime { get; set; }
            public double Duration { get; set; }
            public Dictionary<uint, TrackInfo> TrackInfos { get; set; } = new Dictionary<uint, TrackInfo>();
            public List<TrackFragmentInfo> Tracks { get; } = new List<TrackFragmentInfo>();
        }
    }

    internal static class ListByteExtensions
    {
        public static void CopyRange(this List<byte> source, int index, byte[] destination, int destinationIndex, int count)
        {
            for (int i = 0; i < count; i++) destination[destinationIndex + i] = source[index + i];
        }
    }
}
