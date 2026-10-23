#nullable enable
using System;
using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading;

// Shared-memory ring, layout version 1 (docs/fusion/FOUNDATION.md section 3; Python side: tools/fusion/rings.py).
// A copy of this file lives in the Virtual Desktop module fork (VirtualDesktop.FaceTracking/Rings/SharedRing.cs) with
// only the namespace line changed: change both together, and bump LayoutVersion on any layout change.
// Safe code only (SafeBuffer reads/writes plus full fences), so it builds in projects without unsafe blocks.
namespace VirtualDesktop.FaceTracking.Rings;

public enum RingKind : ushort
{
    Tracking = 1,
    Mic = 2,
    Audio2Face = 3,
    Output = 4,
    TrackingReplay = 5,
}

/// <summary> Byte layout of a ring: a 64-byte header, then fixed-size slots (32-byte slot header + payload). </summary>
public static class RingLayout
{
    public const uint Magic = 0x52544656;   // "VFTR"
    public const ushort LayoutVersion = 1;
    public const int HeaderBytes = 64;
    public const int SlotHeaderBytes = 32;

    // Header
    public const int MagicOffset = 0;           // u32
    public const int VersionOffset = 4;         // u16
    public const int KindOffset = 6;            // u16
    public const int SlotCountOffset = 8;       // u32, power of two
    public const int SlotSizeOffset = 12;       // u32, multiple of 8
    public const int FrequencyOffset = 16;      // i64, QPC ticks per second
    public const int WriteCountOffset = 24;     // i64, slots committed; the newest is (count - 1) % slots
    public const int HeartbeatOffset = 32;      // i64, tick of the last write or heartbeat
    public const int StartTickOffset = 40;      // i64, a restarted writer has a new one
    public const int ProcessIdOffset = 48;      // u32
    public const int PayloadSchemaOffset = 52;  // u32, per ring kind

    // Slot
    public const int SequenceOffset = 0;        // i64, odd while the writer is in the slot
    public const int TickOffset = 8;            // i64
    public const int IndexOffset = 16;          // i64, the write count before this write
    public const int FlagsOffset = 24;          // u32
    public const int PayloadBytesOffset = 28;   // u32

    /// <summary> Session-local name, so no admin rights are needed. The version is in the name: a reader of an older
    /// layout still holding its map open never blocks a newer writer. </summary>
    public static string MapName(string ring) => $"Local\\VRCFT.Fusion.{ring}.v{LayoutVersion}";

    public static int SlotSize(int maxPayloadBytes) => (SlotHeaderBytes + maxPayloadBytes + 7) & ~7;

    public static long Capacity(int slotCount, int slotSize) => HeaderBytes + (long)slotCount * slotSize;
}

public readonly struct RingSlot
{
    public RingSlot(long index, long tick, uint flags, int payloadBytes)
    {
        Index = index;
        Tick = tick;
        Flags = flags;
        PayloadBytes = payloadBytes;
    }

    public long Index { get; }
    public long Tick { get; }
    public uint Flags { get; }
    public int PayloadBytes { get; }
}

public delegate void RingSlotHandler(in RingSlot slot, ReadOnlySpan<byte> payload);

