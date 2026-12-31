using GottaManagePlus.Models;
using GottaManagePlus.Models.GameEnvironments;
using GottaManagePlus.Models.ModManagement;
using GottaManagePlus.Utils.TomlConverters;
using Tomlyn.Serialization;

namespace GottaManagePlus.Utils.SourceGenerators;

[TomlSourceGenerationOptions(Converters = [typeof(OsPathTomlConverter), typeof(DestinedAssetTomlConverter)])]
[TomlSerializable(typeof(ProfileMetadata))]
[TomlSerializable(typeof(ModManifest))]
[TomlSerializable(typeof(ModMetadata))]
[TomlSerializable(typeof(DestinedAsset))]
internal partial class ProfileMetadataContext : TomlSerializerContext;