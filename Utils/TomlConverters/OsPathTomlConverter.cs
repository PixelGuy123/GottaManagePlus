using GottaManagePlus.Models.System;
using Tomlyn.Serialization;

namespace GottaManagePlus.Utils.TomlConverters;

/// <summary>
/// Serializes an <see cref="OsPath"/> as a plain TOML string.
/// </summary>
public sealed class OsPathTomlConverter : TomlConverter<OsPath>
{
    public override OsPath Read(TomlReader reader)
    {
        var value = reader.GetString();
        reader.Read();
        return new OsPath(value ?? string.Empty);
    }

    public override void Write(TomlWriter writer, OsPath value)
    {
        var text = string.IsNullOrEmpty(value.NormalizedPath) ? value.BasePath ?? string.Empty : value.NormalizedPath;
        writer.WriteStringValue(text);
    }
}
