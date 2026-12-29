using System;
using System.Buffers.Binary;
using System.Linq;
using PocketXR.Core;

namespace PocketXR.Checks;

internal static class TouchInjectionChecks
{
    private static byte[] MakePacket(byte eventType, uint pointerId, float x, float y,
        float pressure = 0.8f, float major = 0.02f, float minor = 0.01f, ushort rotation = TouchInjectionState.RotationUnknown)
    {
        var buf = new byte[TouchInjectionState.PacketLength];
        buf[0] = eventType;
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(2), rotation);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(4), pointerId);
        BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(8), x);
        BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(12), y);
        BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(16), pressure);
        BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(20), major);
        BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(24), minor);
        return buf;
    }

    public static void Run()
    {
        Check.That(!TouchInjectionState.TryParse(new byte[10], out _), "short touch packet rejected");

        var state = new TouchInjectionState();
        var raw = MakePacket(TouchInjectionState.EventDown, 7, 0.5f, 0.25f, 0.5f, 0.04f, 0.02f, 45);
        Check.That(TouchInjectionState.TryParse(raw, out var p1), "28-byte touch packet parses");
        Check.That(p1.PointerId == 7 && p1.Rotation == 45, "pointer id and rotation decoded");

        var f1 = state.Apply(p1, 100, 50, 1920, 1080);
        Check.That(f1.Length == 1, "first down emits 1 contact");
        Check.That((f1[0].Flags & TouchInjectionState.FlagDown) != 0, "first down has POINTER_FLAG_DOWN");
        Check.That(f1[0].PixelX == 100 + (int)Math.Round(0.5f * 1919), "X mapped into streamed Area");
        Check.That(f1[0].PixelY == 50 + (int)Math.Round(0.25f * 1079), "Y mapped into streamed Area");
        Check.That(f1[0].Orientation == 45 && f1[0].Pressure == 512, "orientation and pressure mapped");

        // Second contact: frame MUST contain both contacts (existing=UPDATE, new=DOWN).
        TouchInjectionState.TryParse(MakePacket(TouchInjectionState.EventDown, 9, 0.75f, 0.75f), out var p2);
        var f2 = state.Apply(p2, 100, 50, 1920, 1080);
        Check.That(f2.Length == 2, "second down includes all active contacts");
        Check.That(f2.Count(c => (c.Flags & TouchInjectionState.FlagDown) != 0) == 1, "only new contact has DOWN");
        Check.That(f2.Count(c => (c.Flags & TouchInjectionState.FlagUpdate) != 0) == 1, "existing contact has UPDATE");
        Check.That(f2[0].WinPointerId != f2[1].WinPointerId, "distinct Win32 pointer IDs assigned");

        // Move first contact: both emitted as UPDATE.
        TouchInjectionState.TryParse(MakePacket(TouchInjectionState.EventMove, 7, 0.6f, 0.4f), out var m1);
        var fm = state.Apply(m1, 100, 50, 1920, 1080);
        Check.That(fm.Length == 2 && fm.All(c => (c.Flags & TouchInjectionState.FlagUpdate) != 0), "move emits UPDATE for all active contacts");

        // Up first contact: frame has first as UP and second as UPDATE, leaving 1 active.
        TouchInjectionState.TryParse(MakePacket(TouchInjectionState.EventUp, 7, 0.6f, 0.4f), out var u1);
        var fu = state.Apply(u1, 100, 50, 1920, 1080);
        Check.That(fu.Length == 2, "up emits both contacts");
        Check.That(fu.Count(c => (c.Flags & TouchInjectionState.FlagUp) != 0) == 1, "lifted contact has UP");
        Check.That(state.ActiveCount == 1, "one contact remains active after lifting first");

        // Cancel all lifts remaining contact with CANCELED and empties table.
        TouchInjectionState.TryParse(MakePacket(TouchInjectionState.EventCancelAll, 0, 0f, 0f), out var ca);
        var fca = state.Apply(ca, 100, 50, 1920, 1080);
        Check.That(fca.Length == 1 && (fca[0].Flags & (TouchInjectionState.FlagUp | TouchInjectionState.FlagCanceled)) ==
            (TouchInjectionState.FlagUp | TouchInjectionState.FlagCanceled), "cancel-all emits UP|CANCELED");
        Check.That(state.ActiveCount == 0, "cancel-all clears active contacts");

        // Non-finite coords ignored safely.
        TouchInjectionState.TryParse(MakePacket(TouchInjectionState.EventDown, 1, float.NaN, 0.5f), out var bad);
        Check.That(state.Apply(bad, 0, 0, 1920, 1080).Length == 0 && state.ActiveCount == 0, "NaN coords ignored");

        // Orphan MOVE without prior DOWN must NOT allocate a contact.
        TouchInjectionState.TryParse(MakePacket(TouchInjectionState.EventMove, 99, 0.4f, 0.4f), out var orphanMove);
        Check.That(state.Apply(orphanMove, 0, 0, 1920, 1080).Length == 0 && state.ActiveCount == 0, "orphan move ignored");

        // Huge float pressure/major/minor clamp cleanly without overflow.
        TouchInjectionState.TryParse(MakePacket(TouchInjectionState.EventDown, 3, 0.5f, 0.5f, 1e38f, 1e38f, 1e38f), out var big);
        var fbig = state.Apply(big, 0, 0, 1920, 1080);
        Check.That(fbig.Length == 1 && fbig[0].Pressure == 1024, "huge pressure clamped to 1024");
        Check.That(fbig[0].RadiusPx >= 1 && fbig[0].RadiusPx <= 256, "huge contact radius clamped");

        // Non-canceled UP updates final pixel coordinates.
        TouchInjectionState.TryParse(MakePacket(TouchInjectionState.EventUp, 3, 0.25f, 0.75f), out var upMoved);
        var fup = state.Apply(upMoved, 0, 0, 1920, 1080);
        Check.That(fup.Length == 1 && fup[0].PixelX == (int)Math.Round(0.25f * 1919), "UP reflects final coordinates");
        Check.That(state.ActiveCount == 0, "contact removed after UP");
    }
}
