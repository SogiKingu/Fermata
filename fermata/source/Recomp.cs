using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using RecompOne.Runtime.Host;
using RecompOne.Runtime.Sdk;
using RecompOne.UI;
using RT = RecompOne.Runtime.Runtime;

namespace Fermata;

/// <summary>
/// Everything Fermata takes from the game's own code by name instead of at compile time. When a recomp update renames
/// or removes one of them, only that row disappears from the menu; before, the whole mod stopped compiling.
/// </summary>
internal static class Recomp
{
    private const BindingFlags AnyStatic = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    /// <summary>The game's assembly (sotn.dll).</summary>
    public static readonly Assembly? Game = AppDomain.CurrentDomain.GetAssemblies()
        .FirstOrDefault(a => a.GetType("Recompiled.Entry", false) != null);

    /// <summary>The exact build of the recomp, "v1.3.0p+1b07051...". Empty when it can't be told.</summary>
    public static readonly string Build =
        Game?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "";

    public static string Short(string build) => build.Split('+')[0];

    public static Type? Find(string type) => Game?.GetType(type, false);

    /// <summary>A static field or property of the game's code.</summary>
    internal sealed class Member<T>
    {
        private readonly FieldInfo? _field;
        private readonly PropertyInfo? _prop;

        public Member(string type, string name)
        {
            var t = Find(type);
            _field = t?.GetField(name, AnyStatic);
            if (_field != null && _field.FieldType != typeof(T)) _field = null;
            if (_field != null) return;
            _prop = t?.GetProperty(name, AnyStatic);
            if (_prop != null && (_prop.PropertyType != typeof(T) || !_prop.CanRead)) _prop = null;
        }

        public bool Exists => _field != null || _prop != null;

        public T Value
        {
            get => _field != null ? (T)_field.GetValue(null)! : _prop != null ? (T)_prop.GetValue(null)! : default!;
            set
            {
                if (_field != null) _field.SetValue(null, value);
                else if (_prop is { CanWrite: true }) _prop.SetValue(null, value);
            }
        }
    }

    private const string Move = "Recompiled.MovementCheat", Player = "Sotn.Player";

    public static readonly Member<bool> Invincible = new(Move, "Invincible"), InfiniteJump = new(Move, "InfiniteJump"),
        NoClip = new(Move, "NoClip"), SpeedOverride = new(Move, "SpeedOverride"), JumpOverride = new(Move, "JumpOverride");

    public static readonly Member<float> SpeedMul = new(Move, "SpeedMul"), JumpStrength = new(Move, "JumpStrength");

    public static readonly Member<int> Hp = new(Player, "Hp"), HpMax = new(Player, "HpMax"), Mp = new(Player, "Mp"),
        MpMax = new(Player, "MpMax"), Hearts = new(Player, "Hearts"), HeartsMax = new(Player, "HeartsMax"),
        Gold = new(Player, "Gold"), Level = new(Player, "Level");

    /// <summary>A picture file as RGBA, read with the game's own loader.</summary>
    public static (byte[] Pixels, int Width, int Height)? LoadPicture(string path)
    {
        var t = Find("Recompiled.RgbaImage");
        var img = t?.GetMethod("Load", AnyStatic, [typeof(string)])?.Invoke(null, [path]);
        if (img == null) return null;
        return ((byte[])t!.GetProperty("Pixels")!.GetValue(img)!, (int)t.GetProperty("Width")!.GetValue(img)!,
            (int)t.GetProperty("Height")!.GetValue(img)!);
    }

    /// <summary>
    /// Changes the recomp's panel list between two frames. The list is walked while the window draws, and mods are
    /// loaded on another thread meanwhile (or from inside a panel, when switched on in the Mods list): changing it
    /// right there could crash the game with "Collection was modified".
    /// </summary>
    public static void BetweenFrames(Action change)
    {
        if (!GpuJobs.IsOwner) GpuJobs.Run(change);
        else Task.Run(() => GpuJobs.Run(change));
    }
}

/// <summary>
/// The CD music: which track, how far into it, and its volume. The recomp keeps this outside the game's memory, so
/// a state has to carry it for the right music to come back.
/// </summary>
internal static class Music
{
    private const BindingFlags Priv = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
    private const uint CdVolL = 0x1F801DB0u, CdVolR = 0x1F801DB2u;

