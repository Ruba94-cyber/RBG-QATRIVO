namespace TestLoom.App.Services;

/// <summary>Local (never shared) destination for files TestLoom removes from the shared folder: nothing is destroyed.</summary>
internal static class PolarionLocalArchive
{
    internal static string NewDirectory(string localWorkspaceDirectory) =>
        Path.Combine(localWorkspaceDirectory, "archivio-pulizie", DateTime.Now.ToString("yyyyMMdd-HHmmss"));

    internal static void EnsureOutside(string sharedRoot, string backupDirectory)
    {
        static string Full(string path) => Path.GetFullPath(path).TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
        if (Full(backupDirectory).StartsWith(Full(sharedRoot), StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The backup folder must be outside the shared data folder.");
    }

    /// <summary>Moves <paramref name="source"/> keeping its path relative to the shared root; never overwrites.</summary>
    internal static void Move(string sharedRoot, string source, string backupDirectory)
    {
        var target = Path.Combine(backupDirectory, Path.GetRelativePath(sharedRoot, source));
        var folder = Path.GetDirectoryName(target)!;
        Directory.CreateDirectory(folder);
        for (var n = 2; File.Exists(target); n++)
            target = Path.Combine(folder, $"{Path.GetFileNameWithoutExtension(source)}.{n}{Path.GetExtension(source)}");
        File.Move(source, target);
    }
}