/// <summary>
/// The only writer of one ring. Creates the map (or takes over one a previous writer or a waiting reader left),
/// never waits on readers. Not thread-safe: one thread writes. Named maps are Windows-only.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class RingWriter : IDisposable
{
    private readonly MemoryMappedFile _file;
    private readonly MemoryMappedViewAccessor _view;
    private readonly SafeBuffer _buffer;
    private readonly ulong _base;
    private long _count;

    public RingWriter(string ring, RingKind kind, int slotCount, int maxPayloadBytes, uint payloadSchema)
    {
        if (slotCount < 2 || (slotCount & (slotCount - 1)) != 0)
        {
            throw new ArgumentException("Slot count must be a power of two", nameof(slotCount));
        }

        Name = RingLayout.MapName(ring);
        SlotCount = slotCount;
        SlotSize = RingLayout.SlotSize(maxPayloadBytes);
        MaxPayloadBytes = SlotSize - RingLayout.SlotHeaderBytes;
        var capacity = RingLayout.Capacity(slotCount, SlotSize);

        _file = MemoryMappedFile.CreateOrOpen(Name, capacity, MemoryMappedFileAccess.ReadWrite);
        try
        {
            _view = _file.CreateViewAccessor(0, capacity, MemoryMappedFileAccess.ReadWrite);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or ArgumentOutOfRangeException or System.IO.IOException)
        {
            _file.Dispose();
            throw new InvalidOperationException(
                $"Ring {Name} already exists with a smaller size (another process still has an older one open)", ex);
        }

        _buffer = _view.SafeMemoryMappedViewHandle;
        _base = (ulong)_view.PointerOffset;

        // Invalidate first, fill in, validate last: a reader never sees a half-initialised header as valid.
        var now = Stopwatch.GetTimestamp();
        WriteU32(RingLayout.MagicOffset, 0);
        Fence();
        WriteU16(RingLayout.VersionOffset, RingLayout.LayoutVersion);
        WriteU16(RingLayout.KindOffset, (ushort)kind);
        WriteU32(RingLayout.SlotCountOffset, (uint)slotCount);
        WriteU32(RingLayout.SlotSizeOffset, (uint)SlotSize);
        WriteI64(RingLayout.FrequencyOffset, Stopwatch.Frequency);
        WriteI64(RingLayout.WriteCountOffset, 0);
        WriteI64(RingLayout.HeartbeatOffset, now);
        WriteI64(RingLayout.StartTickOffset, now);
        WriteU32(RingLayout.ProcessIdOffset, (uint)Environment.ProcessId);
        WriteU32(RingLayout.PayloadSchemaOffset, payloadSchema);
        Fence();
        WriteU32(RingLayout.MagicOffset, RingLayout.Magic);
        Fence();
    }

    public string Name { get; }
    public int SlotCount { get; }
    public int SlotSize { get; }
    public int MaxPayloadBytes { get; }
    public long WriteCount => _count;

    /// <summary> Commits one slot and returns its frame index. A payload longer than the slot is cut. </summary>
    public long Write(long tick, uint flags, ReadOnlySpan<byte> payload)
    {
        var index = _count;
        var slot = RingLayout.HeaderBytes + (index & (SlotCount - 1)) * SlotSize;
        var bytes = Math.Min(payload.Length, MaxPayloadBytes);

        var sequence = ReadI64(slot + RingLayout.SequenceOffset);
        if ((sequence & 1) != 0)
        {
            sequence++;   // a previous writer died mid-slot
        }

        WriteI64(slot + RingLayout.SequenceOffset, sequence + 1);
        Fence();
        WriteI64(slot + RingLayout.TickOffset, tick);
        WriteI64(slot + RingLayout.IndexOffset, index);
        WriteU32(slot + RingLayout.FlagsOffset, flags);
        WriteU32(slot + RingLayout.PayloadBytesOffset, (uint)bytes);
        _buffer.WriteSpan(_base + (ulong)(slot + RingLayout.SlotHeaderBytes), payload[..bytes]);
        Fence();
        WriteI64(slot + RingLayout.SequenceOffset, sequence + 2);
        Fence();
        _count = index + 1;
        WriteI64(RingLayout.WriteCountOffset, _count);
        WriteI64(RingLayout.HeartbeatOffset, tick);
        return index;
    }

    /// <summary> Tells readers the writer is alive while it has nothing to write. </summary>
    public void Heartbeat(long tick) => WriteI64(RingLayout.HeartbeatOffset, tick);

    public void Dispose()
    {
        _view.Dispose();
        _file.Dispose();
    }

    private static void Fence() => Interlocked.MemoryBarrier();
    private long ReadI64(long offset) => _buffer.Read<long>(_base + (ulong)offset);
    private void WriteI64(long offset, long value) => _buffer.Write(_base + (ulong)offset, value);
    private void WriteU32(long offset, uint value) => _buffer.Write(_base + (ulong)offset, value);
    private void WriteU16(long offset, ushort value) => _buffer.Write(_base + (ulong)offset, value);
}

