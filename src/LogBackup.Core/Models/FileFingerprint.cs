namespace LogBackup.Core.Models;

/// <summary>Size + mtime of a file as last backed up; what an incremental run compares against.</summary>
public readonly record struct FileFingerprint(long Size, long ModifiedUtcTicks);

/// <summary>
/// The state an incremental backup diffs against: the newest verified backup of the source, and the
/// most recent fingerprint of every file captured since the last full backup (the whole chain, not
/// just the previous run - otherwise files unchanged for several runs look "new" again).
/// </summary>
public sealed class IncrementalBaseline
{
    public string? LatestBackupId { get; init; }
    public IReadOnlyDictionary<string, FileFingerprint> Files { get; init; } = new Dictionary<string, FileFingerprint>();
}
