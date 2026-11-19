#if FS_LICENSE_DEV_KEY
namespace FilmSense.Licensing;

internal static partial class LicenseTrust
{
    /// <summary>
    /// The internal development key "dev-1" (the v1 SDK's key, FilmSense.Sdk/Licensing/License.cs): it verifies kid-less
    /// FilmSense-License-1 files, and License-2 and CheckIn-1 with its kid (licensing spec §3.3). Compiled only into
    /// builds with FilmSenseLicenseKeys=dev (Debug by default, or -p:FilmSenseLicenseKeys=dev); a release build has no
    /// trace of it. Its private key is kept outside the repository.
    /// </summary>
    static partial void AddDevKeys(List<TrustedKey> keys)
    {
        keys.Add(new TrustedKey("dev-1",
            "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEXrImk+BQiPn18rXvQ7AuN8/mDHNZOwX2no+2O/SFSdFyVjprDJSNMvacGIYsl+ZguSzYcQPa9oegrMJed65pvA==",
            formats: [LicenseFormats.License1, LicenseFormats.License2, LicenseFormats.CheckIn1],
            kidlessFormats: [LicenseFormats.License1]));
    }
}
#endif
