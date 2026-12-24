using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Hexa.NET.ImGui;
using RecompOne.Runtime;
using RecompOne.Runtime.Config;
using RecompOne.Runtime.Context;
using RecompOne.Runtime.Events;
using RecompOne.Runtime.Host;
using RecompOne.Runtime.Memory;
using RecompOne.Runtime.Modding;
using RecompOne.UI;
using RT = RecompOne.Runtime.Runtime;

namespace Fermata;

/*
 * Fermata By SogiKingu - an in-game menu for SymphonyRecomp in the style of Oasis Play's menu.
 *
 * Controller (player 1), like Oasis Play:
 *   Menu           PlayStation: touchpad / Xbox Series: Share / other pads: Select + Start (tap)
 *   Select + Start (hold)  close the game
 *   Select + R1    save state          Select + L1    load state
 *   Select + R2    fast forward (hold) Select + L2    rewind (hold)
 *   R3 / L3        save / load (on release; pressing both opens the recomp's own menu instead)
 *                  can be turned off in Save Options
 * Keyboard: F2 menu, F5 save, F8 load, F6/F7 slot, F3 rewind (hold), F4 fast forward (hold), F12 screenshot.
 *
 * While the menu is open the game is paused (the game thread waits inside VSync) and muted.
 */
public sealed class FermataMod : IMod
{
    internal static FermataMod? Instance;

    // Silk.NET.Input.Key values (GLFW layout), hardcoded so the mod doesn't need Silk.NET when it compiles
    private const int KeyEnter = 257, KeyEscape = 256, KeyBackspace = 259, KeyRight = 262, KeyLeft = 263,
        KeyDown = 264, KeyUp = 265, KeyF2 = 291, KeyF3 = 292, KeyF4 = 293, KeyF5 = 294, KeyF6 = 295,
        KeyF7 = 296, KeyF8 = 297, KeyF12 = 301, KeyPadEnter = 335;

    // PlayStation pad bits as the game reads them (PadReadEvent, active low)
    private const ushort PsxSelect = 0x0100, PsxStart = 0x0800, PsxL2 = 0x0001, PsxR2 = 0x0002, PsxL1 = 0x0004, PsxR1 = 0x0008;

    // SOTN RAM addresses (same as wrapers/Game.cs in SymphonyRecomp)
    internal const uint GameStateAddr = 0x8003C734u;
    private const uint EngineStepAddr = 0x8003C9A4u, LoadingAddr = 0x8003CF7Cu,
        StageIdAddr = 0x800974A0u, PlayStepAddr = 0x80073060u;

    internal const int SlotCount = 10;
    private const string Prefix = "mods.fermata.";
    private const long TapMs = 600, CloseHoldMs = 1500;

    private static string PathFor(int slot) => Slots.PathFor(slot);

    private MenuView? _view;
    internal readonly Rewind RewindBuffer = new();

    // ---------------------------------------------------------------- state shared with the game thread
    private volatile bool _pauseRequested;
    private volatile bool _paused;
    private volatile bool _maskAll;
    private volatile bool _selectHeldForGame;
    private volatile int _injectSelectFrames;
    private volatile bool _rewindHeld;
    private volatile bool _rewindEndedNotice;
    private readonly ConcurrentQueue<Action<CpuContext, PSMemory>> _gameActions = new();
    private long _frame;

    // ---------------------------------------------------------------- input state (UI thread)
    private readonly bool[] _held = new bool[32];
    private bool _l2Held, _r2Held;
    private long _selectDownAt;
    private bool _comboUsed;
    private long _startDownAt = -1;
    private bool _closeFired;
    private bool _stickOther; // both sticks touched: that's the recomp's own menu, not save / load
    private bool _rewindCombo, _rewindKey;
    private string _armedId = ""; // restart / close: the first ✕ asks, the second one does it
    private long _armedUntil;
    private const int ConfirmMs = 3000;
    private bool _turboToggle, _turboCombo, _turboKey;
    private bool _waitRelease;
    private int _repeatButton = -1;
    private long _repeatAt;

    internal int Slot;
    private bool _stickSave = true; // R3 / L3 save / load
    private bool _rewindOn = true; // keep the last minutes in memory for the rewind
    private int _autoMinutes = 5; // auto save every ... minutes of play, 0 = off
    private static readonly int[] AutoChoices = [0, 5, 10, 15, 30];
    private double _playedMs; // since the last auto save (game thread)
    private long _lastPlayTick;
    private Snapshot? _beforeLoad; // where you were before the last load
    private string _otherBuildPath = ""; // a save of another recomp build: the first load warns, the second one does it
    private long _otherBuildUntil;
    internal bool Muted;
    internal bool EnglishOnly; // the English only version of the menu (no Arabic), like Oasis Play's language.txt = en

    private void SetEnglishOnly(bool on)
    {
        EnglishOnly = on;
        Settings.Set(Prefix + "englishOnly", on);
    }
    private float _volumeBeforeMute = 1f;

    // ---------------------------------------------------------------- menu model (UI thread)
    internal bool MenuOpen;
    internal Page CurrentPage = Page.Main;
    internal List<Row> Rows = [];
    internal int Sel, FirstRow;
    internal string Status = "";
    internal long StatusUntil;

    internal string NoticeText = "";
    internal long NoticeUntil;

    internal enum Page { Main, States, Cheats, Qol }

    internal sealed class Row
    {
        public string Id = "";
        public string En = "", Ar = "";
        public string ValEn = "", ValAr = "";
        public bool On = true;
        public string Hint = ""; // "English|Arabic"
    }

