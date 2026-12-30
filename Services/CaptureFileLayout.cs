namespace TapeLadyCaptureSuite.Services;

internal static class CaptureFileLayout
{
    public static string OriginalPath(string finishedPath)
    {
        string folder = Path.GetDirectoryName(finishedPath)
            ?? throw new InvalidOperationException("The project folder is invalid.");
        return Path.Combine(folder, "Originals", Path.GetFileName(finishedPath));
    }

    public static bool IsInsideOriginals(string path)
    {
        string? directory = Path.GetDirectoryName(Path.GetFullPath(path));
        while (!string.IsNullOrEmpty(directory))
        {
            if (string.Equals(Path.GetFileName(directory), "Originals", StringComparison.OrdinalIgnoreCase))
                return true;
            string? parent = Path.GetDirectoryName(directory);
            if (string.Equals(parent, directory, StringComparison.OrdinalIgnoreCase)) break;
            directory = parent;
        }
        return false;
    }
}