    private static readonly string[] Names =
        ["_status", "_mode", "_filterFile", "_filterChannel", "_readActive", "_readyOnlyRead", "_xaActive", "_xaFirstSector", "_seekPending"];

    private static FieldInfo? F(string n) => typeof(LibCd).GetField(n, Priv);

    private static readonly FieldInfo?[] Fields = Names.Select(F).ToArray();
    private static readonly byte[]? Pos = F("_pos")?.GetValue(null) as byte[];
    private static readonly object? StreamGate = F("_streamGate")?.GetValue(null), PosGate = F("_posGate")?.GetValue(null);
    private static readonly MethodInfo? StartPacer = typeof(LibCd).GetMethod("StartXaPacer", Priv, [typeof(bool)]);
    private static readonly MethodInfo? EnsureThread = typeof(LibCd).GetMethod("EnsureXaThread", Priv, Type.EmptyTypes);
    private static readonly MethodInfo? Wake = typeof(LibCd).GetMethod("WakeXa", Priv, Type.EmptyTypes);

    private static readonly bool Supported = Fields.All(f => f != null) && Pos is { Length: 4 } && StreamGate != null &&
                                             PosGate != null && StartPacer != null && EnsureThread != null && Wake != null;

    private static Dictionary<string, int>? _frozen;

    public static Dictionary<string, int> Capture()
    {
        if (_frozen != null) return _frozen;
        var d = new Dictionary<string, int>();
        if (!Supported || RT.Spu is not { } spu) return d;
        lock (StreamGate!)
        {
            for (var i = 0; i < Names.Length; i++) d[Names[i]] = Convert.ToInt32(Fields[i]!.GetValue(null));
            lock (PosGate!)
            {
                d["pos"] = Pos![0] | (Pos[1] << 8) | (Pos[2] << 16) | (Pos[3] << 24);
            }
        }

        d["volL"] = spu.ReadReg16(CdVolL);
        d["volR"] = spu.ReadReg16(CdVolR);
        return d;
    }

    /// <summary>Puts the music back. Nothing happens for an old state without it, or while the game reads data off the disc.</summary>
    public static void Restore(Dictionary<string, int>? d)
    {
        if (!Supported || d is not { Count: > 0 }) return;
        if (_frozen != null)
        {
            _frozen = d;
            return;
        }

        try
        {
            if (ReadsData(d) || ReadsData(Capture())) return;
            lock (StreamGate!)
            {
                XaAudioReset();
                for (var i = 0; i < Names.Length; i++)
                    if (d.TryGetValue(Names[i], out var v))
                        Fields[i]!.SetValue(null, Convert.ChangeType(v, Fields[i]!.FieldType));
                lock (PosGate!)
                {
                    for (var i = 0; i < 4; i++) Pos![i] = (byte)(d["pos"] >> (8 * i));
                }

                StartPacer!.Invoke(null, [false]);
            }

            if (RT.Spu is { } spu)
            {
                spu.WriteReg16(CdVolL, (ushort)d["volL"]);
                spu.WriteReg16(CdVolR, (ushort)d["volR"]);
            }

            EnsureThread!.Invoke(null, null);
            Wake!.Invoke(null, null);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[Fermata] music: {ex.Message}");
        }
    }

    /// <summary>The menu is open: the music stands still too, so it goes on from the same spot (and a save made in the menu has it).</summary>
    public static void Freeze()
    {
        if (!Supported || _frozen != null) return;
        var d = Capture();
        if (d.Count == 0 || d["_xaActive"] == 0 || ReadsData(d)) return;
        lock (StreamGate!) F("_xaActive")!.SetValue(null, false);
        _frozen = d;
    }

    public static void Thaw(bool resume)
    {
        var d = _frozen;
        _frozen = null;
        if (resume) Restore(d);
    }

    private static bool ReadsData(Dictionary<string, int> d) => d["_readActive"] != 0 && (d["_mode"] & 0x40) == 0;

    private static void XaAudioReset() => RecompOne.Runtime.XaAudio.Reset();
}
