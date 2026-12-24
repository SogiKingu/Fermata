using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using Hexa.NET.ImGui;
using RecompOne.Runtime.Hle;
using RecompOne.Runtime.Host;
using RecompOne.UI;
using Silk.NET.OpenGL;

namespace Fermata;

/// <summary>
/// Draws Fermata over the game in the recomp's own theme, laid out like Oasis Play's in-game menu: the controller
/// shortcuts at the left (Kenney button pictures of the pad in use), the title bar, rows with English at the left and
/// Arabic at the right (or English only), a value badge in the middle, the hint of the selected row and the footer.
/// Sizes follow the recomp's interface scale.
/// </summary>
internal sealed unsafe class MenuView : IFloatingPanel
{
    private readonly FermataMod _mod;

    public MenuView(FermataMod mod) => _mod = mod;

    public string Name => "Fermata";
    public string TitleKey => "Fermata";
    public bool IsOpen { get; set; } = true;

    private int _pageRows = 13;


    private static bool _fontTried;

    private static string ModDir => Path.GetFullPath(Path.Combine("mods", "fermata"));

    // symbols drawn as controller buttons inside text
    private const char Cross = '✕', Circle = '○', Square = '□', Triangle = '△';
    private const char ArrowLeft = '←', ArrowRight = '→', ArrowUp = '↑', ArrowDown = '↓';

    private static string? IconOf(char glyph) => glyph switch
    {
        Cross => "cross",
        Circle => "circle",
        Square => "square",
        Triangle => "triangle",
        ArrowLeft => "left",
        ArrowRight => "right",
        ArrowUp => "up",
        ArrowDown => "down",
        _ => null
    };

    private static uint Col(int r, int g, int b, int a = 255) => (uint)((a << 24) | (b << 16) | (g << 8) | r);

    public void Draw()
    {
        if (!IsOpen) IsOpen = true;
        try
        {
            _mod.Tick();
            Screenshot.TakeIfRequested(_mod);
            ReadTheme();
            LoadFonts();
            if (_mod.MenuOpen) DrawMenu();
            DrawNotice();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[Fermata] draw: {ex}");
        }
    }

    // ---------------------------------------------------------------- fonts and button pictures

