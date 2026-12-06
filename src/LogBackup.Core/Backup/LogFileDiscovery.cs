using System.IO.Enumeration;
using LogBackup.Core.Models;

namespace LogBackup.Core.Backup;

/// <summary>
/// Resolves which files under a source directory match its include/exclude glob patterns.
/// One directory walk regardless of how many patterns there are (was one walk per pattern),
/// and symbolic links / junctions are skipped so a link planted in a log directory cannot pull
/// unrelated files (or cycles) into a backup.
/// </summary>
public static class LogFileDiscovery
{
    public static List<string> DiscoverFiles(string sourceRoot, BackupSourceConfig source)
    {
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = source.Recursive,
            AttributesToSkip = FileAttributes.ReparsePoint,
            IgnoreInaccessible = true,
            MatchType = MatchType.Simple,
        };

        var includes = source.Include.Count > 0 ? source.Include : new List<string> { "*" };
        var ignoreCase = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS();

        var files = new FileSystemEnumerable<string>(sourceRoot, (ref FileSystemEntry e) => e.ToFullPath(), options)
        {
            ShouldIncludePredicate = (ref FileSystemEntry e) =>
            {
                if (e.IsDirectory) return false;
                var name = e.FileName;
                return Matches(includes, name, ignoreCase) && !Matches(source.Exclude, name, ignoreCase);
            },
        };

        var result = files.ToList();
        result.Sort(StringComparer.Ordinal);
        return result;
    }

    private static bool Matches(List<string> patterns, ReadOnlySpan<char> name, bool ignoreCase)
    {
        foreach (var p in patterns)
        {
            if (FileSystemName.MatchesSimpleExpression(p, name, ignoreCase)) return true;
        }
        return false;
    }
}
