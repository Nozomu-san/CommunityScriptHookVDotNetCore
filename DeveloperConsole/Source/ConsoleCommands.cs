namespace DeveloperConsole.Source;

internal static class ConsoleCommands
{
    internal static void Execute(ConsoleSession session, string command)
    {
        string[] parts = command.Split([' ', '='], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0) return;
        switch (parts[0].ToUpperInvariant())
        {
            case "HELP" when parts.Length == 1:
                session.Write(ConsoleLogLevel.Information, "Help - list commands and settings.");
                session.Write(ConsoleLogLevel.Information, "Clear - clear the terminal display.");
                session.Write(ConsoleLogLevel.Information, "Setting: LogMirrorEnabled [true|false]");
                break;
            case "CLEAR" when parts.Length == 1:
                session.ClearOutput();
                break;
            case "LOGMIRRORENABLED" when parts.Length == 1:
                session.Write(ConsoleLogLevel.Information, $"LogMirrorEnabled = {session.MirrorEnabled.ToString().ToLowerInvariant()}");
                break;
            case "LOGMIRRORENABLED" when parts.Length == 2 && bool.TryParse(parts[1], out bool enabled):
                session.SetMirror(enabled);
                break;
            case "LOGMIRRORENABLED":
                session.Write(ConsoleLogLevel.Warning, "LogMirrorEnabled accepts true or false.");
                break;
            default:
                session.Write(ConsoleLogLevel.Warning, "Unknown command or arguments. Type Help.");
                break;
        }
    }
}