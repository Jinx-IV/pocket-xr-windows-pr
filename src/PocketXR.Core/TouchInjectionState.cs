using System;
using System.Buffers.Binary;
using System.Collections.Generic;

namespace PocketXR.Core;

/// <summary>
/// Pure protocol decoding and multi-contact frame assembly for Moonlight/Sunshine
/// SS_TOUCH_PACKET (0x55000002, 28 bytes little-endian) mapped to Windows
/// InitializeTouchInjection / InjectTouchInput contacts.
/// </summary>
public sealed class TouchInjectionState
{
    public const uint Magic = 0x55000002;
    public const int PacketLength = 28;
    public const int MaxContacts = 10;

    public const byte EventHover = 0;
    public const byte EventDown = 1;
    public const byte EventUp = 2;
    public const byte EventMove = 3;
    public const byte EventCancel = 4;
    public const byte EventButtonOnly = 5;
    public const byte EventHoverLeave = 6;
    public const byte EventCancelAll = 7;

    public const ushort RotationUnknown = 0xFFFF;

    // Win32 POINTER_FLAGS values used by InjectTouchInput.
    public const uint FlagInRange = 0x00000002;
    public const uint FlagInContact = 0x00000004;
    public const uint FlagCanceled = 0x00008000;
    public const uint FlagDown = 0x00010000;
    public const uint FlagUpdate = 0x00020000;
    public const uint FlagUp = 0x00040000;

    public readonly record struct Packet(
        byte EventType,
        ushort Rotation,
        uint PointerId,
        float X,
        float Y,
        float Pressure,
        float Major,
        float Minor);

    public readonly record struct ContactFrame(
        uint WinPointerId,
        int PixelX,
        int PixelY,
        int RadiusPx,
        uint Orientation,
        uint Pressure,
        uint Flags);

    private readonly struct ActiveContact
    {
        public readonly uint WinPointerId;
        public readonly int PixelX;
        public readonly int PixelY;
        public readonly int RadiusPx;
        public readonly uint Orientation;
        public readonly uint Pressure;

        public ActiveContact(uint winPointerId, int pixelX, int pixelY, int radiusPx, uint orientation, uint pressure)
        {
            WinPointerId = winPointerId;
            PixelX = pixelX;
            PixelY = pixelY;
            RadiusPx = radiusPx;
            Orientation = orientation;
            Pressure = pressure;
        }
    }

    private readonly Dictionary<uint, ActiveContact> active = new();
    private readonly List<uint> winIdsInUse = new();

    public int ActiveCount => active.Count;

    public static bool TryParse(ReadOnlySpan<byte> p, out Packet packet)
    {
        if (p.Length < PacketLength)
        {
            packet = default;
            return false;
        }
        packet = new Packet(
            EventType: p[0],
            Rotation: BinaryPrimitives.ReadUInt16LittleEndian(p[2..]),
            PointerId: BinaryPrimitives.ReadUInt32LittleEndian(p[4..]),
            X: BinaryPrimitives.ReadSingleLittleEndian(p[8..]),
            Y: BinaryPrimitives.ReadSingleLittleEndian(p[12..]),
            Pressure: BinaryPrimitives.ReadSingleLittleEndian(p[16..]),
            Major: BinaryPrimitives.ReadSingleLittleEndian(p[20..]),
            Minor: BinaryPrimitives.ReadSingleLittleEndian(p[24..]));
        return true;
    }

    public static (int X, int Y) MapToArea(float normX, float normY, int areaX, int areaY, int areaW, int areaH, out bool valid)
    {
        if (!float.IsFinite(normX) || !float.IsFinite(normY) || areaW <= 0 || areaH <= 0)
        {
            valid = false;
            return (0, 0);
        }
        float nx = Math.Clamp(normX, 0f, 1f);
        float ny = Math.Clamp(normY, 0f, 1f);
        int px = areaX + (int)Math.Round(nx * Math.Max(0, areaW - 1));
        int py = areaY + (int)Math.Round(ny * Math.Max(0, areaH - 1));
        valid = true;
        return (px, py);
    }

    public static int ComputeRadiusPx(float major, float minor, int areaW, int areaH)
    {
        float m = 0f;
        if (float.IsFinite(major) && major > m) m = major;
        if (float.IsFinite(minor) && minor > m) m = minor;
        if (m <= 0f) return 4;
        float clamped = Math.Clamp(m, 0f, 1f);
        int minDim = Math.Max(1, Math.Min(areaW, areaH));
        return Math.Clamp((int)Math.Round((double)clamped * minDim * 0.5), 4, 64);
    }

    public static uint ComputePressure(float pressure)
    {
        if (!float.IsFinite(pressure) || pressure <= 0f) return 512u;
        float clamped = Math.Clamp(pressure, 0f, 1f);
        return (uint)Math.Clamp((int)Math.Round((double)clamped * 1024.0), 1, 1024);
    }

