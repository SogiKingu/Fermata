using System;
using System.IO;
using System.Threading.Tasks;

namespace Fermata;

/// <summary>
/// The save files. Each one has its picture next to it (.png), and the save it replaced is kept as ".prev", so a save
/// made by mistake can be undone.
/// </summary>
internal static class Slots
{
    private static readonly object Gate = new(); // one file job at a time

    public static string Folder => Path.GetFullPath("savestates");
    public static string PathFor(int slot) => Path.Combine(Folder, $"slot{slot}.sotnstate");
    public static string AutoPath => Path.Combine(Folder, "auto.sotnstate");
    public static string PrevOf(string path) => Path.ChangeExtension(path, ".prev.sotnstate");
    public static string PictureOf(string path) => Path.ChangeExtension(path, ".png");

    public static bool Has(string path) => File.Exists(path);
    public static string When(string path) => $"{File.GetLastWriteTime(path):dd/MM HH:mm}";

    public static void Write(string path, Snapshot snap, Task<Screenshot.Picture?> picture)
    {
        // before the lock: the picture comes from the UI thread, which may be waiting for the lock itself
        var shot = picture.Wait(2000) ? picture.Result : null;
        var small = shot != null ? Screenshot.Small(shot) : null;
        lock (Gate)
        {
            Directory.CreateDirectory(Folder);
            var fresh = path + ".new";
            snap.Write(fresh); // the old save is only touched once the new one is whole

            if (File.Exists(path))
            {
                Move(PictureOf(path), PictureOf(PrevOf(path)));
                File.Move(path, PrevOf(path), true);
            }

            File.Move(fresh, path, true);

            try
            {
                if (small != null) Screenshot.Write(small, PictureOf(path));
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[Fermata] slot picture: {ex.Message}"); // the save itself is fine
            }
        }
    }

    /// <summary>Swaps a save with the one it replaced; doing it again swaps them back.</summary>
    public static void SwapWithPrevious(string path)
    {
        lock (Gate)
        {
            var prev = PrevOf(path);
            if (!File.Exists(prev)) throw new FileNotFoundException("no previous save");
            Swap(path, prev);
            Swap(PictureOf(path), PictureOf(prev));
        }
    }

    private static void Swap(string a, string b)
    {
        var tmp = a + ".swap";
        Move(a, tmp);
        Move(b, a);
        Move(tmp, b);
    }

    /// <summary>Moves a file over another; when there is nothing to move, the target goes away too (it would belong to another save).</summary>
    private static void Move(string from, string to)
    {
        if (File.Exists(from)) File.Move(from, to, true);
        else File.Delete(to);
    }
}
