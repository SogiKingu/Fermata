using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using RecompOne.Runtime;
using RecompOne.Runtime.Context;
using RecompOne.Runtime.Dispatch;
using RecompOne.Runtime.Events;
using RecompOne.Runtime.Memory;
using RT = RecompOne.Runtime.Runtime;

namespace Fermata;

/*
 * Save states for a static recomp.
 *
 * The MIPS call stack is a real C# call stack here, which can't be saved. So states are only taken and
 * applied inside the SDK VSync() call that the main loop makes once per frame. A state remembers the
 * return address (RA) and stack pointer (SP) of that call, and is only applied when the game is in the
 * same VSync call again, so the live C# call chain matches the one that existed when it was taken.
 *
 * Kept: main RAM, scratchpad, CPU and GTE registers, VRAM (read back from the GPU), SPU RAM and the
 * loaded code overlays, the CD music (track, position, volume). Not kept: SPU voice registers (voices are silenced).
 */
internal sealed class Snapshot
{
    private const uint Magic = 0x54535353; // "SSST"
    private const int Version = 3; // 2: + the recomp's widescreen state, 3: + the recomp's build and the CD music

    private const BindingFlags Priv = BindingFlags.NonPublic | BindingFlags.Instance;
    private const BindingFlags PrivStatic = BindingFlags.NonPublic | BindingFlags.Static;

    internal static readonly FieldInfo RamField = typeof(PSMemory).GetField("_ram", Priv)
                                                  ?? throw new MissingFieldException("PSMemory._ram");
    internal static readonly FieldInfo ScratchField = typeof(PSMemory).GetField("_scratchpad", Priv)
                                                      ?? throw new MissingFieldException("PSMemory._scratchpad");
    private static readonly FieldInfo ActiveField = typeof(Dispatcher).GetField("_active", PrivStatic)
                                                    ?? throw new MissingFieldException("Dispatcher._active");
    private static readonly FieldInfo PendingField = typeof(Dispatcher).GetField("_pending", PrivStatic)
                                                     ?? throw new MissingFieldException("Dispatcher._pending");
    private static readonly MethodInfo RebuildMethod = typeof(Dispatcher).GetMethod("Rebuild", PrivStatic)
                                                       ?? throw new MissingMethodException("Dispatcher.Rebuild");

    internal static readonly FieldInfo[] CpuFields = typeof(CpuContext)
        .GetFields(BindingFlags.Public | BindingFlags.Instance)
        .Where(f => f.FieldType == typeof(uint))
        .OrderBy(f => f.Name, StringComparer.Ordinal)
        .ToArray();

    internal static readonly FieldInfo[] GteFields = typeof(Gte)
        .GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
        .Where(f => !f.IsLiteral && IsPrimitiveOrPrimitiveArray(f.FieldType) && (f.FieldType.IsArray || !f.IsInitOnly))
        .OrderBy(f => f.Name, StringComparer.Ordinal)
        .ToArray();

    public const int VramW = 1024, VramH = 512;

    public long CreatedUtc;
    public uint CallRa, CallSp;
    public byte Stage;
    public string[] Overlays = [];
    public Dictionary<string, uint> Cpu = new();
    public Dictionary<string, byte[]> GteRegs = new();
    public Dictionary<string, string> Patch = new(); // widescreen / display state of the recomp (C# side)
    public string Build = ""; // the recomp build that made it, empty for a state from before 0.3
    public Dictionary<string, int>? Music; // null: leave the music alone
    public byte[] Ram = [];
    public byte[] Scratch = [];
    public byte[] SpuRam = [];
    public ushort[] Vram = [];

    // ---------------------------------------------------------------- capture / apply (game thread, inside VSync)

    public static Snapshot Capture(CpuContext c, PSMemory mem, byte stage)
    {
        var s = new Snapshot
        {
            CreatedUtc = DateTime.UtcNow.ToBinary(),
            Stage = stage,
            Build = Recomp.Build,
            Music = Fermata.Music.Capture(),
            Ram = (byte[])((byte[])RamField.GetValue(mem)!).Clone(),
            Scratch = (byte[])((byte[])ScratchField.GetValue(mem)!).Clone(),
            SpuRam = (byte[])RT.Spu!.Ram.Clone(),
            Vram = new ushort[VramW * VramH]
        };
        ReadVram(RT.Gpu!, s.Vram);
        s.CaptureRegisters(c);
        return s;
    }

