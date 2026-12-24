using System;
using System.Collections.Concurrent;
using System.IO;
using System.Threading.Tasks;
using RecompOne.Runtime.Assets;
using RecompOne.Runtime.Hle;
using RecompOne.Runtime.Host;
using Silk.NET.OpenGL;

namespace Fermata;

/// <summary>
/// The game picture (what the recomp shows, without the menus over it): as a PNG in the "screenshots" folder next to
/// the game, or small, for a save slot. Asked from anywhere, done on the UI thread where the GL context is (MenuView.Draw).
/// </summary>
internal static class Screenshot
{
    internal sealed record Picture(byte[] Pixels, int Width, int Height);

    private const int ThumbWidth = 480;

    public static string Folder => Path.GetFullPath("screenshots");

    private static volatile bool _requested;
    private static readonly ConcurrentQueue<TaskCompletionSource<Picture?>> Waiting = new();

    public static void Request() => _requested = true;

    /// <summary>The next picture the game shows; null when there is none.</summary>
    public static Task<Picture?> Next()
    {
        var t = new TaskCompletionSource<Picture?>(TaskCreationOptions.RunContinuationsAsynchronously);
        Waiting.Enqueue(t);
        return t.Task;
    }

    /// <summary>Call on the UI thread every frame.</summary>
    public static void TakeIfRequested(FermataMod mod)
    {
        if (!_requested && Waiting.IsEmpty) return;
        var toFile = _requested;
        _requested = false;

        Picture? pic = null;
        try
        {
            pic = Read();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[Fermata] screenshot: {ex}");
        }

        while (Waiting.TryDequeue(out var w)) w.TrySetResult(pic);
        if (!toFile) return;
        if (pic == null)
        {
            mod.Notice("Couldn't take the screenshot|ما قدرت أصوّر الشاشة");
            return;
        }

        var path = Path.Combine(Folder, $"sotn-{DateTime.Now:yyyyMMdd-HHmmss}.png");
        Task.Run(() =>
        {
            try
            {
                Write(pic, path);
                mod.Notice($"Screenshot saved: {Path.GetFileName(path)}|انحفظت الصورة: {Path.GetFileName(path)}");
            }
            catch (Exception ex)
            {
                mod.Notice($"Couldn't save the screenshot: {ex.Message}|ما قدرت أحفظ الصورة");
            }
        });
    }

    private static Picture? Read()
    {
        var gl = GpuGlAccess.Gl;
        var d = HostOutput.Display;
        if (gl == null || !d.IsValid) return null;

        // read the display texture through a temporary framebuffer, then put the old one back
        gl.GetInteger(GetPName.ReadFramebufferBinding, out int previous);
        var fbo = gl.GenFramebuffer();
        var px = new byte[d.Width * d.Height * 4];
        try
        {
            gl.BindFramebuffer(FramebufferTarget.ReadFramebuffer, fbo);
            gl.FramebufferTexture2D(FramebufferTarget.ReadFramebuffer, FramebufferAttachment.ColorAttachment0,
                TextureTarget.Texture2D, d.Id, 0);
            gl.ReadPixels<byte>(0, 0, (uint)d.Width, (uint)d.Height, PixelFormat.Rgba, PixelType.UnsignedByte, px.AsSpan());
        }
        finally
        {
            gl.BindFramebuffer(FramebufferTarget.ReadFramebuffer, (uint)previous);
            gl.DeleteFramebuffer(fbo);
        }

        return new Picture(px, d.Width, d.Height);
    }

    public static void Write(Picture pic, string path)
    {
        for (var i = 3; i < pic.Pixels.Length; i += 4) pic.Pixels[i] = 255; // the texture's alpha is not meant for a picture
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        PngWriter.WriteRgba(tmp, pic.Pixels, pic.Width, pic.Height);
        File.Move(tmp, path, true);
    }

    /// <summary>The picture made small for a save slot (every pixel is the average of the ones it covers).</summary>
    public static Picture Small(Picture p)
    {
        if (p.Width <= ThumbWidth) return p;
        int w = ThumbWidth, h = Math.Max(1, p.Height * ThumbWidth / p.Width);
        var o = new byte[w * h * 4];
        for (var y = 0; y < h; y++)
        {
            int y0 = y * p.Height / h, y1 = Math.Max(y0 + 1, (y + 1) * p.Height / h);
            for (var x = 0; x < w; x++)
            {
                int x0 = x * p.Width / w, x1 = Math.Max(x0 + 1, (x + 1) * p.Width / w);
                int r = 0, g = 0, b = 0, n = (y1 - y0) * (x1 - x0);
                for (var sy = y0; sy < y1; sy++)
                for (var sx = x0; sx < x1; sx++)
                {
                    var i = (sy * p.Width + sx) * 4;
                    r += p.Pixels[i];
                    g += p.Pixels[i + 1];
                    b += p.Pixels[i + 2];
                }

                var k = (y * w + x) * 4;
                o[k] = (byte)(r / n);
                o[k + 1] = (byte)(g / n);
                o[k + 2] = (byte)(b / n);
                o[k + 3] = 255;
            }
        }

        return new Picture(o, w, h);
    }
}