    public static uint ComputeOrientation(ushort rotation)
    {
        if (rotation == RotationUnknown) return 0u;
        return (uint)(rotation % 360);
    }

    /// <summary>
    /// Applies one decoded packet and returns the full Win32 InjectTouchInput frame
    /// containing EVERY currently active contact (Windows drops omitted contacts).
    /// Returns an empty array when no Win32 injection call is needed.
    /// </summary>
    public ContactFrame[] Apply(Packet pkt, int areaX, int areaY, int areaW, int areaH)
    {
        switch (pkt.EventType)
        {
            case EventCancelAll:
                return ReleaseAll();
            case EventUp:
            case EventCancel:
            case EventHoverLeave:
                return BuildRelease(pkt, areaX, areaY, areaW, areaH, canceled: pkt.EventType != EventUp);
            case EventDown:
                return BuildDownOrMove(pkt, areaX, areaY, areaW, areaH, allowNew: true);
            case EventMove:
                return BuildDownOrMove(pkt, areaX, areaY, areaW, areaH, allowNew: false);
            default:
                return Array.Empty<ContactFrame>();
        }
    }

    /// <summary>Builds a cancel-all frame lifting every active contact and clears state.</summary>
    public ContactFrame[] ReleaseAll()
    {
        if (active.Count == 0) return Array.Empty<ContactFrame>();
        var frames = new ContactFrame[active.Count];
        int i = 0;
        foreach (var c in active.Values)
        {
            frames[i++] = new ContactFrame(c.WinPointerId, c.PixelX, c.PixelY, c.RadiusPx, c.Orientation, c.Pressure,
                FlagUp | FlagCanceled);
        }
        active.Clear();
        winIdsInUse.Clear();
        return frames;
    }

    /// <summary>Clears tracked state after a fatal Win32 injection error without emitting a frame.</summary>
    public void Clear()
    {
        active.Clear();
        winIdsInUse.Clear();
    }

    private uint AllocateWinPointerId()
    {
        for (uint candidate = 1; candidate <= MaxContacts; candidate++)
        {
            if (!winIdsInUse.Contains(candidate))
            {
                winIdsInUse.Add(candidate);
                return candidate;
            }
        }
        return 0;
    }

    private ContactFrame[] BuildDownOrMove(Packet pkt, int areaX, int areaY, int areaW, int areaH, bool allowNew)
    {
        var (px, py) = MapToArea(pkt.X, pkt.Y, areaX, areaY, areaW, areaH, out bool valid);
        if (!valid) return Array.Empty<ContactFrame>();

        bool isNew = !active.TryGetValue(pkt.PointerId, out var existing);
        if (isNew && !allowNew) return Array.Empty<ContactFrame>();
        uint winId;
        if (isNew)
        {
            if (active.Count >= MaxContacts) return Array.Empty<ContactFrame>();
            winId = AllocateWinPointerId();
            if (winId == 0) return Array.Empty<ContactFrame>();
        }
        else
        {
            winId = existing.WinPointerId;
        }

        var updated = new ActiveContact(
            winId,
            px,
            py,
            ComputeRadiusPx(pkt.Major, pkt.Minor, areaW, areaH),
            ComputeOrientation(pkt.Rotation),
            ComputePressure(pkt.Pressure));
        active[pkt.PointerId] = updated;

        var frames = new ContactFrame[active.Count];
        int i = 0;
        foreach (var kv in active)
        {
            var c = kv.Value;
            uint flags = kv.Key == pkt.PointerId && isNew
                ? (FlagInRange | FlagInContact | FlagDown)
                : (FlagInRange | FlagInContact | FlagUpdate);
            frames[i++] = new ContactFrame(c.WinPointerId, c.PixelX, c.PixelY, c.RadiusPx, c.Orientation, c.Pressure, flags);
        }
        return frames;
    }

    private ContactFrame[] BuildRelease(Packet pkt, int areaX, int areaY, int areaW, int areaH, bool canceled)
    {
        if (!active.TryGetValue(pkt.PointerId, out var target)) return Array.Empty<ContactFrame>();
        if (!canceled)
        {
            var (px, py) = MapToArea(pkt.X, pkt.Y, areaX, areaY, areaW, areaH, out bool valid);
            if (valid)
            {
                target = new ActiveContact(target.WinPointerId, px, py, target.RadiusPx, target.Orientation, target.Pressure);
                active[pkt.PointerId] = target;
            }
        }
        var frames = new ContactFrame[active.Count];
        int i = 0;
        foreach (var kv in active)
        {
            var c = kv.Value;
            uint flags = kv.Key == pkt.PointerId
                ? (canceled ? (FlagUp | FlagCanceled) : FlagUp)
                : (FlagInRange | FlagInContact | FlagUpdate);
            frames[i++] = new ContactFrame(c.WinPointerId, c.PixelX, c.PixelY, c.RadiusPx, c.Orientation, c.Pressure, flags);
        }
        active.Remove(pkt.PointerId);
        winIdsInUse.Remove(target.WinPointerId);
        return frames;
    }
}