    public void CaptureRegisters(CpuContext c)
    {
        CallRa = c.RA;
        CallSp = c.SP;
        Overlays = Dispatcher.ActiveNames;
        Cpu.Clear();
        foreach (var f in CpuFields) Cpu[f.Name] = (uint)f.GetValue(c)!;
        GteRegs.Clear();
        foreach (var f in GteFields)
        {
            var bytes = ToBytes(f.GetValue(null));
            if (bytes != null) GteRegs[f.Name] = bytes;
        }

        Patch = PatchState.Capture();
    }

    public bool Matches(CpuContext c) => CallRa == c.RA && CallSp == c.SP;

    public void Apply(CpuContext c, PSMemory mem)
    {
        var ram = (byte[])RamField.GetValue(mem)!;
        if (ram.Length != Ram.Length)
            throw new InvalidDataException($"RAM size mismatch ({Ram.Length} vs {ram.Length})");

        var spu = RT.Spu!;
        SilenceVoices(spu);

        Buffer.BlockCopy(Ram, 0, ram, 0, ram.Length);
        var scratch = (byte[])ScratchField.GetValue(mem)!;
        Buffer.BlockCopy(Scratch, 0, scratch, 0, Math.Min(scratch.Length, Scratch.Length));

        RestoreOverlays(c, mem);

        foreach (var f in CpuFields)
            if (Cpu.TryGetValue(f.Name, out var v))
                f.SetValue(c, v);

        foreach (var f in GteFields)
            if (GteRegs.TryGetValue(f.Name, out var bytes))
                FromBytes(f, bytes);

        WriteVram(RT.Gpu!, Vram);
        spu.DmaWrite(0, SpuRam);

        // the recomp's widescreen code keeps part of its state outside RAM: put it back too, then let it redo its view
        PatchState.Restore(Patch);
        Fermata.Music.Restore(Music);
    }

    private void RestoreOverlays(CpuContext c, IMemory m)
    {
        var current = Dispatcher.ActiveNames;
        if (current.SequenceEqual(Overlays)) return;

        var known = Overlays.Where(Dispatcher.Overlays.ContainsKey).ToArray();
        var active = (List<string>)ActiveField.GetValue(null)!;
        PendingField.SetValue(null, null);
        lock (active)
        {
            active.Clear();
            active.AddRange(known);
        }

        RebuildMethod.Invoke(null, null);

        // let the other patches (widescreen, translation...) react to overlays that just became active
        foreach (var name in known.Except(current))
            Event.Dispatch(new OverlayLoadedEvent { Context = c, Memory = m, Name = name });
    }

    private static void SilenceVoices(Spu spu)
    {
        spu.WriteReg16(0x1F801D8Cu, 0xFFFF); // KOFF voices 0-15
        spu.WriteReg16(0x1F801D8Eu, 0x00FF); // KOFF voices 16-23
        for (uint v = 0; v < 24; v++)
            spu.WriteReg16(0x1F801C0Cu + v * 16u, 0); // current ADSR volume
    }

    public static void ReadVram(Gpu gpu, ushort[] px)
    {
        gpu.WriteGp0(0x01000000u); // clear texture cache
        gpu.WriteGp0(0xC0000000u); // VRAM -> CPU
        gpu.WriteGp0(0u); // x = 0, y = 0
        gpu.WriteGp0(((uint)VramH << 16) | VramW); // the whole VRAM (encodes as 0 = max)
        for (var i = 0; i < px.Length; i += 2)
        {
            var w = gpu.ReadData();
            px[i] = (ushort)w;
            px[i + 1] = (ushort)(w >> 16);
        }
    }

