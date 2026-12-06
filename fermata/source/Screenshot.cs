using System;
using System.IO;
using System.Threading.Tasks;
using RecompOne.Runtime.Assets;
using RecompOne.Runtime.Hle;
using RecompOne.Runtime.Host;
using Silk.NET.OpenGL;

namespace Fermata;

/// <summary>
/// Saves the game picture (what the recomp shows, without the menus over it) as a PNG in the "screenshots" folder
/// next to the game. Asked from anywhere, done on the UI thread where the GL context is (MenuView.Draw).
/// </summary>
internal static class Screenshot
{
    public static string Folder => Path.GetFullPath("screenshots");

    private static volatile bool _requested;

    public static void Request() => _requested = true;

    /// <summary>Call on the UI thread every frame.</summary>
    public static void TakeIfRequested(FermataMod mod)
    {
        if (!_requested) return;
        _requested = false;
        try
        {
            var gl = GpuGlAccess.Gl;
            var d = HostOutput.Display;
            if (gl == null || !d.IsValid)
            {
                mod.Notice("No picture to save yet|ما فيه صورة أحفظها للحين");
                return;
            }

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

            int w = d.Width, h = d.Height;
            var path = Path.Combine(Folder, $"sotn-{DateTime.Now:yyyyMMdd-HHmmss}.png");
            Task.Run(() =>
            {
                try
                {
                    for (var i = 3; i < px.Length; i += 4) px[i] = 255; // the texture's alpha is not meant for a picture
                    Directory.CreateDirectory(Folder);
                    PngWriter.WriteRgba(path, px, w, h);
                    mod.Notice($"Screenshot saved: {Path.GetFileName(path)}|انحفظت الصورة: {Path.GetFileName(path)}");
                }
                catch (Exception ex)
                {
                    mod.Notice($"Couldn't save the screenshot: {ex.Message}|ما قدرت أحفظ الصورة");
                }
            });
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[Fermata] screenshot: {ex}");
            mod.Notice("Couldn't take the screenshot|ما قدرت أصوّر الشاشة");
        }
    }
}
