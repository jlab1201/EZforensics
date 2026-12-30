using System.Diagnostics;

namespace EzForensics.Core.Cloud;

/// <summary>
/// Another program (a virus scanner) opens a file that was just written and holds it for a moment: it can't be moved, replaced or deleted
/// until it lets go, and there is no way to be told when.
/// </summary>
public static class HeldFile
{
    private const int SharingViolation = 32, LockViolation = 33, UnableToRemoveReplaced = 1175, UnableToMoveReplacement = 1176, HandleDiskFull = 39, DiskFull = 112;
    private static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(5);

    private static int Code(Exception ex) => ex.HResult & 0xFFFF;

    /// <summary>Whether waiting can help: every other error stays.</summary>
    public static bool IsHeld(Exception ex, string dir) => Directory.Exists(dir)
        && (ex is UnauthorizedAccessException || ex is IOException && Code(ex) is SharingViolation or LockViolation or UnableToRemoveReplaced or UnableToMoveReplacement);

    public static bool IsDiskFull(Exception ex) => (ex is Execution.OutputWriteException { InnerException: { } inner } ? inner : ex) is IOException io && Code(io) is DiskFull or HandleDiskFull;

    /// <summary>Does it again while a file in <paramref name="dir"/> is held, for a few seconds. Take a lock inside <paramref name="use"/>, not around this.</summary>
    public static T Use<T>(string dir, Func<T> use)
    {
        var waited = Stopwatch.StartNew();
        while (true)
        {
            try { return use(); }
            catch (Exception ex) when (IsHeld(ex, dir) && waited.Elapsed < MaxWait) { Thread.Sleep(10); }
        }
    }

    public static void Use(string dir, Action use) => Use(dir, () => { use(); return true; });
}