    private static void WriteVram(Gpu gpu, ushort[] px)
    {
        if (px.Length != VramW * VramH) throw new InvalidDataException("bad VRAM size");

        var stat = gpu.ReadStat();
        var maskBits = ((stat >> 11) & 1u) | (((stat >> 12) & 1u) << 1);

        gpu.WriteGp0(0xE6000000u); // don't set / check mask bits during the upload
        gpu.WriteGp0(0x01000000u);
        gpu.WriteGp0(0xA0000000u); // CPU -> VRAM
        gpu.WriteGp0(0u);
        gpu.WriteGp0(((uint)VramH << 16) | VramW);
        for (var i = 0; i < px.Length; i += 2)
            gpu.WriteGp0(px[i] | ((uint)px[i + 1] << 16));
        gpu.WriteGp0(0xE6000000u | maskBits);
    }

    // ---------------------------------------------------------------- file io (any thread)

    public void Write(string path)
    {
        var tmp = path + ".tmp";
        using (var fs = File.Create(tmp))
        using (var z = new GZipStream(fs, CompressionLevel.Fastest))
        using (var w = new BinaryWriter(z))
        {
            w.Write(Magic);
            w.Write(Version);
            w.Write(CreatedUtc);
            w.Write(CallRa);
            w.Write(CallSp);
            w.Write(Stage);

            w.Write(Overlays.Length);
            foreach (var o in Overlays) w.Write(o);

            w.Write(Cpu.Count);
            foreach (var (k, v) in Cpu)
            {
                w.Write(k);
                w.Write(v);
            }

            w.Write(GteRegs.Count);
            foreach (var (k, v) in GteRegs)
            {
                w.Write(k);
                WriteBlob(w, v);
            }

            w.Write(Patch.Count);
            foreach (var (k, v) in Patch)
            {
                w.Write(k);
                w.Write(v);
            }

            w.Write(Build);
            w.Write(Music?.Count ?? 0);
            if (Music != null)
                foreach (var (k, v) in Music)
                {
                    w.Write(k);
                    w.Write(v);
                }

            WriteBlob(w, Ram);
            WriteBlob(w, Scratch);
            WriteBlob(w, SpuRam);
            WriteBlob(w, MemoryMarshal.AsBytes(Vram.AsSpan()));
        }

        File.Move(tmp, path, true);
    }

    public static Snapshot Read(string path)
    {
        using var fs = File.OpenRead(path);
        using var z = new GZipStream(fs, CompressionMode.Decompress);
        using var r = new BinaryReader(z);

        if (r.ReadUInt32() != Magic) throw new InvalidDataException("not a save state file");
        var version = r.ReadInt32();
        if (version is < 1 or > Version) throw new InvalidDataException($"unsupported version {version}");

        var s = new Snapshot
        {
            CreatedUtc = r.ReadInt64(),
            CallRa = r.ReadUInt32(),
            CallSp = r.ReadUInt32(),
            Stage = r.ReadByte()
        };

        s.Overlays = new string[r.ReadInt32()];
        for (var i = 0; i < s.Overlays.Length; i++) s.Overlays[i] = r.ReadString();

        var cpuCount = r.ReadInt32();
        for (var i = 0; i < cpuCount; i++) s.Cpu[r.ReadString()] = r.ReadUInt32();

        var gteCount = r.ReadInt32();
        for (var i = 0; i < gteCount; i++) s.GteRegs[r.ReadString()] = ReadBlob(r);

        if (version >= 2)
        {
            var patchCount = r.ReadInt32();
            for (var i = 0; i < patchCount; i++) s.Patch[r.ReadString()] = r.ReadString();
        }

        if (version >= 3)
        {
            s.Build = r.ReadString();
            var musicCount = r.ReadInt32();
            s.Music = new Dictionary<string, int>();
            for (var i = 0; i < musicCount; i++) s.Music[r.ReadString()] = r.ReadInt32();
        }

        s.Ram = ReadBlob(r);
        s.Scratch = ReadBlob(r);
        s.SpuRam = ReadBlob(r);
        var vram = ReadBlob(r);
        s.Vram = new ushort[vram.Length / 2];
        Buffer.BlockCopy(vram, 0, s.Vram, 0, s.Vram.Length * 2);
        return s;
    }

