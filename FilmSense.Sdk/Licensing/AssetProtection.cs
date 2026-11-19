using FilmSenseStudio.Services;

namespace FilmSense.Sdk.Licensing;

// The package's AI files (*.fse) become readable when a licensed AI fit starts (after Guard.Enter("ai")), not when the
// SDK loads. The native library installs its own key at start-up, which "??=" keeps.
internal static class AssetProtection
{
    internal static void Enable() => AssetFiles.Decrypt ??= ManagedAssetKey.Decrypt;
}
