using System.IO;

namespace InstallerBuilder.App.Services;

// Общие правила редактора и проверки проекта. Папка включает всё своё поддерево.
public static class ComponentPaths
{
    public static bool TryResolve(string source, string relative, out string fullPath)
    {
        fullPath = "";
        if (relative != ".") return InstallationValidation.TryResolveMainFile(source, relative, out fullPath);
        if (!Path.IsPathFullyQualified(source)) return false;
        try { fullPath = Path.GetFullPath(source); return true; }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException) { return false; }
    }

    public static bool Covers(string parent, string child)
    {
        var relative = Path.GetRelativePath(parent, child);
        return relative != ".." && !relative.StartsWith("..\\") && !Path.IsPathRooted(relative);
    }

    public static bool Overlaps(string first, string second) => Covers(first, second) || Covers(second, first);

    public static bool HasLinkInPath(string source, string path)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(source));
        for (var current = Path.GetFullPath(path); ; current = Path.GetDirectoryName(current)!)
        {
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) return true;
            if (Path.TrimEndingDirectorySeparator(current).Equals(root, StringComparison.OrdinalIgnoreCase)) return false;
        }
    }
}