    private static void WriteBlob(BinaryWriter w, ReadOnlySpan<byte> data)
    {
        w.Write(data.Length);
        w.Write(data);
    }

    private static byte[] ReadBlob(BinaryReader r)
    {
        var len = r.ReadInt32();
        var data = r.ReadBytes(len);
        if (data.Length != len) throw new EndOfStreamException("save state file is truncated");
        return data;
    }

    // ---------------------------------------------------------------- reflection helpers

    private static bool IsPrimitiveOrPrimitiveArray(Type t)
    {
        if (t.IsArray) return t.GetArrayRank() == 1 && t.GetElementType()!.IsPrimitive;
        return t.IsPrimitive;
    }

    private static byte[]? ToBytes(object? value)
    {
        switch (value)
        {
            case null: return null;
            case Array a:
                var bytes = new byte[Buffer.ByteLength(a)];
                Buffer.BlockCopy(a, 0, bytes, 0, bytes.Length);
                return bytes;
            case bool b: return [(byte)(b ? 1 : 0)];
            case byte b: return [b];
            case sbyte b: return [(byte)b];
            case short v: return BitConverter.GetBytes(v);
            case ushort v: return BitConverter.GetBytes(v);
            case int v: return BitConverter.GetBytes(v);
            case uint v: return BitConverter.GetBytes(v);
            case long v: return BitConverter.GetBytes(v);
            case ulong v: return BitConverter.GetBytes(v);
            case float v: return BitConverter.GetBytes(v);
            case double v: return BitConverter.GetBytes(v);
            default: return null;
        }
    }

    private static void FromBytes(FieldInfo f, byte[] d)
    {
        var t = f.FieldType;
        if (t.IsArray)
        {
            if (f.GetValue(null) is not Array arr) return;
            Buffer.BlockCopy(d, 0, arr, 0, Math.Min(Buffer.ByteLength(arr), d.Length));
            return;
        }

        object? v = Type.GetTypeCode(t) switch
        {
            TypeCode.Boolean => d[0] != 0,
            TypeCode.Byte => d[0],
            TypeCode.SByte => (sbyte)d[0],
            TypeCode.Int16 => BitConverter.ToInt16(d),
            TypeCode.UInt16 => BitConverter.ToUInt16(d),
            TypeCode.Int32 => BitConverter.ToInt32(d),
            TypeCode.UInt32 => BitConverter.ToUInt32(d),
            TypeCode.Int64 => BitConverter.ToInt64(d),
            TypeCode.UInt64 => BitConverter.ToUInt64(d),
            TypeCode.Single => BitConverter.ToSingle(d),
            TypeCode.Double => BitConverter.ToDouble(d),
            _ => null
        };
        if (v != null) f.SetValue(null, v);
    }
}

/// <summary>A memory image kept as 4 KB pages; pages that did not change are shared with the previous image.</summary>
internal sealed class Paged
{
    public const int PageSize = 4096;
    public readonly byte[][] Pages;
    public readonly int Length;

    private Paged(int length)
    {
        Length = length;
        Pages = new byte[(length + PageSize - 1) / PageSize][];
    }

    public static Paged From(ReadOnlySpan<byte> src, Paged? prev, ref long newBytes)
    {
        var p = new Paged(src.Length);
        var same = prev != null && prev.Length == src.Length;
        for (var i = 0; i < p.Pages.Length; i++)
        {
            var off = i * PageSize;
            var len = Math.Min(PageSize, src.Length - off);
            var chunk = src.Slice(off, len);
            if (same && chunk.SequenceEqual(prev!.Pages[i]))
            {
                p.Pages[i] = prev.Pages[i];
                continue;
            }

            p.Pages[i] = chunk.ToArray();
            newBytes += len;
        }

        return p;
    }

    public void CopyTo(Span<byte> dst)
    {
        for (var i = 0; i < Pages.Length; i++)
            Pages[i].AsSpan().CopyTo(dst.Slice(i * PageSize));
    }
}

