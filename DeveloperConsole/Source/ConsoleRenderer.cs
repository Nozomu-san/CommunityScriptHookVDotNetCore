using System.Text;
using CommunityScriptHookVDotNetCore.Source;

namespace DeveloperConsole.Source;

internal static class ConsoleRenderer
{
    internal const int VisibleRows = 8;
    private const int RowBytes = 92;
    private const float DraftTop = .347f;
    private const float DraftScale = .32f;
    private const float SuggestionTop = .424f;
    private const float SuggestionHeight = .027f;
    private const string Prompt = ">  ";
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
        string binding, bool enabled, bool writing, bool mirrorEnabled, bool mirroring,
        ConsoleSuggestions suggestions, bool caretVisible, Func<string, float, float> measure)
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
        cursor = Math.Clamp(cursor, 0, draft.Length);
        const int visible = 80;
        int start = Math.Max(0, cursor - visible);
        if (start > 0 && char.IsLowSurrogate(draft[start])) start++;
        string prefix = Prompt + (start > 0 ? "..." : "") + draft[start..cursor];
        Text(prefix + draft[cursor..], TextLeft, DraftTop, DraftScale, Primary);
        if (caretVisible)
        {
            float caret = TextLeft + measure(prefix, DraftScale);
            Rect(caret, .349f, caret + .0012f, .374f, Primary);
        }
        string footer = $"{Limit(binding, 20)} / Esc: Close   Enter: Run   Tab: Complete   PgUp/PgDn: Scroll   {end}/{rows.Count}";
        Text(footer, TextLeft, .388f, .25f, Muted);
        AddSuggestions();
        return commands;

        void AddSuggestions()
        {
            var items = suggestions.Items;
            string[] hint = [.. Wrap(suggestions.Hint).Take(2)];
            int shown = Math.Min(items.Count, ConsoleSuggestions.VisibleItems);
            if (shown + hint.Length == 0) return;
            float top = SuggestionTop;
            Rect(Left, top, Right, top + (shown + hint.Length) * SuggestionHeight + .010f, new RuntimeHudColor(18, 26, 35, 240));
            top += .004f;
            foreach (string line in hint)
            {
                Text(line, TextLeft, top, .27f, Muted);
                top += SuggestionHeight;
            }
            int offset = Math.Clamp(suggestions.Selected - shown + 1, 0, items.Count - shown);
            for (int index = offset; index < offset + shown; index++, top += SuggestionHeight)
            {
                bool selected = index == suggestions.Selected;
                if (selected) Rect(Left + .007f, top, Right - .007f, top + SuggestionHeight, new RuntimeHudColor(45, 74, 84, 250));
                Text(items[index] + (selected && items.Count > shown ? $"   {index + 1}/{items.Count}" : ""), TextLeft, top, .285f, selected ? Accent : Primary);
            }
        }
    }

    internal static IEnumerable<string> Wrap(string source)
    {
        var current = new StringBuilder();
        int bytes = 0, space = -1;
        foreach (Rune rune in source.EnumerateRunes())
        {
            if (rune.Value is '\r' or '\n')
            {
                if (current.Length > 0) { yield return current.ToString(); current.Clear(); bytes = 0; space = -1; }
                continue;
            }
            Rune value = Rune.IsControl(rune) || rune.Value == '~' ? new Rune(rune.Value == '~' ? '-' : ' ') : rune;
            int size = value.Utf8SequenceLength;
            if (bytes + size > RowBytes)
            {
                string row = current.ToString();
                int cut = value.Value != ' ' && space > row.Length / 2 ? space : row.Length;
                yield return row[..cut];
                string rest = row[cut..].TrimStart();
                current.Clear().Append(rest);
                bytes = Encoding.UTF8.GetByteCount(rest);
                space = -1;
                if (value.Value == ' ' && bytes == 0) continue;
            }
            if (value.Value == ' ') space = current.Length;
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