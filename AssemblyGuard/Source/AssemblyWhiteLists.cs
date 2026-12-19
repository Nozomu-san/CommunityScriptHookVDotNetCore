using System.Text;
using CommunityScriptHookVDotNetCore.Source;

namespace AssemblyGuard.Source;

internal sealed class AssemblyWhiteLists(HashSet<string>? extensions, HashSet<string>? classes)
{
    private static readonly UTF8Encoding Encoding = new(false, true);

    internal static AssemblyWhiteLists Synchronize(string root, bool enabled,
        IReadOnlyList<string> extensionFiles, IReadOnlyList<string> classFiles)
    {
        string extensionPath = Path.Combine(root, "AssemblyExtensionWhiteList.txt");
        string classPath = Path.Combine(root, "AssemblyClassWhiteList.txt");
        if (!enabled)
        {
            File.Delete(extensionPath);
            File.Delete(classPath);
            return new(null, null);
        }
        return new(Read(extensionPath, extensionFiles), Read(classPath, classFiles));
    }

    internal bool IsListed(RuntimeImageGroup group, string file) => group switch
    {
        RuntimeImageGroup.Extension => extensions?.Contains(file) == true,
        RuntimeImageGroup.Class => classes?.Contains(file) == true,
        _ => false
    };

    private static HashSet<string> Read(string path, IReadOnlyList<string> files)
    {
        var comparer = StringComparer.OrdinalIgnoreCase;
        HashSet<string> available = [with(files, comparer)];
        HashSet<string> names = [with(comparer)];
        List<string> kept = [];
        try
        {
            if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                throw new InvalidDataException($"Expected a regular file at '{path}'.");
        }
        catch (FileNotFoundException)
        {
            using var empty = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            return names;
        }
        string[] lines = File.ReadAllLines(path, Encoding);
        foreach (string line in lines)
        {
            string name = line.Trim();
            if (name.Length > 4 && name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) &&
                name.IndexOfAny(['/', '\\', ':']) < 0 && available.Contains(name) && names.Add(name))
                kept.Add(name);
        }
        if (lines.SequenceEqual(kept, StringComparer.Ordinal)) return names;

        string temp = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(stream, Encoding))
                foreach (string name in kept) writer.WriteLine(name);
            if (!lines.SequenceEqual(File.ReadAllLines(path, Encoding), StringComparer.Ordinal))
                throw new IOException($"The white list was modified during review: '{path}'.");
            File.Move(temp, path, overwrite: true);
        }
        finally { File.Delete(temp); }
        return names;
    }
}