    private static string WinFont(string name) =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Fonts), name);

    // English is drawn in the recomp's own font. Its font has no Arabic letters, so Arabic lines use a font that
    // comes with the system (Windows: Segoe UI, else Tahoma / Arial; Linux: Noto Sans Arabic or DejaVu Sans).
    private static readonly string[] ArabicFonts =
    [
        WinFont("segoeui.ttf"), WinFont("tahoma.ttf"), WinFont("arial.ttf"),
        "/usr/share/fonts/truetype/noto/NotoSansArabic-Regular.ttf", "/usr/share/fonts/noto/NotoSansArabic-Regular.ttf",
        "/usr/share/fonts/google-noto/NotoSansArabic-Regular.ttf", "/usr/share/fonts/truetype/dejavu/DejaVuSans.ttf",
        "/usr/share/fonts/TTF/DejaVuSans.ttf", "/usr/share/fonts/dejavu/DejaVuSans.ttf"
    ];

    private static ImFontPtr _arabic;

    /// <summary>False when the system has no Arabic font: the menu is then shown in English only.</summary>
    internal static bool HasArabicFont => _arabic.Handle != null;

    private static void LoadFonts()
    {
        if (_fontTried) return;
        _fontTried = true;
        try
        {
            foreach (var path in ArabicFonts)
            {
                if (string.IsNullOrEmpty(path) || !File.Exists(path)) continue;
                _arabic = ImGui.GetIO().Fonts.AddFontFromFileTTF(path, 32f);
                if (_arabic.Handle != null) break;
            }

            if (_arabic.Handle == null) Console.Error.WriteLine("[Fermata] no Arabic font on this system: English only");
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[Fermata] font: {ex.Message}");
        }
    }

    /// <summary>The recomp's own interface font.</summary>
    private static ImFontPtr Font(bool bold) => ImGui.GetFont();

    /// <summary>The font a line is drawn in: the Arabic font for a line with Arabic in it, else the recomp's font.</summary>
    private static ImFontPtr Pick(ImFontPtr font, string text) =>
        _arabic.Handle != null && Arabic.HasArabic(text) ? _arabic : font;

    private static readonly Dictionary<string, uint> Icons = new();

    /// <summary>A Kenney Input Prompts picture of the pad in use (icons/ps4, ps5 or xbox), or a keyboard key ("keys/f2"); 0 when there is none.</summary>
    private static uint Icon(string name)
    {
        var key = name.Contains('/') ? name : Pads.PromptSet + "/" + name;
        if (Icons.TryGetValue(key, out var tex)) return tex;
        tex = 0;
        try
        {
            var path = Path.Combine(ModDir, "icons", key + ".png");
            if (File.Exists(path))
            {
                if (Recomp.LoadPicture(path) is { } img) tex = HostWindow.UploadTexture(img.Pixels, img.Width, img.Height);
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[Fermata] icon {key}: {ex.Message}");
        }

        Icons[key] = tex;
        return tex;
    }

    private sealed record SlotPicture(long Stamp, uint Tex, int Width, int Height);

    private static readonly Dictionary<string, SlotPicture> SlotPictures = new();

    /// <summary>The picture of a save, loaded again when the file changes; null when it has none (saved before 0.3).</summary>
    private static SlotPicture? PictureOfSave(string path)
    {
        var file = Slots.PictureOf(path);
        var stamp = File.Exists(file) ? File.GetLastWriteTimeUtc(file).Ticks : 0;
        if (SlotPictures.TryGetValue(file, out var p) && p.Stamp == stamp) return p.Tex != 0 ? p : null;

        var gl = GpuGlAccess.Gl;
        if (p is { Tex: not 0 }) gl?.DeleteTexture(p.Tex);
        p = new SlotPicture(stamp, 0, 0, 0);
        try
        {
            if (stamp != 0 && Recomp.LoadPicture(file) is { } img)
            {
                var tex = HostWindow.UploadTexture(img.Pixels, img.Width, img.Height);
                if (tex != 0 && gl != null)
                {
                    gl.BindTexture(TextureTarget.Texture2D, tex);
                    gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)GLEnum.Linear);
                    gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)GLEnum.Linear);
                }

                p = new SlotPicture(stamp, tex, img.Width, img.Height);
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[Fermata] slot picture: {ex.Message}");
        }

        SlotPictures[file] = p;
        return p.Tex != 0 ? p : null;
    }

    private static void Image(ImDrawListPtr dl, uint tex, Vector2 min, Vector2 max, uint tint)
    {
        dl.AddImage(ImGuiUtils.Tex((nint)tex), min, max, Vector2.Zero, Vector2.One, tint);
    }

    // ---------------------------------------------------------------- text

    private readonly record struct Part(string Text, char Glyph);

    private static List<Part> Split(string s)
    {
        var parts = new List<Part>();
        var start = 0;
        for (var i = 0; i < s.Length; i++)
        {
            if (IconOf(s[i]) == null) continue;
            if (i > start) parts.Add(new Part(s.Substring(start, i - start), '\0'));
            parts.Add(new Part("", s[i]));
            start = i + 1;
        }

        if (start < s.Length) parts.Add(new Part(s.Substring(start), '\0'));
        return parts;
    }

    /// <summary>With no controller connected, ✕ ○ and the arrows inside text are shown as keyboard keys.</summary>
    private static string? KeyOf(char glyph) => !Pads.Keyboard
        ? null
        : glyph switch
        {
            Cross => "Enter",
            Circle => "Esc",
            ArrowLeft => "←",
            ArrowRight => "→",
            ArrowUp => "↑",
            ArrowDown => "↓",
            _ => null
        };

    private static float KeyCapW(float size, string key)
    {
        var tw = ImGui.CalcTextSizeA(Font(true), size * 0.62f, float.MaxValue, 0f, key).X;
        return Math.Max(size * 1.05f, tw + size * 0.55f);
    }

    /// <summary>The Kenney picture of that keyboard key (icons/keys), 0 when there is none.</summary>
    private static uint KeyPicture(char glyph) => glyph switch
    {
        Cross => Icon("keys/enter"),
        Circle => Icon("keys/escape"),
        ArrowLeft => Icon("keys/left"),
        ArrowRight => Icon("keys/right"),
        ArrowUp => Icon("keys/up"),
        ArrowDown => Icon("keys/down"),
        _ => 0
    };

    private static float GlyphW(float size, char glyph)
    {
        var key = KeyOf(glyph);
        return key == null || KeyPicture(glyph) != 0 ? size * 1.3f : KeyCapW(size, key) + size * 0.3f;
    }

    private static float Measure(ImFontPtr font, float size, string visual)
    {
        font = Pick(font, visual);
        float w = 0;
        foreach (var part in Split(visual))
            w += part.Glyph != '\0' ? GlyphW(size, part.Glyph) : ImGui.CalcTextSizeA(font, size, float.MaxValue, 0f, part.Text).X;
        return w;
    }

    private static float LineHeight(ImFontPtr font, float size) => ImGui.CalcTextSizeA(font, size, float.MaxValue, 0f, "Ag").Y;

    /// <summary>One line of text (English or Arabic) with ✕ ○ □ △ ← → drawn as this controller's buttons.</summary>
    private static void Text(ImDrawListPtr dl, ImFontPtr font, float size, Vector2 pos, uint col, string text,
        bool rightAlign = false, float boxWidth = 0f)
    {
        var visual = Arabic.Visual(text);
        font = Pick(font, visual);
        var lineH = LineHeight(font, size);
        var x = rightAlign ? pos.X + boxWidth - Measure(font, size, visual) : pos.X;
        var y = pos.Y;
        foreach (var part in Split(visual))
        {
            if (part.Glyph != '\0')
            {
                var gw = GlyphW(size, part.Glyph);
                var c = new Vector2(x + gw / 2f, y + lineH / 2f);
                Glyph(dl, c, size, part.Glyph, col);
                x += gw;
                continue;
            }

            dl.AddText(font, size, new Vector2(x, y), col, part.Text);
            x += ImGui.CalcTextSizeA(font, size, float.MaxValue, 0f, part.Text).X;
        }
    }

    private static void TextIn(ImDrawListPtr dl, ImFontPtr font, float size, Vector2 min, Vector2 max, uint col, string text, bool right)
    {
        var h = LineHeight(Pick(font, text), size);
        Text(dl, font, size, new Vector2(min.X, min.Y + (max.Y - min.Y - h) / 2f), col, text, right, max.X - min.X);
    }

    private static void TextCentered(ImDrawListPtr dl, ImFontPtr font, float size, Vector2 min, Vector2 max, uint col, string text)
    {
        var w = Measure(font, size, Arabic.Visual(text));
        var h = LineHeight(Pick(font, text), size);
        Text(dl, font, size, new Vector2(min.X + (max.X - min.X - w) / 2f, min.Y + (max.Y - min.Y - h) / 2f), col, text);
    }

    // ---------------------------------------------------------------- colours: the recomp's own theme

    private static uint U(Vector4 v) => ImGui.ColorConvertFloat4ToU32(v);
    private static Vector4 StyleCol(ImGuiCol c) => ImGui.GetStyle().Colors[(int)c];
    private static uint Alpha(uint col, float k) => (col & 0x00FFFFFFu) | ((uint)(((col >> 24) & 0xFF) * Math.Clamp(k, 0f, 1f)) << 24);

    private struct Look
    {
        public uint Backdrop, Panel, Card, Raised, Border, Accent, AccentSoft, AccentText, OnAccent, TitleBar, TitleText, Text, Muted, Scrim;
    }

    private static Look L;

    /// <summary>The colours of the theme chosen in the recomp's settings, read every frame so a change shows at once.</summary>
    private static void ReadTheme()
    {
        var accent = Theme.Accent;
        var surface = StyleCol(ImGuiCol.FrameBg);
        var light = accent.X * 0.3f + accent.Y * 0.59f + accent.Z * 0.11f > 0.6f;
        L = new Look
        {
            Backdrop = U(Theme.Background with { W = 0.96f }),
            Panel = U(surface with { W = 0.94f }),
            Card = U(surface with { W = 0.55f }),
            Raised = U(StyleCol(ImGuiCol.FrameBgActive)),
            Border = U(StyleCol(ImGuiCol.Border) with { W = 0.6f }),
            Accent = U(accent),
            AccentSoft = U(accent with { W = 0.42f }),
            AccentText = U(Theme.AccentText),
            OnAccent = light ? 0xFF000000u : 0xFFFFFFFFu,
            TitleBar = U(Theme.TitleBar),
            TitleText = U(Theme.TitleBarText),
            Text = ImGui.GetColorU32(ImGuiCol.Text),
            Muted = ImGui.GetColorU32(ImGuiCol.TextDisabled),
            Scrim = U(new Vector4(0f, 0f, 0f, 0.55f))
        };
    }

    // ---------------------------------------------------------------- controller buttons

    /// <summary>A button inside text: a keyboard key with no controller, else the Kenney picture tinted in the text colour, or a drawn stand-in.</summary>
    private static void Glyph(ImDrawListPtr dl, Vector2 c, float size, char glyph, uint col)
    {
        var key = KeyOf(glyph);
        var keyPic = key != null ? KeyPicture(glyph) : 0;
        if (keyPic != 0)
        {
            var half = new Vector2(size * 0.65f, size * 0.65f);
            Image(dl, keyPic, c - half, c + half, col);
            return;
        }

        if (key != null)
        {
            var kw = KeyCapW(size, key);
            var kh = size * 1.0f;
            var min = c - new Vector2(kw / 2f, kh / 2f);
            dl.AddRect(min, min + new Vector2(kw, kh), col, kh * 0.22f, 0, Math.Max(1.5f, size * 0.07f));
            var kf = Font(true);
            var ksz = ImGui.CalcTextSizeA(kf, size * 0.62f, float.MaxValue, 0f, key);
            dl.AddText(kf, size * 0.62f, c - ksz / 2f, col, key);
            return;
        }

        var box = size * 1.3f;
        var name = IconOf(glyph);
        var tex = name != null ? Icon(name) : 0;
        if (tex != 0)
        {
            var half = new Vector2(box / 2f, box / 2f);
            Image(dl, tex, c - half, c + half, col);
            return;
        }

        var r = box * 0.4f;
        var t = Math.Max(1.5f, r * 0.16f);
        var k = r * 0.48f;
        dl.AddCircle(c, r, col, 0, t);
        switch (glyph)
        {
            case Cross:
                dl.AddLine(c + new Vector2(-k, -k), c + new Vector2(k, k), col, t);
                dl.AddLine(c + new Vector2(-k, k), c + new Vector2(k, -k), col, t);
                break;
            case Circle:
                dl.AddCircle(c, k, col, 0, t);
                break;
            case Square:
                dl.AddRect(c - new Vector2(k, k), c + new Vector2(k, k), col, 0f, 0, t);
                break;
            case Triangle:
                dl.AddTriangle(c + new Vector2(0, -k), c + new Vector2(k, k * 0.8f), c + new Vector2(-k, k * 0.8f), col, t);
                break;
            default:
                var f = Font(true);
                var label = glyph.ToString();
                var sz = ImGui.CalcTextSizeA(f, r * 1.2f, float.MaxValue, 0f, label);
                dl.AddText(f, r * 1.2f, c - sz / 2f, col, label);
                break;
        }
    }

    private static string? PictureOf(string button) => button switch
    {
        "select" => "select",
        "start" => "options",
        "touchpad" => "touchpad",
        "share" => "share",
        "l1" => "l1",
        "r1" => "r1",
        "r2" => "r2",
        "l2" => "l2",
        ['F', >= '2' and <= '8'] => "keys/f" + button[1],
        _ => null
    };

    /// <summary>A shoulder / Select / Start / touchpad button: its picture, or a key cap with its name when there is no picture.</summary>
    private static float Button(ImDrawListPtr dl, Vector2 pos, float h, string button, uint col, bool draw = true)
    {
        var pic = PictureOf(button);
        var tex = pic != null ? Icon(pic) : 0;
        if (tex != 0)
        {
            if (draw) Image(dl, tex, pos, pos + new Vector2(h, h), col);
            return h;
        }

        var f = Font(true);
        var cap = h * 0.72f;
        var size = cap * 0.55f;
        var label = Pads.Label(button);
        var tw = ImGui.CalcTextSizeA(f, size, float.MaxValue, 0f, label).X;
        var w = Math.Max(cap * 1.25f, tw + cap * 0.6f);
        if (!draw) return w;
        var top = pos + new Vector2(0, (h - cap) / 2f);
        dl.AddRect(top, top + new Vector2(w, cap), col, cap * 0.25f, 0, Math.Max(1.5f, cap * 0.07f));
        var th = LineHeight(f, size);
        dl.AddText(f, size, top + new Vector2((w - tw) / 2f, (cap - th) / 2f), col, label);
        return w;
    }

    private static void Combo(ImDrawListPtr dl, Vector2 boxMin, Vector2 boxMax, string[] buttons, float s, uint col, string sep)
    {
        var h = (boxMax.Y - boxMin.Y) * 0.92f;
        var plus = 20f * s;
        float total = 0;
        foreach (var b in buttons) total += Button(dl, default, h, b, col, false);
        total += (buttons.Length - 1) * plus;
        var x = boxMin.X + (boxMax.X - boxMin.X - total) / 2f;
        var y = boxMin.Y + (boxMax.Y - boxMin.Y - h) / 2f;
        var f = Font(true);
        for (var i = 0; i < buttons.Length; i++)
        {
            x += Button(dl, new Vector2(x, y), h, buttons[i], col);
            if (i < buttons.Length - 1)
            {
                var pw = ImGui.CalcTextSizeA(f, h * 0.45f, float.MaxValue, 0f, sep);
                dl.AddText(f, h * 0.45f, new Vector2(x + (plus - pw.X) / 2f, y + (h - pw.Y) / 2f), col, sep);
                x += plus;
            }
        }
    }

    // ---------------------------------------------------------------- the menu

    private static (string[] Buttons, string En, string Ar, string Sep)[] Shortcuts()
    {
        // no controller connected: the keyboard keys
        if (Pads.Keyboard)
            return
            [
                (["F2"], "Menu", "القائمة", "+"),
                (["F5"], "Save", "حفظ الحالة", "+"),
                (["F8"], "Load", "تحميل الحالة", "+"),
                (["F6", "F7"], "Slot", "الخانة", "/"),
                (["F4"], "Unlock (hold)", "فك الفريمات (مطوّل)", "+"),
                (["F3"], "Rewind (hold)", "ترجيع (مطوّل)", "+"),
                (["F12"], "Screenshot", "تصوير الشاشة", "+"),
            ];

        var menu = Pads.Mode switch
        {
            "touch" => (new[] { "touchpad" }, "Menu", "القائمة", "+"),
            "share" => (new[] { "share" }, "Menu", "القائمة", "+"),
            _ => (new[] { "select", "start" }, "Menu (tap)", "القائمة (ضغطة)", "+")
        };
        return
        [
            menu,
            (["select", "start"], "Close (hold)", "إغلاق (مطوّل)", "+"),
            (["select", "r1"], "Save", "حفظ الحالة", "+"),
            (["select", "l1"], "Load", "تحميل الحالة", "+"),
            (["select", "r2"], "Unlock (hold)", "فك الفريمات", "+"),
            (["select", "l2"], "Rewind (hold)", "ترجيع (مطوّل)", "+"),
        ];
    }

    /// <summary>The size unit: the recomp's interface scale, made smaller only when the window is too small for the menu.</summary>
    private static float Unit(Vector2 vp, bool english, out int pageRows)
    {
        var s = Math.Clamp(Theme.Scale, 0.5f, 4f) * 1.1f;
        var width = english ? 260f + 600f : 300f + 720f;
        s = Math.Min(s, vp.X * 0.96f / width);
        s = Math.Min(s, vp.Y * 0.92f / (48f + 62f * (7 + 5.2f))); // room for at least 7 rows
        pageRows = Math.Clamp((int)((vp.Y * 0.92f - 48f * s) / (62f * s) - 5.2f), 7, 13);
        return s;
    }

    private void DrawMenu()
    {
        var vp = ImGui.GetMainViewport();
        var dl = ImGui.GetForegroundDrawList();
        var regular = Font(false);
        var bold = Font(true);
        var en = _mod.EnglishOnly || !HasArabicFont;

        var s = Unit(vp.Size, en, out _pageRows);
        var pad = 24f * s;
        var row = 62f * s;
        var head = row;
        var H = 2 * pad + row * (_pageRows + 5.2f);
        var W = (en ? 600f : 720f) * s;
        var sideW = (en ? 260f : 300f) * s;
        var total = sideW + W;
        var origin = vp.Pos + new Vector2((vp.Size.X - total) / 2f, (vp.Size.Y - H) / 2f);
        var round = 10f * s;

        // scrim over the game, the window in the theme's background, the title bar across the top
        dl.AddRectFilled(vp.Pos, vp.Pos + vp.Size, L.Scrim);
        dl.AddRectFilled(origin, origin + new Vector2(total, H), L.Backdrop, round);
        var barH = pad + head;
        dl.AddRectFilled(origin, origin + new Vector2(total, barH), L.TitleBar, round, ImDrawFlags.RoundCornersTop);
        dl.AddRect(origin, origin + new Vector2(total, H), L.Border, round, 0, Math.Max(1f, s));

        // ---- shortcuts at the left
        dl.AddRectFilled(origin + new Vector2(0, barH), origin + new Vector2(sideW, H), L.Panel, round, ImDrawFlags.RoundCornersBottomLeft);
        {
            var x = origin.X + pad * 0.6f;
            var w = sideW - pad * 1.2f;
            var tMin = new Vector2(x, origin.Y + pad * 0.5f);
            var tMax = new Vector2(x + w, origin.Y + barH);
            (string Path, string En, string Ar) preview = _mod.Sel < _mod.Rows.Count ? _mod.PreviewOf(_mod.Rows[_mod.Sel].Id) : ("", "", "");
            var showsSave = preview.Path != "";
            TextIn(dl, bold, 23 * s, tMin, tMax, L.TitleText, showsSave ? preview.En : "Shortcuts", false);
            if (!en) TextIn(dl, bold, 23 * s, tMin, tMax, L.TitleText, showsSave ? preview.Ar : "الاختصارات", true);
            if (showsSave) DrawSave(dl, preview.Path, new Vector2(x, origin.Y + barH + 16 * s), w, s, round, en);

            var list = showsSave ? [] : Shortcuts();
            var step = Math.Min(row * 2.15f, (H - barH - 16 * s - pad * 0.5f) / Math.Max(1, list.Length));
            var y = origin.Y + barH + 16 * s;
            foreach (var (buttons, textEn, textAr, sep) in list)
            {
                var boxMin = new Vector2(x, y);
                var boxMax = new Vector2(x + w, y + step * 0.42f);
                dl.AddRectFilled(boxMin, boxMax, L.Card, round);
                dl.AddRectFilled(boxMin, new Vector2(boxMin.X + 4 * s, boxMax.Y), L.Accent, round, ImDrawFlags.RoundCornersLeft);
                Combo(dl, boxMin, boxMax, buttons, s, L.Text, sep);
                var lineMin = new Vector2(x, boxMax.Y + step * 0.02f);
                var lineMax = new Vector2(x + w, y + step * 0.86f);
                if (en)
                {
                    TextCentered(dl, regular, 18 * s, lineMin, lineMax, L.Muted, textEn);
                }
                else
                {
                    TextIn(dl, regular, 18 * s, lineMin, lineMax, L.Muted, textEn, false);
                    TextIn(dl, regular, 18 * s, lineMin, lineMax, L.Muted, textAr, true);
                }

                y += step;
            }
        }

        // ---- the menu itself
        var mx = origin.X + sideW;
        var top = origin.Y;
        var (titleEn, titleAr) = _mod.CurrentPage switch
        {
            FermataMod.Page.States => ("Save Options", "خيارات الحفظ"),
            FermataMod.Page.Cheats => ("Cheats", "الشيتات"),
            FermataMod.Page.Qol => ("Quality of Life", "تحسينات اللعب"),
            _ => ("Fermata By SogiKingu", "القائمة")
        };
        var hMin = new Vector2(mx + pad, top + pad * 0.5f);
        var hMax = new Vector2(mx + W - pad, top + barH);
        TextIn(dl, bold, 30 * s, hMin, hMax, L.TitleText, titleEn, false);
        if (!en) TextIn(dl, bold, 30 * s, hMin, hMax, L.TitleText, titleAr, true);

        var rows = _mod.Rows;
        var page = _pageRows;
        if (_mod.Sel < _mod.FirstRow) _mod.FirstRow = _mod.Sel;
        if (_mod.Sel >= _mod.FirstRow + page) _mod.FirstRow = _mod.Sel - page + 1;
        _mod.FirstRow = Math.Max(0, Math.Min(_mod.FirstRow, Math.Max(0, rows.Count - page)));

        var yRow = top + barH + 12 * s;
        for (var i = _mod.FirstRow; i < rows.Count && i < _mod.FirstRow + page; i++)
        {
            var it = rows[i];
            var sel = i == _mod.Sel;
            var rMin = new Vector2(mx + pad / 2f, yRow);
            var rMax = new Vector2(mx + W - pad / 2f, yRow + row - 8 * s);
            var rw = rMax.X - rMin.X;
            if (sel)
            {
                dl.AddRectFilled(rMin, rMax, it.On ? L.Accent : L.Raised, round);
                dl.AddRect(rMin, rMax, it.On ? L.AccentText : L.Border, round, 0, Math.Max(1f, 1.5f * s));
            }

            var col = !it.On ? L.Muted : sel ? L.OnAccent : L.Text;

            var half = en ? rw - pad : rw / 2f - pad / 2f;
            if (it.ValEn != "")
            {
                var off = it.ValEn is "Off";
                var vt = en || it.ValEn == it.ValAr ? it.ValEn : it.ValEn + " | " + it.ValAr;
                // wider for a long value (the slot with its date)
                var badgeW = Math.Max((en ? 150f : 190f) * s, Measure(bold, 21 * s, Arabic.Visual(vt)) + 36f * s);
                var vx = en ? rMax.X - pad / 2f - badgeW : rMin.X + rw * 0.5f - badgeW / 2f;
                var vMin = new Vector2(vx, rMin.Y + (rMax.Y - rMin.Y) * 0.16f);
                var vMax = vMin + new Vector2(badgeW, (rMax.Y - rMin.Y) * 0.68f);
                uint fill, text;
                if (sel && it.On)
                {
                    fill = Alpha(L.Backdrop, 0.45f);
                    text = L.OnAccent;
                }
                else if (off)
                {
                    fill = L.Card;
                    text = L.Muted;
                }
                else
                {
                    fill = L.AccentSoft;
                    text = L.AccentText;
                }

                dl.AddRectFilled(vMin, vMax, fill, (vMax.Y - vMin.Y) * 0.5f);
                TextCentered(dl, bold, 21 * s, vMin, vMax, text, vt);
                half = en ? rw - badgeW - pad * 1.5f : rw * 0.5f - badgeW / 2f - 10 * s - pad / 2f;
            }

            TextIn(dl, regular, 25 * s, new Vector2(rMin.X + pad / 2f, rMin.Y), new Vector2(rMin.X + pad / 2f + half, rMax.Y), col, it.En, false);
            if (!en)
                TextIn(dl, regular, 25 * s, new Vector2(rMax.X - pad / 2f - half, rMin.Y), new Vector2(rMax.X - pad / 2f, rMax.Y), col, it.Ar, true);
            yRow += row;
        }

        // scroll marks
        var cx = mx + W / 2f;
        if (_mod.FirstRow > 0)
        {
            var y = top + barH + 2 * s;
            dl.AddTriangleFilled(new Vector2(cx, y), new Vector2(cx + 9 * s, y + 9 * s), new Vector2(cx - 9 * s, y + 9 * s), L.Muted);
        }

        if (_mod.FirstRow + page < rows.Count)
        {
            var y = yRow - 4 * s;
            dl.AddTriangleFilled(new Vector2(cx - 9 * s, y), new Vector2(cx + 9 * s, y), new Vector2(cx, y + 9 * s), L.Muted);
        }

        // hint of the selected row, or a status message
        var now = Environment.TickCount64;
        var status = _mod.Status != "" && now < _mod.StatusUntil ? _mod.Status : "";
        var msg = status != "" ? status : (_mod.Sel < rows.Count ? rows[_mod.Sel].Hint : "");
        if (msg != "")
        {
            var p = msg.Split('|');
            var bMin = new Vector2(mx + pad, top + H - pad - row * 3.25f);
            var bMax = bMin + new Vector2(W - 2 * pad, row * 2.35f);
            dl.AddRectFilled(bMin, bMax, L.Card, round);
            if (status != "") dl.AddRect(bMin, bMax, L.Accent, round, 0, Math.Max(1f, 1.5f * s));
            var c = status != "" ? L.Text : L.AccentText;
            var inMin = new Vector2(bMin.X + 12 * s, bMin.Y + 4 * s);
            var inMax = new Vector2(bMax.X - 12 * s, bMax.Y - 4 * s);
            var mid = (bMin.Y + bMax.Y) / 2f;
            if (en || p.Length < 2)
            {
                TextIn(dl, regular, 21 * s, inMin, inMax, c, p[0], false);
            }
            else
            {
                TextIn(dl, regular, 21 * s, inMin, new Vector2(inMax.X, mid), c, p[0], false);
                TextIn(dl, regular, 21 * s, new Vector2(inMin.X, mid), inMax, c, p[1], true);
            }
        }

        // footer
        var change = _mod.CurrentPage != FermataMod.Page.Main;
        var fMin = new Vector2(mx + pad, top + H - pad - row * 0.75f);
        var fMax = new Vector2(mx + W - pad, top + H - pad);
        TextIn(dl, regular, 20 * s, fMin, fMax, L.Muted, change ? "✕ Change      ○ Back" : "✕ Select      ○ Back", false);
        if (!en) TextIn(dl, regular, 20 * s, fMin, fMax, L.Muted, change ? "✕ تغيير     ○ رجوع" : "✕ اختيار     ○ رجوع", true);
    }

    /// <summary>In place of the shortcuts: the picture of the save the selected row is about, and when it was made.</summary>
    private static void DrawSave(ImDrawListPtr dl, string path, Vector2 pos, float w, float s, float round, bool en)
    {
        var has = Slots.Has(path);
        var pic = has ? PictureOfSave(path) : null;
        var h = pic != null ? w * pic.Height / pic.Width : w * 9f / 16f;
        var max = pos + new Vector2(w, h);
        dl.AddRectFilled(pos, max, L.Card, round);
        if (pic != null)
        {
            dl.AddImageRounded(ImGuiUtils.Tex((nint)pic.Tex), pos, max, Vector2.Zero, Vector2.One, 0xFFFFFFFFu, round);
        }
        else
        {
            var mid = (pos.Y + max.Y) / 2f;
            var (noEn, noAr) = has ? ("No picture", "ما فيه صورة") : ("Empty", "فاضية");
            TextCentered(dl, Font(false), 21 * s, pos, en ? max : new Vector2(max.X, mid), L.Muted, noEn);
            if (!en) TextCentered(dl, Font(false), 21 * s, new Vector2(pos.X, mid), max, L.Muted, noAr);
        }

        dl.AddRect(pos, max, L.Border, round, 0, Math.Max(1f, 1.5f * s));
        if (has)
            TextCentered(dl, Font(true), 21 * s, new Vector2(pos.X, max.Y + 8 * s), new Vector2(max.X, max.Y + 40 * s), L.Text, Slots.When(path));
    }

    /// <summary>A short notice at the top of the screen (saved, loaded, slot...).</summary>
    private void DrawNotice()
    {
        var now = Environment.TickCount64;
        if (_mod.NoticeText == "" || now >= _mod.NoticeUntil || _mod.MenuOpen) return;

        var vp = ImGui.GetMainViewport();
        var dl = ImGui.GetForegroundDrawList();
        var f = Font(false);
        var p = _mod.NoticeText.Split('|');
        var two = !_mod.EnglishOnly && HasArabicFont && p.Length > 1;

        var s = Unit(vp.Size, _mod.EnglishOnly, out _);
        var size = 24f * s;
        var h = (two ? 92f : 60f) * s;
        var w = Math.Max(Measure(f, size, Arabic.Visual(p[0])), two ? Measure(f, size, Arabic.Visual(p[1])) : 0) + 70 * s;
        w = Math.Max(w, 360f * s);
        var min = vp.Pos + new Vector2((vp.Size.X - w) / 2f, vp.Size.Y * 0.04f);
        var max = min + new Vector2(w, h);

        var fade = Math.Clamp((_mod.NoticeUntil - now) / 250f, 0f, 1f);
        var round = 10f * s;
        dl.AddRectFilled(min, max, Alpha(L.Backdrop, fade), round);
        dl.AddRectFilled(min, new Vector2(min.X + 5 * s, max.Y), Alpha(L.Accent, fade), round, ImDrawFlags.RoundCornersLeft);
        dl.AddRect(min, max, Alpha(L.Border, fade), round, 0, Math.Max(1f, s));

        var textCol = Alpha(L.Text, fade);
        if (two)
        {
            var mid = (min.Y + max.Y) / 2f;
            TextCentered(dl, f, size, new Vector2(min.X, min.Y + 4 * s), new Vector2(max.X, mid), textCol, p[0]);
            TextCentered(dl, f, size, new Vector2(min.X, mid), new Vector2(max.X, max.Y - 4 * s), Alpha(L.Muted, fade), p[1]);
        }
        else
        {
            TextCentered(dl, f, size, min, max, textCol, p[0]);
        }
    }
}