    public void OnLoad()
    {
        Instance = this;
        // settings from the Easymenu days are carried over
        Slot = Math.Clamp(Settings.Get(Prefix + "slot", Settings.Get("mods.easymenu.slot", 0)), 0, SlotCount - 1);
        EnglishOnly = Settings.Get(Prefix + "englishOnly", Settings.Get("mods.easymenu.englishOnly", false));

        Event.AddListener<VSyncEvent>(OnVSync);
        Event.AddListener<PadReadEvent>(OnPadRead);
        Event.AddListener<ControllerEvent>(OnController);
        Event.AddListener<KeyboardEvent>(OnKey);

        _rewindOn = Settings.Get(Prefix + "rewind", true);
        _stickSave = Settings.Get(Prefix + "stickSave", true);
        _autoMinutes = Math.Clamp(Settings.Get(Prefix + "autoSaveMinutes", 5), 0, 120);

        var view = _view = new MenuView(this);
        Recomp.BetweenFrames(() =>
        {
            if (_view == view) PanelManager.Register(view);
        });
        Pads.Refresh(true);
    }

    public void OnUnload()
    {
        Event.RemoveListener<VSyncEvent>(OnVSync);
        Event.RemoveListener<PadReadEvent>(OnPadRead);
        Event.RemoveListener<ControllerEvent>(OnController);
        Event.RemoveListener<KeyboardEvent>(OnKey);
        var view = _view;
        _view = null;
        if (view != null) Recomp.BetweenFrames(() => PanelManager.Unregister(view));

        _pauseRequested = false;
        _maskAll = false;
        _rewindHeld = false;
        Interrupts.Turbo = false;
        if (Muted) SetMute(false);
        Instance = null;
    }

    public void DrawSettings()
    {
        ImGui.Text("Fermata By SogiKingu");
        ImGui.Separator();
        ImGui.Text($"Controller: {(Pads.Name.Length > 0 ? Pads.Name : "none")} ({Pads.Kind}, menu: {MenuButtonText()})");
        ImGui.Text("Select+R1 save, Select+L1 load, Select+R2 fast forward, Select+L2 rewind, Select+Start hold = close");
        ImGui.Text("Keyboard: F2 menu, F5 save, F8 load, F6/F7 slot, F3 rewind, F4 fast forward, F12 screenshot");
        ImGui.Text($"Screenshots: {Screenshot.Folder}");
        ImGui.Text($"Rewind buffer: {RewindBuffer.Seconds:0} s");
        var english = EnglishOnly;
        if (ImGui.Checkbox("Menu language: English only (off = English + Arabic)", ref english)) SetEnglishOnly(english);
        ImGui.Text($"Open the menu in game with: {MenuButtonText()} (or F2)");
    }

    internal static string MenuButtonText() => Pads.Mode switch
    {
        "touch" => "Touchpad",
        "share" => "Share",
        _ => $"{Pads.Label("select")} + {Pads.Label("start")}"
    };

    // ================================================================ game thread