public enum RingReadResult
{
    Ok,
    NotYetWritten,
    Overwritten,
    Busy,
}

/// <summary>
/// One reader of a ring; any number can read at once. Opens an existing ring only (never creates one, so it cannot
/// leave a wrong-sized map behind for the writer). Follows writer restarts (new start tick) and counts slots lost to
/// a reader that fell more than a ring behind. Slots an old writer committed after the reader's last poll and before a
/// restart are lost uncounted (at most one poll interval). Not thread-safe: one thread reads.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class RingReader : IDisposable
{
    private const int Attempts = 8;

    private readonly MemoryMappedFile _file;
    private readonly MemoryMappedViewAccessor _view;
    private readonly SafeBuffer _buffer;
    private readonly ulong _base;
    private readonly long _capacity;
    private long _startTick;
    private long _next;
    private byte[] _payload = Array.Empty<byte>();

    private RingReader(string name, MemoryMappedFile file)
    {
        Name = name;
        _file = file;
        _view = file.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read);
        _buffer = _view.SafeMemoryMappedViewHandle;
        _base = (ulong)_view.PointerOffset;
        _capacity = (long)_buffer.ByteLength - (long)_base;
    }

    /// <summary> Opens the ring if its writer has created it, positioned at the newest slot (only new slots are read). </summary>
    public static RingReader? TryOpen(string ring)
    {
        var name = RingLayout.MapName(ring);
        MemoryMappedFile file;
        try
        {
            file = MemoryMappedFile.OpenExisting(name, MemoryMappedFileRights.Read);
        }
        catch (System.IO.FileNotFoundException)
        {
            return null;
        }

        var reader = new RingReader(name, file);
        reader.Resync(fromStart: false);
        return reader;
    }

    public string Name { get; }

    /// <summary> Header valid (magic, layout version, sizes that fit the map). </summary>
    public bool IsValid => ReadU32(RingLayout.MagicOffset) == RingLayout.Magic
                           && ReadU16(RingLayout.VersionOffset) == RingLayout.LayoutVersion
                           && SlotCount > 0
                           && RingLayout.Capacity(SlotCount, SlotSize) <= _capacity;

    public RingKind Kind => (RingKind)ReadU16(RingLayout.KindOffset);
    public int SlotCount => (int)ReadU32(RingLayout.SlotCountOffset);
    public int SlotSize => (int)ReadU32(RingLayout.SlotSizeOffset);
    public int MaxPayloadBytes => SlotSize - RingLayout.SlotHeaderBytes;
    public long Frequency => ReadI64(RingLayout.FrequencyOffset);
    public long WriteCount => ReadI64(RingLayout.WriteCountOffset);
    public long HeartbeatTick => ReadI64(RingLayout.HeartbeatOffset);
    public long StartTick => ReadI64(RingLayout.StartTickOffset);
    public int WriterProcessId => (int)ReadU32(RingLayout.ProcessIdOffset);
    public uint PayloadSchema => ReadU32(RingLayout.PayloadSchemaOffset);

    /// <summary> Next frame index this reader will deliver. </summary>
    public long Next => _next;

    /// <summary> Slots lost because this reader fell more than a ring behind, or a slot was overwritten mid-read. </summary>
    public long Dropped { get; private set; }

    /// <summary> Times the reader saw the writer start over. </summary>
    public int Restarts { get; private set; }

    /// <summary> Reads that had to retry because the writer was in the slot (each retry is caught, never delivered). </summary>
    public long Retries { get; private set; }

    public bool WriterAlive(long nowTick, TimeSpan maxAge) =>
        IsValid && nowTick - HeartbeatTick <= (long)(maxAge.TotalSeconds * Frequency);

    /// <summary> Delivers every slot committed since the last call, oldest first. Returns how many. </summary>
    public int Poll(RingSlotHandler handler)
    {
        if (!IsValid)
        {
            return 0;
        }

        var startTick = StartTick;
        var count = WriteCount;
        if (startTick != _startTick || count < _next)
        {
            Restarts++;
            _startTick = startTick;
            _next = Math.Max(0, count - SlotCount);
        }

        var slots = SlotCount;
        if (count - _next > slots)
        {
            Dropped += count - slots - _next;
            _next = count - slots;
        }

        EnsureBuffer();
        var delivered = 0;
        while (_next < count)
        {
            var result = TryRead(_next, _payload, out var slot);
            if (result == RingReadResult.Ok)
            {
                handler(in slot, new ReadOnlySpan<byte>(_payload, 0, slot.PayloadBytes));
                delivered++;
            }
            else
            {
                Dropped++;   // overwritten (or still being overwritten) while we read it: the writer lapped us
            }

            _next++;
        }

        return delivered;
    }

    /// <summary> Copies the newest committed slot, without moving <see cref="Next"/>. </summary>
    public bool TryReadLatest(Span<byte> payload, out RingSlot slot)
    {
        slot = default;
        if (!IsValid)
        {
            return false;
        }

        for (var attempt = 0; attempt < Attempts; attempt++)
        {
            var count = WriteCount;
            if (count == 0)
            {
                return false;
            }

            if (TryRead(count - 1, payload, out slot) == RingReadResult.Ok)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary> Copies one slot by frame index. The payload span must hold <see cref="MaxPayloadBytes"/>. </summary>
    public RingReadResult TryRead(long index, Span<byte> payload, out RingSlot slot)
    {
        slot = default;
        var slotCount = SlotCount;
        var slotSize = SlotSize;
        var offset = RingLayout.HeaderBytes + (index & (slotCount - 1)) * slotSize;
        var maxPayload = Math.Min(slotSize - RingLayout.SlotHeaderBytes, payload.Length);

        for (var attempt = 0; attempt < Attempts; attempt++)
        {
            var before = ReadI64(offset + RingLayout.SequenceOffset);
            if ((before & 1) != 0)
            {
                Retries++;
                Thread.SpinWait(16);
                continue;
            }

            Fence();
            var slotIndex = ReadI64(offset + RingLayout.IndexOffset);
            var tick = ReadI64(offset + RingLayout.TickOffset);
            var flags = ReadU32(offset + RingLayout.FlagsOffset);
            var bytes = (int)Math.Min(ReadU32(offset + RingLayout.PayloadBytesOffset), (uint)maxPayload);
            if (slotIndex == index)
            {
                _buffer.ReadSpan(_base + (ulong)(offset + RingLayout.SlotHeaderBytes), payload[..bytes]);
            }

            Fence();
            if (ReadI64(offset + RingLayout.SequenceOffset) != before)
            {
                Retries++;
                continue;
            }

            if (slotIndex != index)
            {
                return slotIndex > index ? RingReadResult.Overwritten : RingReadResult.NotYetWritten;
            }

            slot = new RingSlot(index, tick, flags, bytes);
            return RingReadResult.Ok;
        }

        return RingReadResult.Busy;
    }

    /// <summary> Positions the reader at the oldest slot still in the ring, or at the newest. </summary>
    public void Resync(bool fromStart)
    {
        _startTick = StartTick;
        var count = WriteCount;
        _next = fromStart ? Math.Max(0, count - SlotCount) : count;
    }

    public void Dispose()
    {
        _view.Dispose();
        _file.Dispose();
    }

    private void EnsureBuffer()
    {
        var size = Math.Max(0, MaxPayloadBytes);
        if (_payload.Length < size)
        {
            _payload = new byte[size];
        }
    }

    private static void Fence() => Interlocked.MemoryBarrier();
    private long ReadI64(long offset) => _buffer.Read<long>(_base + (ulong)offset);
    private uint ReadU32(long offset) => _buffer.Read<uint>(_base + (ulong)offset);
    private ushort ReadU16(long offset) => _buffer.Read<ushort>(_base + (ulong)offset);
}
