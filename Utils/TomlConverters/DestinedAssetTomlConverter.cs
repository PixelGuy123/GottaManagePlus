using GottaManagePlus.Models.ModManagement;
using GottaManagePlus.Models.System;
using Tomlyn.Serialization;

namespace GottaManagePlus.Utils.TomlConverters;

/// <summary>
/// Serializes a <see cref="DestinedAsset"/> as an inline TOML table with plain string paths,
/// e.g. <c>{ LocalPath = "BALDI_Data/StreamingAssets/Modded/Pack", Destination = "BALDI_Data/StreamingAssets/Modded" }</c>.
/// </summary>
public sealed class DestinedAssetTomlConverter : TomlConverter<DestinedAsset>
{
    public override DestinedAsset Read(TomlReader reader)
    {
        if (reader.TokenType != TomlTokenType.StartTable)
        {
            reader.Skip();
            return default;
        }

        string? localPath = null;
        string? destination = null;

        reader.Read();
        while (reader.TokenType is not TomlTokenType.None and not TomlTokenType.EndTable and not TomlTokenType.EndDocument)
        {
            if (reader.TokenType == TomlTokenType.PropertyName)
            {
                var propertyName = reader.PropertyName;
                reader.Read();

                if (string.Equals(propertyName, "LocalPath", StringComparison.OrdinalIgnoreCase) &&
                    reader.TokenType == TomlTokenType.String)
                {
                    localPath = reader.GetString();
                    reader.Read();
                }
                else if (string.Equals(propertyName, "Destination", StringComparison.OrdinalIgnoreCase) &&
                         reader.TokenType == TomlTokenType.String)
                {
                    destination = reader.GetString();
                    reader.Read();
                }
                else
                {
                    reader.Skip();
                    reader.Read();
                }
            }
            else
            {
                reader.Skip();
                reader.Read();
            }
        }

        // Move past the closing table token.
        if (reader.TokenType == TomlTokenType.EndTable)
            reader.Read();

        return new DestinedAsset
        {
            LocalPath = new OsPath(localPath ?? string.Empty),
            Destination = destination == null ? (OsPath?)null : new OsPath(destination)
        };
    }

    public override void Write(TomlWriter writer, DestinedAsset value)
    {
        writer.WriteStartInlineTable();

        if (!string.IsNullOrEmpty(value.LocalPath))
        {
            writer.WritePropertyName("LocalPath");
            writer.WriteStringValue(AsTomlString(value.LocalPath));
        }

        if (!string.IsNullOrEmpty(value.Destination))
        {
            writer.WritePropertyName("Destination");
            writer.WriteStringValue(AsTomlString(value.Destination.Value));
        }

        writer.WriteEndInlineTable();
    }

    private static string AsTomlString(OsPath path) =>
        !string.IsNullOrEmpty(path.BasePath) ? path.BasePath : path.NormalizedPath ?? string.Empty;
}