/// <summary>Rewind: a ring of recent states, taken every few frames while playing.</summary>
internal sealed class Rewind
{
    private sealed class Entry
    {
        public uint Ra, Sp;
        public string[] Overlays = [];
        public Dictionary<string, uint> Cpu = new();
        public Dictionary<string, byte[]> Gte = new();
        public Dictionary<string, string> Patch = new();
        public Dictionary<string, int> Music = new();
        public Paged Ram = null!, Scratch = null!, Spu = null!, Vram = null!;
        public long Bytes;
    }

    private const long MaxBytes = 384L * 1024 * 1024;
    private const int MaxEntries = 900;

    private readonly List<Entry> _entries = [];
    private long _bytes;
    private int _counter;
    private ushort[] _vramBuf = new ushort[Snapshot.VramW * Snapshot.VramH];
    private Snapshot? _work;

    /// <summary>The music of the last state gone back to: put back once, when the rewind ends (not on every step).</summary>
    public Dictionary<string, int>? MusicAtEnd;

    public int Interval { get; private set; } = 10;
    public int Count => _entries.Count;
    public double Seconds => _entries.Count * Interval / 60.0;

    public void Clear()
    {
        _entries.Clear();
        _bytes = 0;
        _counter = 0;
    }

    /// <summary>Called every frame while playing; takes a state every Interval frames.</summary>
    public void Tick(CpuContext c, PSMemory mem)
    {
        if (++_counter < Interval) return;
        _counter = 0;

        var sw = Stopwatch.StartNew();
        var prev = _entries.Count > 0 ? _entries[^1] : null;
        long added = 0;

        Snapshot.ReadVram(RT.Gpu!, _vramBuf);
        var e = new Entry
        {
            Ra = c.RA,
            Sp = c.SP,
            Overlays = Dispatcher.ActiveNames,
            Ram = Paged.From((byte[])Snapshot.RamField.GetValue(mem)!, prev?.Ram, ref added),
            Scratch = Paged.From((byte[])Snapshot.ScratchField.GetValue(mem)!, prev?.Scratch, ref added),
            Spu = Paged.From(RT.Spu!.Ram, prev?.Spu, ref added),
            Vram = Paged.From(MemoryMarshal.AsBytes(_vramBuf.AsSpan()), prev?.Vram, ref added)
        };

        var regs = new Snapshot();
        regs.CaptureRegisters(c);
        e.Cpu = regs.Cpu;
        e.Gte = regs.GteRegs;
        e.Patch = regs.Patch;
        e.Music = Music.Capture();
        e.Bytes = added + 4096;

        _entries.Add(e);
        _bytes += e.Bytes;
        while (_entries.Count > 1 && (_bytes > MaxBytes || _entries.Count > MaxEntries))
        {
            _bytes -= _entries[0].Bytes;
            _entries.RemoveAt(0);
        }

        // a slow GPU read back: take states less often so the game stays smooth
        var ms = sw.Elapsed.TotalMilliseconds;
        if (ms > 6 && Interval < 30) Interval += 5;
        else if (ms < 2 && Interval > 10) Interval -= 1;
    }

    /// <summary>Goes one state back. False when there is nothing left to go back to.</summary>
    public bool StepBack(CpuContext c, PSMemory mem)
    {
        while (_entries.Count > 0)
        {
            var e = _entries[^1];
            _entries.RemoveAt(_entries.Count - 1);
            _bytes -= e.Bytes;
            if (e.Ra != c.RA || e.Sp != c.SP) continue; // taken in another VSync call: can't be applied here

            var w = _work ??= new Snapshot();
            if (w.Ram.Length != e.Ram.Length) w.Ram = new byte[e.Ram.Length];
            if (w.Scratch.Length != e.Scratch.Length) w.Scratch = new byte[e.Scratch.Length];
            if (w.SpuRam.Length != e.Spu.Length) w.SpuRam = new byte[e.Spu.Length];
            if (w.Vram.Length != Snapshot.VramW * Snapshot.VramH) w.Vram = new ushort[Snapshot.VramW * Snapshot.VramH];

            e.Ram.CopyTo(w.Ram);
            e.Scratch.CopyTo(w.Scratch);
            e.Spu.CopyTo(w.SpuRam);
            e.Vram.CopyTo(MemoryMarshal.AsBytes(w.Vram.AsSpan()));
            w.CallRa = e.Ra;
            w.CallSp = e.Sp;
            w.Overlays = e.Overlays;
            w.Cpu = e.Cpu;
            w.GteRegs = e.Gte;
            w.Patch = e.Patch;
            w.Apply(c, mem);
            MusicAtEnd = e.Music;
            _counter = 0;
            return true;
        }

        _bytes = 0;
        return false;
    }
}

