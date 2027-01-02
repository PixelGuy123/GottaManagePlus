namespace GottaManagePlus.Utils;

public static class PathUtils
{
    /// <summary>
    /// Turn the whole file name given into a name the OS accepts (based on <see cref="Path.GetInvalidFileNameChars()"/>).
    /// </summary>
    /// <param name="fileNameForCleanUp">The name to be changed.</param>
    /// <returns>A new filtered name.</returns>
    public static string TurnFileNameLegal(string fileNameForCleanUp)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = fileNameForCleanUp.Select(c => c == '/' || c == '\\' || invalid.Contains(c) ? '_' : c).ToArray();
        return new string(chars);
    }
}