    private void OnVSync(VSyncEvent e)
    {
        var c = e.Context;
        if (c == null || e.Memory is not PSMemory mem || RT.Gpu == null || RT.Spu == null) return;

        _frame++;
        if (_injectSelectFrames > 0) _injectSelectFrames--;
        if (RT.HardResetPending) RewindBuffer.Clear();

        RunGameActions(c, mem);

        if (_pauseRequested) PauseHere(c, mem);

        try
        {
            if (_rewindHeld && _rewindOn)
            {
                if ((_frame & 1) == 0 && !RewindBuffer.StepBack(c, mem) && !_rewindEndedNotice)
                {
                    _rewindEndedNotice = true;
                    Notice("Can't rewind further|ما فيه ترجيع أكثر");
                }
            }
            else
            {
                _rewindEndedNotice = false;
                if (RewindBuffer.MusicAtEnd != null)
                {
                    Music.Restore(RewindBuffer.MusicAtEnd);
                    RewindBuffer.MusicAtEnd = null;
                }

                if (InGameplay(mem))
                {
                    if (_rewindOn) RewindBuffer.Tick(c, mem);
                    else if (RewindBuffer.Count > 0) RewindBuffer.Clear();
                    AutoSave(c, mem);
                }
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[Fermata] rewind: {ex}");
            RewindBuffer.Clear();
        }
    }

    /// <summary>Saves by itself every few minutes of play, to its own file (never one of the 10 slots).</summary>
    private void AutoSave(CpuContext c, PSMemory mem)
    {
        var now = Environment.TickCount64;
        _playedMs += Math.Clamp(now - _lastPlayTick, 0, 100); // time in the menu or a loading screen doesn't count
        _lastPlayTick = now;
        if (_autoMinutes == 0 || _playedMs < _autoMinutes * 60000.0) return;
        if (Recomp.Hp.Exists && Recomp.Hp.Value <= 0) return; // not while dying
        _playedMs = 0;
        WriteState(Slots.AutoPath, Snapshot.Capture(c, mem, mem.ReadU8(StageIdAddr)), Screenshot.Next(), "");
    }

    private void PauseHere(CpuContext c, PSMemory mem)
    {
        _paused = true;
        var volume = CurrentVolume();
        Audio.SetMasterVolume(0f);
        Music.Freeze();
        try
        {
            while (_pauseRequested && !RT.HardResetPending)
            {
                RunGameActions(c, mem);
                Thread.Sleep(4);
            }
        }
        finally
        {
            Music.Thaw(!RT.HardResetPending);
            Audio.SetMasterVolume(Muted ? 0f : volume);
            Interrupts.ResyncVBlank();
            _paused = false;
        }

        RunGameActions(c, mem);
    }

    private void RunGameActions(CpuContext c, PSMemory mem)
    {
        while (_gameActions.TryDequeue(out var a))
            try
            {
                a(c, mem);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[Fermata] {ex}");
                Notice($"Error: {ex.Message}|صار خطأ");
            }
    }

    private void OnPadRead(PadReadEvent e)
    {
        if (e.Port != 0) return;
        if (_maskAll || _rewindHeld)
        {
            e.Buttons = 0xFFFF; // nothing pressed
            return;
        }

        var b = e.Buttons;
        if (_selectHeldForGame) b |= PsxSelect | PsxStart | PsxL1 | PsxR1 | PsxL2 | PsxR2;
        if (_injectSelectFrames > 0) b &= unchecked((ushort)~PsxSelect);
        e.Buttons = b;
    }

    internal static bool InGameplay(IMemory m)
    {
        // play step 3 = normal play (Stage.GameStepAddr); engine step 3 = moving to another room
        return m.ReadU8(GameStateAddr) == 2 && m.ReadU32(PlayStepAddr) == 3 && m.ReadU8(EngineStepAddr) != 3 &&
               m.ReadU8(LoadingAddr) != 0x88;
    }

    internal static bool InGameplayNow() => RT.Mem is { } m && InGameplay(m);

    // ---------------------------------------------------------------- save / load (queued to the game thread)

    internal void Save(int slot)
    {
        if (!InGameplayNow())
        {
            Notice("Save during normal play (not in a loading screen)|احفظ وأنت تلعب (مو في شاشة تحميل)");
            return;
        }

        var picture = Screenshot.Next();
        _gameActions.Enqueue((c, mem) =>
            WriteState(PathFor(slot), Snapshot.Capture(c, mem, mem.ReadU8(StageIdAddr)), picture,
                $"Saved to slot {slot + 1}|انحفظت في الخانة {slot + 1}"));
    }

    private void WriteState(string path, Snapshot snap, Task<Screenshot.Picture?> picture, string done)
    {
        Task.Run(() =>
        {
            try
            {
                Slots.Write(path, snap, picture);
                if (done != "") Notice(done);
            }
            catch (Exception ex)
            {
                Notice($"Couldn't save: {ex.Message}|ما قدرت أحفظ");
            }
        });
    }

    internal void Load(int slot) => LoadFile(PathFor(slot), $"slot {slot + 1}", $"الخانة {slot + 1}");

    private void LoadFile(string path, string en, string ar)
    {
        if (!Slots.Has(path))
        {
            Notice($"No save in {en}|{ar} ما فيها حفظ");
            return;
        }

        Task.Run(() =>
        {
            Snapshot snap;
            try
            {
                snap = Snapshot.Read(path);
            }
            catch (Exception ex)
            {
                Notice($"Couldn't read {en}: {ex.Message}|ما قدرت أقرأ {ar}");
                return;
            }

            // made by another recomp build: it may not fit this one, so ask first
            if (snap.Build != "" && Recomp.Build != "" && snap.Build != Recomp.Build)
            {
                var now = Environment.TickCount64;
                if (_otherBuildPath != path || now >= _otherBuildUntil)
                {
                    _otherBuildPath = path;
                    _otherBuildUntil = now + 8000;
                    var from = Recomp.Short(snap.Build);
                    Notice($"Saved in another recomp version ({from}) and may break. Load again to go ahead|محفوظة في إصدار ثاني من الريكومب ({from}) وممكن تخرب. حمّل مرة ثانية إذا تبي تكمل", 7000);
                    return;
                }

                _otherBuildPath = "";
            }

            ApplyState(snap, $"Loaded {en}|تحمّلت {ar}");
        });
    }

    /// <summary>Goes to a state as soon as the game is where it can be applied, and keeps where you were for Undo Load.</summary>
    private void ApplyState(Snapshot snap, string done)
    {
        var tries = 0;
        void Attempt(CpuContext c, PSMemory mem)
        {
            if (!snap.Matches(c))
            {
                // the game is in another VSync call (a loading screen...): wait a little for normal play
                if (++tries < 180) _gameActions.Enqueue(Attempt);
                else Notice("Load during normal play|حمّل وأنت تلعب");
                return;
            }

            var before = InGameplay(mem) ? Snapshot.Capture(c, mem, mem.ReadU8(StageIdAddr)) : null;
            snap.Apply(c, mem);
            if (before != null) _beforeLoad = before;
            RewindBuffer.Clear();
            _playedMs = 0;
            Notice(done);
        }

        _gameActions.Enqueue(Attempt);
    }

    // ================================================================ input (UI thread)

    private void OnController(ControllerEvent e)
    {
        if (e.Axis >= 0)
        {
            if (e.Axis == Pads.AxisTriggerLeft) SetTrigger(ref _l2Held, e.Value > 0.5f, false);
            else if (e.Axis == Pads.AxisTriggerRight) SetTrigger(ref _r2Held, e.Value > 0.5f, true);
            return;
        }

        var b = e.Button;
        if (b < 0 || b >= _held.Length) return;
        if (e.Pressed) ButtonDown(b);
        else ButtonUp(b);
    }

    private void ButtonDown(int b)
    {
        if (_held[b]) return;
        _held[b] = true;

        if (MenuOpen)
        {
            if (b is Pads.Touchpad or Pads.Misc1 || (b == Pads.Start && _held[Pads.Back]) || (b == Pads.Back && _held[Pads.Start]))
            {
                CloseMenu();
                return;
            }

            MenuButton(b);
            _repeatButton = b is Pads.Up or Pads.Down or Pads.Left or Pads.Right ? b : -1;
            _repeatAt = Environment.TickCount64 + 380;
            return;
        }

        switch (b)
        {
            case Pads.Touchpad:
            case Pads.Misc1:
                OpenMenu();
                return;
            case Pads.Back:
                _selectDownAt = Environment.TickCount64;
                _comboUsed = false;
                _selectHeldForGame = true;
                return;
            case Pads.LStick:
            case Pads.RStick:
                if (_held[Pads.LStick] && _held[Pads.RStick]) _stickOther = true;
                return;
        }

        if (!_held[Pads.Back]) return;

        // Select + ...
        _comboUsed = true;
        switch (b)
        {
            case Pads.RShoulder: Save(Slot); break;
            case Pads.LShoulder: Load(Slot); break;
            case Pads.Start:
                _startDownAt = Environment.TickCount64;
                _closeFired = false;
                break;
        }
    }

    private void ButtonUp(int b)
    {
        if (!_held[b]) return;
        _held[b] = false;
        if (b == _repeatButton) _repeatButton = -1;

        if (MenuOpen) return;

        switch (b)
        {
            case Pads.Start when _startDownAt >= 0:
            {
                var tap = Environment.TickCount64 - _startDownAt < TapMs;
                _startDownAt = -1;
                if (tap && !_closeFired) OpenMenu();
                break;
            }
            case Pads.Back:
            {
                _selectHeldForGame = false;
                var tap = Environment.TickCount64 - _selectDownAt < TapMs;
                if (_startDownAt >= 0 && _held[Pads.Start])
                {
                    // Select let go first in a Select + Start tap
                    if (tap && !_closeFired) OpenMenu();
                    _startDownAt = -1;
                }
                else if (!_comboUsed && tap)
                {
                    _injectSelectFrames = 3; // a plain Select press: hand it to the game (the map)
                }

                if (_rewindCombo || _turboCombo)
                {
                    _rewindCombo = _turboCombo = false;
                    UpdateRewind();
                    UpdateTurbo();
                }

                break;
            }
            case Pads.RStick:
            case Pads.LStick:
            {
                var other = b == Pads.RStick ? Pads.LStick : Pads.RStick;
                if (!_held[other])
                {
                    if (!_stickOther && _stickSave)
                    {
                        if (b == Pads.RStick) Save(Slot);
                        else Load(Slot);
                    }

                    _stickOther = false;
                }

                break;
            }
        }
    }

    private void SetTrigger(ref bool held, bool now, bool right)
    {
        if (held == now) return;
        held = now;
        if (MenuOpen) return;

        if (now && _held[Pads.Back])
        {
            _comboUsed = true;
            if (right) _turboCombo = true;
            else _rewindCombo = true;
        }
        else if (!now)
        {
            if (right) _turboCombo = false;
            else _rewindCombo = false;
        }

        UpdateRewind();
        UpdateTurbo();
    }

    private void UpdateRewind()
    {
        var on = !MenuOpen && (_rewindCombo || _rewindKey);
        if (on && !_rewindOn)
        {
            if (!_rewindHeld) Notice("Rewind is off (menu > Save Options)|الترجيع طافي (القائمة > خيارات الحفظ)");
            on = false;
        }

        if (on && !_rewindHeld) Notice("Rewinding...|جاري الترجيع...", 600);
        _rewindHeld = on;
    }

    private void UpdateTurbo()
    {
        Interrupts.Turbo = !MenuOpen && (_turboToggle || _turboCombo || _turboKey);
    }

    private void OnKey(KeyboardEvent e)
    {
        if (e.Repeat && e.Key is not (KeyUp or KeyDown or KeyLeft or KeyRight)) return;

        if (e.Key == KeyF3) { _rewindKey = e.Pressed; UpdateRewind(); return; }
        if (e.Key == KeyF4) { _turboKey = e.Pressed; UpdateTurbo(); return; }
        if (!e.Pressed) return;

        if (e.Key == KeyF2)
        {
            if (MenuOpen) CloseMenu();
            else OpenMenu();
            return;
        }

        if (e.Key == KeyF12)
        {
            Screenshot.Request();
            return;
        }

        if (MenuOpen)
        {
            switch (e.Key)
            {
                case KeyUp: MenuButton(Pads.Up); break;
                case KeyDown: MenuButton(Pads.Down); break;
                case KeyLeft: MenuButton(Pads.Left); break;
                case KeyRight: MenuButton(Pads.Right); break;
                case KeyEnter:
                case KeyPadEnter: MenuButton(Pads.A); break;
                case KeyEscape:
                case KeyBackspace: MenuButton(Pads.B); break;
            }

            return;
        }

        switch (e.Key)
        {
            case KeyF5: Save(Slot); break;
            case KeyF8: Load(Slot); break;
            case KeyF6: SetSlot((Slot + SlotCount - 1) % SlotCount); Notice($"Slot {Slot + 1}|الخانة {Slot + 1}", 1200); break;
            case KeyF7: SetSlot((Slot + 1) % SlotCount); Notice($"Slot {Slot + 1}|الخانة {Slot + 1}", 1200); break;
        }
    }

    /// <summary>Every UI frame: hold timers, D-pad repeat, letting the game have the pad back.</summary>
    internal void Tick()
    {
        var now = Environment.TickCount64;
        Pads.Refresh();

        if (!MenuOpen && _startDownAt >= 0 && _held[Pads.Back] && _held[Pads.Start] && !_closeFired &&
            now - _startDownAt >= CloseHoldMs)
        {
            _closeFired = true;
            Notice("Closing the game...|جاري إغلاق اللعبة...");
            HostWindow.RequestQuit();
        }

        if (MenuOpen && _repeatButton >= 0 && _held[_repeatButton] && now >= _repeatAt)
        {
            _repeatAt = now + 110;
            MenuButton(_repeatButton);
        }

        if (_waitRelease && !MenuOpen && !_held.Any(h => h) && !_l2Held && !_r2Held) _waitRelease = false;
        _maskAll = MenuOpen || _waitRelease;
    }

    // ================================================================ menu

    internal void OpenMenu()
    {
        if (MenuOpen || RT.Mem == null) return;
        Pads.Refresh(true);
        MenuOpen = true;
        _maskAll = true;
        _rewindCombo = _turboCombo = false;
        UpdateRewind();
        UpdateTurbo();
        _pauseRequested = true;
        ShowPage(Page.Main);
    }

    internal void CloseMenu()
    {
        if (!MenuOpen) return;
        MenuOpen = false;
        _waitRelease = true;
        _pauseRequested = false;
        UpdateTurbo();
        UpdateRewind();
    }

    /// <summary>Opens a page with the row <paramref name="selId"/> chosen (the first row when there is none).</summary>
    private void ShowPage(Page page, string selId = "")
    {
        CurrentPage = page;
        Rows = BuildRows(page);
        Sel = Math.Max(0, Rows.FindIndex(r => r.Id == selId));
        FirstRow = 0;
        Status = "";
        _armedId = "";
    }

    private void Refresh()
    {
        var id = Sel < Rows.Count ? Rows[Sel].Id : "";
        Rows = BuildRows(CurrentPage);
        var i = Rows.FindIndex(r => r.Id == id);
        Sel = i >= 0 ? i : Math.Min(Sel, Rows.Count - 1);
    }

    internal void SetStatus(string text, int ms = 1500)
    {
        Status = text;
        StatusUntil = Environment.TickCount64 + ms;
    }

    internal void Notice(string text, int ms = 2200)
    {
        NoticeText = text;
        NoticeUntil = Environment.TickCount64 + ms;
        Console.WriteLine($"[Fermata] {text.Split('|')[0]}");
        if (MenuOpen) SetStatus(text, ms);
    }

    private void SetSlot(int slot)
    {
        Slot = Math.Clamp(slot, 0, SlotCount - 1);
        Settings.Set(Prefix + "slot", Slot);
    }

    private static string OnOff(bool on) => on ? "On" : "Off";
    private static string OnOffAr(bool on) => on ? "شغّال" : "طافي";

    private List<Row> BuildRows(Page page)
    {
        var l = new List<Row>();
        void Add(string id, string en, string ar, bool on, string hint, string valEn = "", string valAr = "")
            => l.Add(new Row { Id = id, En = en, Ar = ar, On = on, Hint = hint, ValEn = valEn, ValAr = valAr });

        var playing = InGameplayNow();
        var inPlay = Cheats.InPlayNow();

        switch (page)
        {
            case Page.Main:
            {
                var slotFull = File.Exists(PathFor(Slot));
                Add("save", "Save State", "حفظ الحالة", playing,
                    playing ? $"Saves right where you are (slot {Slot + 1})|يحفظ مكانك بالضبط (الخانة {Slot + 1})"
                        : "Only while playing (not in a menu or loading screen)|بس وأنت تلعب (مو في قائمة أو شاشة تحميل)");
                Add("load", "Load State", "تحميل الحالة", slotFull,
                    slotFull ? $"Goes back to slot {Slot + 1} (saved {File.GetLastWriteTime(PathFor(Slot)):dd/MM HH:mm})|يرجعك للخانة {Slot + 1}"
                        : $"Slot {Slot + 1} is empty|الخانة {Slot + 1} فاضية");
                // the slot shows when it was saved, so you know before saving over it
                var slotVal = slotFull ? $"{Slot + 1} · {File.GetLastWriteTime(PathFor(Slot)):dd/MM HH:mm}" : (Slot + 1).ToString();
                Add("slot", "Slot", "الخانة", true,
                    slotFull ? "← → or ✕ to change the slot (the save it replaces is kept once)|← → أو ✕ لتغيير الخانة (الحفظ القديم ينحفظ منه نسخة وحدة)"
                        : $"Slot {Slot + 1} is empty, ← → or ✕ to change|الخانة {Slot + 1} فاضية، ← → أو ✕ للتغيير",
                    slotVal, slotVal);
                Add("states", "Save Options", "خيارات الحفظ", true,
                    "Undo a load or a save, auto save, rewind|تراجع عن تحميل أو حفظ، الحفظ التلقائي، الترجيع");
                Add("turbo", "Frame Unlock on/off", "فك الفريمات (تسريع)", true,
                    "Speeds the game up; choose again to stop|يسرّع اللعبة، واختاره مرة ثانية يوقف",
                    OnOff(_turboToggle), OnOffAr(_turboToggle));
                Add("shot", "Screenshot", "تصوير الشاشة", true,
                    "Saves the game picture (without this menu) to the screenshots folder, also F12|يحفظ صورة اللعبة (بدون القائمة) في مجلد screenshots، وكمان F12");
                Add("cheats", "Cheats", "الشيتات", true, "Invincible, fly, speed, gold...|لا يموت، طيران، سرعة، ذهب...");
                Add("qol", "Quality of Life", "تحسينات اللعب", true,
                    "The recomp's quality of life options|خيارات تحسين اللعب حقت الريكومب");
                Add("mute", "Mute on/off", "كتم الصوت", true, "", OnOff(Muted), OnOffAr(Muted));
                Add("restart", "Restart Game", "إعادة اللعبة", true,
                    "Starts the game from the beginning (unsaved progress is lost), ✕ twice|يبدأ اللعبة من أولها (اللي ما حفظته يروح)، ✕ مرتين");
                Add("close", "Close Game", "إغلاق اللعبة", true,
                    "Closes the game (unsaved progress is lost), ✕ twice|يقفل اللعبة (اللي ما حفظته يروح)، ✕ مرتين");
                break;
            }
            case Page.States:
            {
                var path = PathFor(Slot);
                var prev = Slots.PrevOf(path);
                Add("undoload", "Undo Load", "تراجع عن التحميل", _beforeLoad != null,
                    _beforeLoad != null ? "Back to where you were before the last load; again to return|يرجعك لمكانك قبل آخر تحميل، ومرة ثانية يرجّعك"
                        : "Nothing loaded yet|ما حمّلت شي للحين");
                Add("undosave", $"Undo Save (slot {Slot + 1})", $"تراجع عن الحفظ (الخانة {Slot + 1})", Slots.Has(prev),
                    Slots.Has(prev) ? $"Brings back the save from {Slots.When(prev)}; again to swap them back|يرجّع الحفظ القديم حق الخانة، ومرة ثانية يبدلهم"
                        : $"Slot {Slot + 1} has no older save|الخانة {Slot + 1} ما فيها حفظ أقدم");
                Add("auto", "Auto Save", "الحفظ التلقائي", true,
                    "Saves by itself while you play, to its own place|يحفظ لحاله وأنت تلعب، في مكان مستقل عن الخانات",
                    _autoMinutes == 0 ? "Off" : $"{_autoMinutes} min", _autoMinutes == 0 ? "طافي" : $"{_autoMinutes} دقيقة");
                var hasAuto = Slots.Has(Slots.AutoPath);
                Add("loadauto", "Load Auto Save", "تحميل الحفظ التلقائي", hasAuto,
                    hasAuto ? "Goes to the last auto save|يرجعك لآخر حفظ تلقائي" : "No auto save yet|ما فيه حفظ تلقائي للحين",
                    hasAuto ? Slots.When(Slots.AutoPath) : "", hasAuto ? Slots.When(Slots.AutoPath) : "");
                Add("rewindon", "Rewind", "الترجيع", true,
                    "Off frees memory (up to about 400 MB)|إذا طفيته يوفر ذاكرة (لين 400 ميجا تقريباً)", OnOff(_rewindOn), OnOffAr(_rewindOn));
                Add("sticksave", "R3 / L3 Save & Load", "حفظ وتحميل بـ R3 / L3", true,
                    "R3 saves, L3 loads. Off: only Select + R1 / L1|الزر R3 يحفظ و L3 يحمّل. إذا طفيته يبقى Select + R1 / L1",
                    OnOff(_stickSave), OnOffAr(_stickSave));
                break;
            }
            case Page.Cheats:
            {
                var why = "Only while playing|بس وأنت تلعب";
                if (Recomp.Invincible.Exists)
                    Add("invincible", "Invincible", "لا يموت", inPlay, inPlay ? "Enemies can't hurt you|الأعداء ما يضرونك" : why,
                    OnOff(Recomp.Invincible.Value), OnOffAr(Recomp.Invincible.Value));
                if (Recomp.InfiniteJump.Exists)
                    Add("fly", "Fly (infinite jump)", "طيران (قفز بلا حدود)", inPlay, inPlay ? "Jump again in the air as much as you like|تقفز في الهوا قد ما تبي" : why,
                    OnOff(Recomp.InfiniteJump.Value), OnOffAr(Recomp.InfiniteJump.Value));
                if (Recomp.NoClip.Exists)
                    Add("noclip", "No Clip (L2, then D-pad)", "اختراق الجدران (L2 ثم الأسهم)", inPlay,
                    inPlay ? "Press L2, then move through walls with the D-pad|اضغط L2 وبعدين امش خلال الجدران بالأسهم" : why,
                    OnOff(Recomp.NoClip.Value), OnOffAr(Recomp.NoClip.Value));
                var speed = SpeedIndex();
                if (Recomp.SpeedOverride.Exists && Recomp.SpeedMul.Exists)
                    Add("speed", "Speed", "السرعة", inPlay, inPlay ? "← → or ✕ to change|← → أو ✕ للتغيير" : why,
                    SpeedNames[speed], speed == 0 ? "طافي" : SpeedNames[speed]);
                var jump = JumpIndex();
                if (Recomp.JumpOverride.Exists && Recomp.JumpStrength.Exists)
                    Add("jump", "High Jump", "قفز عالي", inPlay, inPlay ? "← → or ✕ to change|← → أو ✕ للتغيير" : why,
                    JumpEn[jump], JumpAr[jump]);
                if (Recomp.HpMax.Exists && Recomp.Hp.Exists)
                    Add("heal", "Full Heal", "تعبئة الصحة", inPlay, inPlay ? "Fills HP, MP and hearts|يعبّي الصحة والمانا والقلوب" : why);
                if (Recomp.Gold.Exists)
                    Add("gold", "Gold +10,000", "ذهب +10,000", inPlay, inPlay ? "Adds 10,000 gold|يضيف 10,000 ذهب" : why);
                if (Recomp.Level.Exists)
                    Add("level", "Level Up", "رفع المستوى", inPlay, inPlay ? "One level up (up to 99)|يرفع مستوى واحد (لين 99)" : why);
                Add("allcheats", "All Cheats (mouse)", "كل الشيتات (بالماوس)", true,
                    "Opens the recomp's cheat windows: position, stats, items|يفتح نوافذ الشيتات حقت الريكومب: المكان، القدرات، الأغراض");
                break;
            }
            case Page.Qol:
            {
                foreach (var q in QolOptions.All)
                {
                    var on = q.Option.Value;
                    Add("qol:" + q.Key, q.English, q.Arabic, true, q.Hint + "|" + q.ArabicHint, OnOff(on), OnOffAr(on));
                }

                Add("allqol", "All Options (mouse)", "كل الخيارات (بالماوس)", true,
                    "Opens the recomp's quality of life window|يفتح نافذة تحسينات اللعب حقت الريكومب");
                break;
            }
        }

        return l;
    }

    private static readonly string[] SpeedNames = ["Off", "1.5x", "2x", "3x"];
    private static readonly float[] SpeedValues = [1f, 1.5f, 2f, 3f];
    private static readonly string[] JumpEn = ["Off", "High", "Very high"];
    private static readonly string[] JumpAr = ["طافي", "عالي", "عالي جداً"];
    private static readonly float[] JumpValues = [6f, 9f, 12f];

    private static int SpeedIndex()
    {
        if (!Recomp.SpeedOverride.Value) return 0;
        var i = Array.FindIndex(SpeedValues, v => Math.Abs(v - Recomp.SpeedMul.Value) < 0.01f);
        return i > 0 ? i : 1;
    }

    private static int JumpIndex()
    {
        if (!Recomp.JumpOverride.Value) return 0;
        var i = Array.FindIndex(JumpValues, v => Math.Abs(v - Recomp.JumpStrength.Value) < 0.01f);
        return i > 0 ? i : 1;
    }

    private void MenuButton(int b)
    {
        if (Rows.Count == 0) return;
        switch (b)
        {
            case Pads.Up:
                Sel = (Sel + Rows.Count - 1) % Rows.Count;
                Status = "";
                _armedId = "";
                return;
            case Pads.Down:
                Sel = (Sel + 1) % Rows.Count;
                Status = "";
                _armedId = "";
                return;
            case Pads.Left:
                Change(Rows[Sel], -1);
                return;
            case Pads.Right:
                Change(Rows[Sel], +1);
                return;
            case Pads.B:
                if (CurrentPage == Page.Main) CloseMenu();
                else ShowPage(Page.Main, CurrentPage switch { Page.States => "states", Page.Cheats => "cheats", _ => "qol" });
                return;
            case Pads.A:
                Activate(Rows[Sel]);
                return;
        }
    }

    /// <summary>← → on a row with a value.</summary>
    private void Change(Row row, int dir)
    {
        if (!row.On) return;
        switch (row.Id)
        {
            case "slot":
                SetSlot((Slot + dir + SlotCount) % SlotCount);
                break;
            case "speed":
            {
                var i = (SpeedIndex() + dir + SpeedValues.Length) % SpeedValues.Length;
                Recomp.SpeedOverride.Value = i > 0;
                Recomp.SpeedMul.Value = SpeedValues[i];
                break;
            }
            case "jump":
            {
                var i = (JumpIndex() + dir + JumpValues.Length) % JumpValues.Length;
                Recomp.JumpOverride.Value = i > 0;
                Recomp.JumpStrength.Value = JumpValues[i];
                break;
            }
            case "auto":
            {
                var i = Math.Max(0, Array.IndexOf(AutoChoices, _autoMinutes));
                _autoMinutes = AutoChoices[(i + dir + AutoChoices.Length) % AutoChoices.Length];
                Settings.Set(Prefix + "autoSaveMinutes", _autoMinutes);
                break;
            }
            default:
                return;
        }

        Refresh();
    }

    /// <summary>The save whose picture the selected row is about, "" for the other rows.</summary>
    internal (string Path, string En, string Ar) PreviewOf(string rowId) => rowId switch
    {
        "load" or "slot" => (PathFor(Slot), $"Slot {Slot + 1}", $"الخانة {Slot + 1}"),
        "undosave" => (Slots.PrevOf(PathFor(Slot)), "Older save", "الحفظ القديم"),
        "loadauto" => (Slots.AutoPath, "Auto save", "الحفظ التلقائي"),
        _ => ("", "", "")
    };

    /// <summary>True on the second ✕ on the same row within <see cref="ConfirmMs"/>; the first one only arms it.</summary>
    private bool Confirmed(string id)
    {
        var now = Environment.TickCount64;
        if (_armedId == id && now < _armedUntil)
        {
            _armedId = "";
            return true;
        }

        _armedId = id;
        _armedUntil = now + ConfirmMs;
        return false;
    }

    private void Activate(Row row)
    {
        if (!row.On)
        {
            SetStatus(row.Hint);
            return;
        }

        switch (row.Id)
        {
            // ---- main
            case "save":
                Save(Slot);
                CloseMenu();
                return;
            case "load":
                Load(Slot);
                CloseMenu();
                return;
            case "slot":
                Change(row, +1);
                return;
            case "shot":
                Screenshot.Request(); // the picture is the game only, so the menu can stay open
                return;
            case "turbo":
                _turboToggle = !_turboToggle;
                CloseMenu();
                Notice(_turboToggle ? "Frame unlock on|فك الفريمات شغّال" : "Frame unlock off|فك الفريمات طافي", 1500);
                return;
            case "states":
                ShowPage(Page.States);
                return;

            // ---- save options
            case "undoload":
                if (_beforeLoad is { } back) ApplyState(back, "Back to before the load|رجعت لمكانك قبل التحميل");
                CloseMenu();
                return;
            case "undosave":
                try
                {
                    Slots.SwapWithPrevious(PathFor(Slot));
                    SetStatus($"Slot {Slot + 1} is now the save from {Slots.When(PathFor(Slot))}|الخانة {Slot + 1} رجع لها الحفظ الثاني", 2500);
                }
                catch (Exception ex)
                {
                    SetStatus($"Couldn't: {ex.Message}|ما قدرت", 2500);
                }

                break;
            case "auto":
                Change(row, +1);
                return;
            case "loadauto":
                LoadFile(Slots.AutoPath, "the auto save", "الحفظ التلقائي");
                CloseMenu();
                return;
            case "rewindon":
                _rewindOn = !_rewindOn;
                Settings.Set(Prefix + "rewind", _rewindOn);
                break;
            case "sticksave":
                _stickSave = !_stickSave;
                Settings.Set(Prefix + "stickSave", _stickSave);
                break;

            case "cheats":
                ShowPage(Page.Cheats);
                return;
            case "qol":
                ShowPage(Page.Qol);
                return;
            case "mute":
                SetMute(!Muted);
                Refresh();
                return;
            case "restart" or "close" when !Confirmed(row.Id):
                SetStatus(row.Id == "restart"
                    ? "Press ✕ again to restart the game|اضغط ✕ مرة ثانية عشان تعيد اللعبة"
                    : "Press ✕ again to close the game|اضغط ✕ مرة ثانية عشان تقفل اللعبة", ConfirmMs);
                return;
            case "restart":
                RewindBuffer.Clear();
                CloseMenu();
                RT.HardReset();
                return;
            case "close":
                CloseMenu();
                HostWindow.RequestQuit();
                return;

            // ---- cheats
            case "invincible":
                Recomp.Invincible.Value = !Recomp.Invincible.Value;
                break;
            case "fly":
                Recomp.InfiniteJump.Value = !Recomp.InfiniteJump.Value;
                break;
            case "noclip":
                Recomp.NoClip.Value = !Recomp.NoClip.Value;
                break;
            case "speed":
            case "jump":
                Change(row, +1);
                return;
            case "heal":
                Recomp.Hp.Value = Recomp.HpMax.Value;
                if (Recomp.MpMax.Exists) Recomp.Mp.Value = Recomp.MpMax.Value;
                if (Recomp.HeartsMax.Exists) Recomp.Hearts.Value = Recomp.HeartsMax.Value;
                SetStatus("Healed|تعبّت الصحة");
                return;
            case "gold":
                Recomp.Gold.Value = Math.Min(999999, Recomp.Gold.Value + 10000);
                SetStatus($"Gold: {Recomp.Gold.Value}|الذهب: {Recomp.Gold.Value}");
                return;
            case "level":
                Recomp.Level.Value = Math.Min(99, Recomp.Level.Value + 1);
                SetStatus($"Level {Recomp.Level.Value}|المستوى {Recomp.Level.Value}");
                return;
            case "allcheats":
                OpenRecompPanels("panel.cheats.movement", "panel.cheats.stats", "panel.cheats.inventory");
                return;
            case "allqol":
                OpenRecompPanels("panel.qol");
                return;

            default:
                if (row.Id.StartsWith("qol:"))
                {
                    var q = QolOptions.All.FirstOrDefault(o => "qol:" + o.Key == row.Id);
                    if (q != null) q.Option.Value = !q.Option.Value;
                    break;
                }

                return;
        }

        Refresh();
    }

    private void OpenRecompPanels(params string[] titleKeys)
    {
        foreach (var p in PanelManager.Panels)
            if (titleKeys.Contains(p.TitleKey))
                p.IsOpen = true;
        CloseMenu();
        Notice("Use the mouse in the window that opened|استخدم الماوس في النافذة اللي انفتحت", 3500);
    }

    private void SetMute(bool on)
    {
        if (on && !Muted) _volumeBeforeMute = CurrentVolume();
        Muted = on;
        if (!_paused) Audio.SetMasterVolume(on ? 0f : _volumeBeforeMute);
    }

    private static readonly FieldInfo? VolumeField =
        typeof(Audio).GetField("_masterVolume", BindingFlags.NonPublic | BindingFlags.Static);

    private float CurrentVolume()
    {
        if (Muted) return _volumeBeforeMute;
        return VolumeField?.GetValue(null) is float v && v > 0f ? v : 1f;
    }
}

/// <summary>Thin helpers over the recomp's cheat code.</summary>
internal static class Cheats
{
    public static bool InPlayNow()
    {
        return RT.Mem is { } m && m.ReadU32(FermataMod.GameStateAddr) == 2;
    }
}

/// <summary>The recomp's quality of life options, with Arabic names.</summary>
internal sealed class QolOptions
{
    public Option<bool> Option = null!;
    public string Key = "", English = "", Arabic = "", Hint = "", ArabicHint = "";