/// <summary>
/// The recomp's widescreen code (WidescreenPatch, DisplayModeHooks...) keeps state in C# fields: camera and room
/// tracking, HUD margins, the scanned stage symbols, transition images, the display mode. A state carries them
/// so 16:9 matches the RAM it is loaded with; afterwards the widescreen view is applied again.
/// </summary>
internal static class PatchState
{
    private static readonly string[] TypeNames =
    [
        "Recompiled.WidescreenPatch", "Recompiled.DisplayModeHooks", "Recompiled.RichterCutscenePatch", "Recompiled.LevelEventHooks"
    ];

    private static FieldInfo[]? _fields;
    private static FieldInfo? _viewPending;
    private static MethodInfo? _refresh;

    private static FieldInfo[] Fields => _fields ??= Find();

    private static FieldInfo[] Find()
    {
        var list = new List<FieldInfo>();
        foreach (var name in TypeNames)
        {
            var t = Recomp.Find(name);
            if (t == null) continue;
            foreach (var f in t.GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic))
            {
                if (f.IsLiteral || f.IsInitOnly) continue;
                var ft = f.FieldType;
                if (ft.IsPrimitive || ft.IsEnum || ft == typeof(IOverlay)) list.Add(f);
            }

            if (name == "Recompiled.WidescreenPatch")
            {
                _viewPending = t.GetField("_viewPending", BindingFlags.Static | BindingFlags.NonPublic);
                _refresh = t.GetMethod("Refresh", BindingFlags.Static | BindingFlags.Public, Type.EmptyTypes);
            }
        }

        return list.ToArray();
    }

    private static string Key(FieldInfo f) => f.DeclaringType!.Name + "." + f.Name;

    public static Dictionary<string, string> Capture()
    {
        var d = new Dictionary<string, string>();
        try
        {
            foreach (var f in Fields)
            {
                var v = f.GetValue(null);
                d[Key(f)] = v switch
                {
                    null => "",
                    IOverlay o => o.Name,
                    Enum e => Convert.ToInt64(e).ToString(System.Globalization.CultureInfo.InvariantCulture),
                    IConvertible c => c.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    _ => ""
                };
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[Fermata] widescreen state: {ex.Message}");
        }

        return d;
    }

    public static void Restore(Dictionary<string, string> d)
    {
        if (d.Count == 0)
        {
            Reapply(); // an old state without it: at least apply the view again
            return;
        }

        var inv = System.Globalization.CultureInfo.InvariantCulture;
        foreach (var f in Fields)
        {
            if (!d.TryGetValue(Key(f), out var s)) continue;
            try
            {
                var t = f.FieldType;
                object? v;
                if (t == typeof(IOverlay)) v = s.Length > 0 && Dispatcher.Overlays.TryGetValue(s, out var o) ? o : null;
                else if (t.IsEnum) v = Enum.ToObject(t, long.Parse(s, inv));
                else v = Convert.ChangeType(s, t, inv);
                f.SetValue(null, v);
            }
            catch (Exception)
            {
                // a field that changed type in a recomp update: leave it as it is
            }
        }

        Reapply();
    }

    private static void Reapply()
    {
        try
        {
            _ = Fields;
            _viewPending?.SetValue(null, true);
            _refresh?.Invoke(null, null);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[Fermata] widescreen refresh: {ex.Message}");
        }
    }
}
