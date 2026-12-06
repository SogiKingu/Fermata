using System;
using System.Globalization;
using System.Linq;
using RecompOne.Runtime.Config;
using RecompOne.Runtime.Host;

namespace Fermata;

/// <summary>
/// Which controller player 1 holds, with the same rules as Oasis Play:
/// the button pictures (PlayStation or Xbox) and how the menu opens
/// (touch = PlayStation touchpad, share = Xbox Series Share, combo = Select + Start tapped).
/// </summary>
internal static class Pads
{
    // SDL GameControllerButton numbers, as ControllerEvent.Button gives them
    public const int A = 0, B = 1, X = 2, Y = 3, Back = 4, Guide = 5, Start = 6, LStick = 7, RStick = 8,
        LShoulder = 9, RShoulder = 10, Up = 11, Down = 12, Left = 13, Right = 14, Misc1 = 15, Touchpad = 20;

    public const int AxisTriggerLeft = 4, AxisTriggerRight = 5;

    public static string Kind { get; private set; } = "ps5"; // ps4 / ps5 / xbox360 / xboxone / xboxseries / generic
    public static string Mode { get; private set; } = "touch"; // touch / share / combo
    public static bool PlayStation => Kind is "ps4" or "ps5";

    /// <summary>Which Kenney picture set to show, like Oasis Play's Pads.PromptSet: ps4 / ps5, or xbox for any other pad.</summary>
    public static string PromptSet => PlayStation ? Kind : "xbox";

    /// <summary>No controller connected: the menu shows keyboard keys instead of pad buttons.</summary>
    public static bool Keyboard => !InputManager.IsPadConnected(0) && !InputManager.IsPadConnected(1);
    public static string Name { get; private set; } = "";

    private static long _next;

    public static void Refresh(bool force = false)
    {
        var now = Environment.TickCount64;
        if (!force && now < _next) return;
        _next = now + 3000;

        try
        {
            var devices = InputManager.Devices;
            if (devices.Count == 0 && !InputManager.IsConnected)
            {
                Kind = "ps5";
                Mode = "touch";
                Name = "";
                return;
            }

            var wanted = "";
            try
            {
                wanted = Settings.System.Input[0].Device ?? "";
            }
            catch (Exception)
            {
                // no input settings yet
            }

            var dev = devices.FirstOrDefault(d => wanted.Length > 0 && d.Id == wanted);
            if (string.IsNullOrEmpty(dev.Id)) dev = devices.FirstOrDefault();
            Name = dev.Name ?? "";

            ParseGuid(dev.Id ?? "", out var vendor, out var product);
            Kind = KindOf(vendor, product, Name);
            Mode = Kind is "ps4" or "ps5" ? "touch" : Kind == "xboxseries" ? "share" : "combo";
        }
        catch (Exception)
        {
            // keep the last answer
        }
    }

    /// <summary>SDL2 joystick GUID text: bytes 4-5 are the vendor id, bytes 8-9 the product id (little endian).</summary>
    private static void ParseGuid(string guid, out ushort vendor, out ushort product)
    {
        vendor = product = 0;
        if (guid.Length < 20) return;
        int B(int i) => int.Parse(guid.Substring(i * 2, 2), NumberStyles.HexNumber);
        try
        {
            vendor = (ushort)(B(4) | (B(5) << 8));
            product = (ushort)(B(8) | (B(9) << 8));
        }
        catch (FormatException)
        {
        }
    }

    // Oasis Play's Pads.PadKind
    private static string KindOf(ushort vendor, ushort product, string name)
    {
        if (vendor == 0x054C) return product is 0x05C4 or 0x09CC or 0x0BA0 ? "ps4" : "ps5";
        if (vendor == 0x146B) return "ps5";
        if (vendor == 0x3285 && product is 0x0D16 or 0x0D17) return "ps4";
        if (vendor == 0x3285 && product is 0x0661 or 0x0D18 or 0x0D19) return "ps5";
        if (vendor == 0x045E)
            return product switch
            {
                0x028E or 0x028F or 0x0719 or 0x02A1 => "xbox360",
                0x0B12 or 0x0B13 or 0x0B20 or 0x0B21 => "xboxseries",
                0x02D1 or 0x02DD or 0x02E0 or 0x02E3 or 0x02EA or 0x02FD or 0x0B00 or 0x0B02 or 0x0B05 or 0x0B22 => "xboxone",
                _ => "xboxseries"
            };

        // other makers: what the runtime / the pad's name says
        var n = name.ToLowerInvariant();
        if (n.Contains("dualsense") || n.Contains("ps5")) return "ps5";
        if (n.Contains("dualshock") || n.Contains("ps4")) return "ps4";
        if (n.Contains("xbox series")) return "xboxseries";
        if (n.Contains("xbox one")) return "xboxone";
        if (n.Contains("xbox 360")) return "xbox360";

        return InputManager.MenuPadStyle switch
        {
            PadStyle.PlayStation5 => "ps5",
            PadStyle.PlayStation => "ps4",
            PadStyle.Xbox => "xboxone",
            _ => "generic"
        };
    }

    // ---------------------------------------------------------------- button names in this pad's words

    public static string Label(string button) => button switch
    {
        "select" => PlayStation ? (Kind == "ps5" ? "Create" : "Share") : "View",
        "start" => PlayStation ? "Options" : "Menu",
        "touchpad" => "Touchpad",
        "share" => "Share",
        "l1" => PlayStation ? "L1" : "LB",
        "r1" => PlayStation ? "R1" : "RB",
        "l2" => PlayStation ? "L2" : "LT",
        "r2" => PlayStation ? "R2" : "RT",
        "l3" => PlayStation ? "L3" : "LS",
        "r3" => PlayStation ? "R3" : "RS",
        _ => button
    };
}
