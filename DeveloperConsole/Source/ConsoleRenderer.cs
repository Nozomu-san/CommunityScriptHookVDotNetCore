using System.Text;
using CommunityScriptHookVDotNetCore.Source;

namespace DeveloperConsole.Source;

internal static class ConsoleRenderer
{
    internal const int VisibleRows = 8;
    private const int RowBytes = 80;
    private const float Left = .045f;
    private const float Right = .955f;
    private const float TextLeft = .060f;
    private const float TextRight = .940f;
    private const float RowHeight = .029f;

    private static readonly RuntimeHudColor Accent = new(96, 222, 200);
    private static readonly RuntimeHudColor Primary = new(223, 234, 241);
    private static readonly RuntimeHudColor Muted = new(153, 172, 187);
    private static readonly RuntimeHudColor Warning = new(250, 196, 105);
    private static readonly RuntimeHudColor Error = new(255, 125, 135);

    internal static IReadOnlyList<RuntimeHudCommand> Build(IReadOnlyList<ConsoleLine> rows, int scroll, string draft, int cursor,
        string binding, bool enabled, bool writing, bool mirrorEnabled, bool mirroring)
    {
        List<RuntimeHudCommand> commands = [];
        void Rect(float left, float top, float right, float bottom, RuntimeHudColor color) =>
            commands.Add(RuntimeHudCommand.Rectangle(left, top, right, bottom, color));
        void Text(string value, float x, float y, float scale, RuntimeHudColor color) =>
            commands.Add(RuntimeHudCommand.Label(Limit(value, 95), x, y, TextRight, scale, color));
        Rect(Left, .052f, Right, .420f, new RuntimeHudColor(12, 17, 24, 235));
        Rect(Left, .052f, Right, .100f, new RuntimeHudColor(25, 36, 47, 250));
        Rect(Left, .052f, Right, .055f, Accent);
        Rect(Left + .007f, .340f, Right - .007f, .382f, new RuntimeHudColor(32, 45, 58, 250));
        Rect(Left + .007f, .340f, Left + .010f, .382f, Accent);

        string logState = enabled ? writing ? "LOG ON" : "LOG ERROR" : "LOG OFF";
        string mirrorState = mirrorEnabled ? mirroring ? "MIRROR ON" : "MIRROR UNAVAILABLE" : "MIRROR OFF";
        Text("DeveloperConsole     " + logState + "     " + mirrorState, TextLeft, .061f, .34f,
            enabled && !writing ? Warning : Accent);

        int end = Math.Clamp(rows.Count - scroll, 0, rows.Count);
        int first = Math.Max(0, end - VisibleRows);
        for (int index = first; index < end; index++)
        {
            ConsoleLine row = rows[index];
            RuntimeHudColor color = row.Level switch
            {
                ConsoleLogLevel.Warning => Warning,
                ConsoleLogLevel.Error => Error,
                _ => Primary
            };
            Text(row.Text, TextLeft, .103f + (index - first) * RowHeight, .285f, color);
        }
        string displayDraft = draft.Insert(Math.Clamp(cursor, 0, draft.Length), "|");
        Text(">  " + displayDraft, TextLeft, .347f, .32f, Primary);
        string footer = $"{Limit(binding, 20)} / Esc: Close   Enter: Run   PgUp/PgDn: Scroll   {end}/{rows.Count}";
        Text(footer, TextLeft, .388f, .25f, Muted);
        return commands;
    }

    internal static IEnumerable<string> Wrap(string source)
    {
        var current = new StringBuilder();
        int bytes = 0;
        foreach (Rune rune in source.EnumerateRunes())
        {
            if (rune.Value is '\r' or '\n')
            {
                if (current.Length > 0) { yield return current.ToString(); current.Clear(); bytes = 0; }
                continue;
            }
            Rune value = Rune.IsControl(rune) || rune.Value == '~' ? new Rune(rune.Value == '~' ? '-' : ' ') : rune;
            int size = value.Utf8SequenceLength;
            if (bytes + size > RowBytes)
            {
                yield return current.ToString();
                current.Clear();
                bytes = 0;
            }
            current.Append(value);
            bytes += size;
        }
        if (current.Length > 0) yield return current.ToString();
    }

    private static string Limit(string source, int maxBytes)
    {
        var result = new StringBuilder();
        int bytes = 0;
        foreach (Rune rune in source.EnumerateRunes())
        {
            Rune value = Rune.IsControl(rune) || rune.Value == '~' ? new Rune(rune.Value == '~' ? '-' : ' ') : rune;
            int size = value.Utf8SequenceLength;
            if (bytes + size > maxBytes) break;
            result.Append(value);
            bytes += size;
        }
        return result.ToString();
    }
}