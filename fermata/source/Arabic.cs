using System;
using System.Collections.Generic;
using System.Text;

namespace Fermata;

/// <summary>
/// ImGui draws text left to right and does no Arabic shaping, so Arabic lines are turned into
/// Arabic Presentation Forms-B (joined letters) and put in visual order (right to left, with
/// numbers / English words kept left to right) before they are drawn.
/// </summary>
internal static class Arabic
{
    // isolated, final, initial, medial (0 = the letter has no such form: it only joins to the letter before it)
    private static readonly Dictionary<char, char[]> Forms = new()
    {
        ['ء'] = ['ﺀ', '\0', '\0', '\0'],
        ['آ'] = ['ﺁ', 'ﺂ', '\0', '\0'],
        ['أ'] = ['ﺃ', 'ﺄ', '\0', '\0'],
        ['ؤ'] = ['ﺅ', 'ﺆ', '\0', '\0'],
        ['إ'] = ['ﺇ', 'ﺈ', '\0', '\0'],
        ['ئ'] = ['ﺉ', 'ﺊ', 'ﺋ', 'ﺌ'],
        ['ا'] = ['ﺍ', 'ﺎ', '\0', '\0'],
        ['ب'] = ['ﺏ', 'ﺐ', 'ﺑ', 'ﺒ'],
        ['ة'] = ['ﺓ', 'ﺔ', '\0', '\0'],
        ['ت'] = ['ﺕ', 'ﺖ', 'ﺗ', 'ﺘ'],
        ['ث'] = ['ﺙ', 'ﺚ', 'ﺛ', 'ﺜ'],
        ['ج'] = ['ﺝ', 'ﺞ', 'ﺟ', 'ﺠ'],
        ['ح'] = ['ﺡ', 'ﺢ', 'ﺣ', 'ﺤ'],
        ['خ'] = ['ﺥ', 'ﺦ', 'ﺧ', 'ﺨ'],
        ['د'] = ['ﺩ', 'ﺪ', '\0', '\0'],
        ['ذ'] = ['ﺫ', 'ﺬ', '\0', '\0'],
        ['ر'] = ['ﺭ', 'ﺮ', '\0', '\0'],
        ['ز'] = ['ﺯ', 'ﺰ', '\0', '\0'],
        ['س'] = ['ﺱ', 'ﺲ', 'ﺳ', 'ﺴ'],
        ['ش'] = ['ﺵ', 'ﺶ', 'ﺷ', 'ﺸ'],
        ['ص'] = ['ﺹ', 'ﺺ', 'ﺻ', 'ﺼ'],
        ['ض'] = ['ﺽ', 'ﺾ', 'ﺿ', 'ﻀ'],
        ['ط'] = ['ﻁ', 'ﻂ', 'ﻃ', 'ﻄ'],
        ['ظ'] = ['ﻅ', 'ﻆ', 'ﻇ', 'ﻈ'],
        ['ع'] = ['ﻉ', 'ﻊ', 'ﻋ', 'ﻌ'],
        ['غ'] = ['ﻍ', 'ﻎ', 'ﻏ', 'ﻐ'],
        ['ف'] = ['ﻑ', 'ﻒ', 'ﻓ', 'ﻔ'],
        ['ق'] = ['ﻕ', 'ﻖ', 'ﻗ', 'ﻘ'],
        ['ك'] = ['ﻙ', 'ﻚ', 'ﻛ', 'ﻜ'],
        ['ل'] = ['ﻝ', 'ﻞ', 'ﻟ', 'ﻠ'],
        ['م'] = ['ﻡ', 'ﻢ', 'ﻣ', 'ﻤ'],
        ['ن'] = ['ﻥ', 'ﻦ', 'ﻧ', 'ﻨ'],
        ['ه'] = ['ﻩ', 'ﻪ', 'ﻫ', 'ﻬ'],
        ['و'] = ['ﻭ', 'ﻮ', '\0', '\0'],
        ['ى'] = ['ﻯ', 'ﻰ', '\0', '\0'],
        ['ي'] = ['ﻱ', 'ﻲ', 'ﻳ', 'ﻴ'],
    };

    // lam + alef ligatures: alef kind -> (isolated, final)
    private static readonly Dictionary<char, (char Iso, char Fin)> LamAlef = new()
    {
        ['آ'] = ('ﻵ', 'ﻶ'),
        ['أ'] = ('ﻷ', 'ﻸ'),
        ['إ'] = ('ﻹ', 'ﻺ'),
        ['ا'] = ('ﻻ', 'ﻼ'),
    };