    private static List<QolOptions>? _all;

    /// <summary>The ones this recomp version has.</summary>
    public static List<QolOptions> All => _all ??= Build();

    private static List<QolOptions> Build()
    {
        (string field, string key, string en, string ar, string arHint)[] list =
        [
            ("ColorBlind", "qol.color_blind", "Color blind mode", "وضع عمى الألوان", "ألوان أوضح لعمى الألوان"),
            ("RemoveFlashing", "qol.remove_flashing", "Remove flashing", "إزالة الوميض", "يشيل الومضات القوية"),
            ("BugFixes", "qol.bug_fixes", "Bug fixes", "إصلاح الأخطاء", "يصلح أخطاء اللعبة الأصلية"),
            ("ClearFile", "qol.clear_file", "Clear file", "ملف التختيم", "كأنك ختمت اللعبة"),
            ("AntiFreeze", "qol.anti_freeze", "Anti freeze", "منع التجمد", "يمنع تعليقات معروفة"),
            ("InfiniteWingSmash", "qol.infinite_wing_smash", "Infinite Wing Smash", "Wing Smash بلا حدود", "ضربة الخفاش ما توقف"),
            ("UseEasySpellInput", "qol.easy_spell_input", "Easy spell input", "السحر بسهولة", "أوامر السحر أسهل"),
            ("IncreaseInvincibilityFrames", "qol.invincibility_frames", "More invincibility frames", "حماية أطول بعد الضربة", "وقت أطول ما ينضرب فيه بعد الضربة"),
            ("SkipPrologue", "qol.skip_prologue", "Skip prologue", "تخطي المقدمة", "يبدأ بعد مقدمة ريختر"),
            ("RestoreFairySong", "qol.fairy_song", "Restore fairy song", "إرجاع أغنية الجنية", "يرجع أغنية الجنية الأصلية"),
            ("EasterEggs", "qol.easter_eggs", "Easter eggs", "المفاجآت المخفية", "مفاجآت الريكومب، مثل الأكواد السرية في شاشة الحفظ"),
        ];

        var result = new List<QolOptions>();
        foreach (var (field, key, en, ar, arHint) in list)
        {
            var option = new Recomp.Member<Option<bool>>("Recompiled.QualityOfLifeOptions", field);
            if (!option.Exists) continue;
            var title = Localization.T(key);
            var hint = Localization.T(key + ".hint");
            result.Add(new QolOptions
            {
                Option = option.Value,
                Key = key,
                English = string.IsNullOrWhiteSpace(title) || title == key ? en : title,
                Arabic = ar,
                Hint = string.IsNullOrWhiteSpace(hint) || hint == key + ".hint" ? en : hint.Replace('|', '/'),
                ArabicHint = arHint
            });
        }

        return result;
    }
}
