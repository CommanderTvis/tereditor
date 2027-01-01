using System.Text;

using Avalonia.Input;

using Ghostty.Avalonia;

using Tereditor.Host.Core;

namespace Tereditor.Checks;

// What the Skia terminal tells a program about itself, read from the real libghostty-vt: the replies programs use to
// decide whether this is a Kitty-capable terminal. The Ghostty app these replaced answered all of them.
internal static class TerminalDeclarationChecks
{
    private static void Require(bool condition, string message)
    { if (!condition) throw new InvalidOperationException("Terminal declaration: " + message); }

    private static string Ask(string query, int columns = 80, int rows = 24, int cellWidth = 9, int cellHeight = 18)
    {
        var replies = new StringBuilder();
        using var vt = new Vt(columns, rows, 1_000_000, data => replies.Append(Encoding.UTF8.GetString(data)), _ => { });
        vt.Resize(columns, rows, cellWidth, cellHeight);
        vt.Write(Encoding.UTF8.GetBytes(query));
        return replies.ToString();
    }

    internal static void Run()
    {
        if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsLinux()) { Console.WriteLine("SKIP terminal declaration"); return; }

        // A program probes Kitty graphics with a one-pixel image, then asks for the device attributes: the terminal's
        // answer to the probe must come first, or the program takes the attributes as a refusal.
        var graphics = Ask("\e_Gi=31,s=1,v=1,a=q,t=d,f=24;AAAA\e\\\e[c");
        Require(graphics == "\e_Gi=31;OK\e\\\e[?62;22;52c", "the graphics probe and DA1 were answered as " + Show(graphics));
        Require(Ask("\e_Gi=31,s=1,v=1,a=q,t=d,f=24,q=1;AAAA\e\\\e[c") == "\e[?62;22;52c", "a quiet graphics probe was answered.");
        Require(Ask("\e_Gi=32,s=1,v=1,a=q,t=d,f=24;\e\\\e[c").StartsWith("\e_Gi=32;E", StringComparison.Ordinal), "a failing probe did not report its error.");

        Require(Ask("\e[>c") == "\e[>1;10;0c", "DA2 was " + Show(Ask("\e[>c")));
        var version = Ask("\e[>q");
        Require(version.StartsWith("\eP>|ghostty ", StringComparison.Ordinal) && version.EndsWith("\e\\", StringComparison.Ordinal) && version.Length > 16,
            "XTVERSION was " + Show(version));

        // The terminfo name a program reads with XTGETTCAP is the TERM it was started under.
        var term = PtyTerminalService.ShellEnvironment().Single(entry => entry?.StartsWith("TERM=", StringComparison.Ordinal) == true)!["TERM=".Length..];
        Require(PtyTerminalService.ShellEnvironment().Contains("TERM_PROGRAM=ghostty"), "a shell was not told TERM_PROGRAM=ghostty.");
        var name = Ask("\eP+q544e\e\\");
        Require(name == $"\eP1+r544E={Convert.ToHexString(Encoding.ASCII.GetBytes(term))}\e\\", $"XTGETTCAP TN was {Show(name)} for TERM={term}.");
        Require(Ask("\eP+q524742\e\\") == "\eP1+r524742=38\e\\", "XTGETTCAP RGB (truecolor) was not reported.");

        // Sizes follow the cell size the view measured.
        Require(Ask("\e[16t", 100, 30, 11, 22) == "\e[6;22;11t" && Ask("\e[14t", 100, 30, 11, 22) == "\e[4;660;1100t" && Ask("\e[18t", 100, 30, 11, 22) == "\e[8;30;100t",
            "the size reports did not follow the cell size: " + Show(Ask("\e[16t\e[14t\e[18t", 100, 30, 11, 22)));

        Require(Ask("\e[?996n") == "\e[?997;1n", "the color scheme report was " + Show(Ask("\e[?996n")));
        KeyboardProtocol();
        Console.WriteLine("PASS terminal declaration: a graphics probe is answered before DA1, DA1/DA2, XTVERSION (ghostty) and XTGETTCAP agree with the Ghostty app and TERM, size and color scheme reports answer, and the Kitty keyboard protocol negotiates");
    }

    // CSI ? u reports the flags; a program pushes some, and the key encoder follows.
    private static void KeyboardProtocol()
    {
        var replies = new StringBuilder();
        using var vt = new Vt(80, 24, 1_000_000, data => replies.Append(Encoding.UTF8.GetString(data)));
        vt.Resize(80, 24, 9, 18);
        string CtrlA() => Encoding.UTF8.GetString(vt.Key(1, Vt.KeyCode(PhysicalKey.A), Vt.Mods(KeyModifiers.Control), 0, null, 'a')).Replace("\e", "^[");
        vt.Write("\e[?u"u8);
        Require(replies.ToString() == "\e[?0u" && CtrlA() == "\u0001", $"before a push the flags were {Show(replies.ToString())} and Ctrl+A {CtrlA()}.");
        replies.Clear();
        vt.Write("\e[>1u\e[?u"u8);
        Require(replies.ToString() == "\e[?1u" && CtrlA() == "^[[97;5u", $"after a push the flags were {Show(replies.ToString())} and Ctrl+A {CtrlA()}.");
        replies.Clear();
        vt.Write("\e[<u\e[?u"u8);
        Require(replies.ToString() == "\e[?0u" && CtrlA() == "\u0001", "a pop did not restore the legacy keys.");
    }

    private static string Show(string text) => text.Replace("\e", "^[");
}