    private const char Tatweel = 'ـ';

    private static readonly Dictionary<string, string> Cache = new();

    public static bool IsArabic(char c) => (c >= '؀' && c <= 'ۿ') || (c >= 'ﹰ' && c <= '﻿');

    public static bool HasArabic(string s)
    {
        foreach (var c in s)
            if (IsArabic(c))
                return true;
        return false;
    }

    /// <summary>Shapes and reorders one line for drawing left to right. Lines without Arabic are returned as they are.</summary>
    public static string Visual(string line)
    {
        if (!HasArabic(line)) return line;
        lock (Cache)
        {
            if (Cache.TryGetValue(line, out var done)) return done;
            done = Reorder(Shape(line));
            if (Cache.Count > 2000) Cache.Clear();
            Cache[line] = done;
            return done;
        }
    }

    private static bool JoinsBefore(char c) => c == Tatweel || Forms.ContainsKey(c);
    private static bool JoinsAfter(char c) => c == Tatweel || (Forms.TryGetValue(c, out var f) && f[2] != '\0');

    private static string Shape(string s)
    {
        // drop harakat, they are not needed in menu text
        var chars = new List<char>(s.Length);
        foreach (var c in s)
            if (c < 'ً' || c > 'ْ')
                chars.Add(c);

        var sb = new StringBuilder(chars.Count);
        for (var i = 0; i < chars.Count; i++)
        {
            var c = chars[i];
            var prev = i > 0 ? chars[i - 1] : '\0';
            var next = i + 1 < chars.Count ? chars[i + 1] : '\0';
            var joinPrev = prev != '\0' && JoinsAfter(prev) && JoinsBefore(c);

            if (c == 'ل' && LamAlef.TryGetValue(next, out var lig))
            {
                sb.Append(joinPrev ? lig.Fin : lig.Iso);
                i++;
                continue;
            }

            if (!Forms.TryGetValue(c, out var f))
            {
                sb.Append(c);
                continue;
            }

            var joinNext = next != '\0' && JoinsAfter(c) && JoinsBefore(next);
            var form = joinPrev ? (joinNext ? 3 : 1) : (joinNext ? 2 : 0);
            var ch = f[form];
            if (ch == '\0') ch = joinPrev && f[1] != '\0' ? f[1] : f[0];
            sb.Append(ch);
        }

        return sb.ToString();
    }

    private enum Dir { R, L, N }

    private static Dir Of(char c)
    {
        if (IsArabic(c)) return Dir.R;
        if (char.IsLetterOrDigit(c)) return Dir.L;
        return Dir.N;
    }

    private static char Mirror(char c) => c switch
    {
        '(' => ')', ')' => '(', '[' => ']', ']' => '[', '<' => '>', '>' => '<', '{' => '}', '}' => '{',
        _ => c
    };

    /// <summary>A right-to-left line: runs of English / numbers stay as they are, everything else is reversed.</summary>
    private static string Reorder(string s)
    {
        var n = s.Length;
        var dir = new Dir[n];
        for (var i = 0; i < n; i++) dir[i] = Of(s[i]);
        // a sign right before a number belongs to it: "+10,000"
        for (var i = 0; i + 1 < n; i++)
            if (s[i] is '+' or '-' && char.IsDigit(s[i + 1]))
                dir[i] = Dir.L;

        // neutrals between two left-to-right characters belong to them ("1.5x", "A B"), others are right to left
        for (var i = 0; i < n; i++)
        {
            if (dir[i] != Dir.N) continue;
            var j = i;
            while (j < n && dir[j] == Dir.N) j++;
            var before = i > 0 ? dir[i - 1] : Dir.R;
            var after = j < n ? dir[j] : Dir.R;
            var d = before == Dir.L && after == Dir.L ? Dir.L : Dir.R;
            for (var k = i; k < j; k++) dir[k] = d;
            i = j - 1;
        }

        var sb = new StringBuilder(n);
        var end = n;
        while (end > 0)
        {
            var d = dir[end - 1];
            var start = end - 1;
            while (start > 0 && dir[start - 1] == d) start--;
            if (d == Dir.L)
                sb.Append(s, start, end - start);
            else
                for (var k = end - 1; k >= start; k--)
                    sb.Append(Mirror(s[k]));
            end = start;
        }

        return sb.ToString();
    }
}
