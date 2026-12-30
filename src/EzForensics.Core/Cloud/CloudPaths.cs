using EzForensics.Core.Archives;
using EzForensics.Core.Case;

namespace EzForensics.Core.Cloud;

/// <summary>Where a cloud profile lives in the case: <c>&lt;case&gt;\&lt;Profile&gt;\Cloud\</c>.</summary>
public static class CloudPaths
{
    public const string Category = "Cloud", RawFolder = "raw", ProfileFile = "profile.json";
    public const string Resources = "Resources.csv", Relations = "Relations.csv", Activity = "Activity.csv", Checks = "SecurityChecks.csv";
    private const int MaxName = 56;

    /// <summary>A folder name for a new profile that is valid on Windows and not used in the case (a number is added when it is).</summary>
    public static string UniqueProfileName(string caseDir, string wanted)
    {
        var name = new string(wanted.Select(c => char.IsControl(c) || Path.GetInvalidFileNameChars().Contains(c) ? ' ' : c).ToArray()).Trim(' ', '.');
        if (name.Length > MaxName) name = name[..(char.IsHighSurrogate(name[MaxName - 1]) ? MaxName - 1 : MaxName)].TrimEnd(' ', '.');
        if (name.Length == 0) name = "Cloud profile";
        if (ArchivePaths.EncodeSegment(name) != name || CaseIndex.CaseLevelFolders.Contains(name) || CaseIndex.IsKnownCategory(name)
            || CaseIndex.IsCaseWideFolder(name) || name.Equals(Category, StringComparison.OrdinalIgnoreCase))
            name = "Cloud " + name;
        var result = name;
        for (int n = 2; Path.Exists(Path.Combine(caseDir, result)); n++) result = $"{name} {n}";
        return result;
    }

    /// <summary>
    /// True for a profile's <c>Cloud\raw</c> folder and everything in it. It can hold passwords from the account, so nothing in it may
    /// be given to Spectre or listed as a result.
    /// </summary>
    public static bool IsRaw(string path)
    {
        var p = new List<string>();
        foreach (var s in path.Split(new[] { '/', '\\' }, StringSplitOptions.RemoveEmptyEntries))
            // Windows opens "raw::$INDEX_ALLOCATION", "raw." and "raw " as raw
            if (s != "..") { if (s != ".") p.Add(s.Split(':')[0].TrimEnd(' ', '.')); }
            else if (p.Count > 0) p.RemoveAt(p.Count - 1);
        for (int i = 1; i < p.Count; i++)
            if (p[i].Equals(RawFolder, StringComparison.OrdinalIgnoreCase) && p[i - 1].Equals(Category, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    /// <summary>True for a profile's tables and profile.json: the profile can't be read when one has another name.</summary>
    public static bool IsProfileFile(string full) =>
        Path.GetFileName(full) is var name && new[] { Resources, Relations, Activity, Checks, ProfileFile }.Contains(name, StringComparer.OrdinalIgnoreCase)
        && Path.GetDirectoryName(full) is { } dir && Category.Equals(Path.GetFileName(dir), StringComparison.OrdinalIgnoreCase)
        && (File.Exists(Path.Combine(dir, ProfileFile)) || Directory.Exists(Path.Combine(dir, RawFolder)));

    /// <summary><see cref="IsRaw(string)"/> for a full path, looking only below the case folder: where the user keeps the case does not matter.</summary>
    public static bool IsRaw(string caseDir, string full) => IsRaw(Path.GetRelativePath(caseDir, full));
}
