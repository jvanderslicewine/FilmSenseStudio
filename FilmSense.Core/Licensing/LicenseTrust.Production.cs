namespace FilmSense.Licensing;

internal static partial class LicenseTrust
{
    /// <summary>
    /// The production license-signing keys (licensing spec §3.3): "fs-2026-1", which signs from launch, and the spare
    /// "fs-2027-1", pre-loaded in every release, each verifying FilmSense-License-2 and FilmSense-CheckIn-1, with its kid
    /// only. Public keys only.
    /// <para>EMPTY until launch step L1 adds them (spec §9.2), so until then a build without the development key accepts
    /// no license, by design. At L1 the owner makes both keys with the website's scripts/licensing/make-signing-key.mjs
    /// --encrypt: fs-2026-1's public key comes from its license-signing-fs-2026-1.public.txt, and fs-2027-1's from the
    /// license-signing-fs-2027-1.public.txt made on the separate Mac that keeps the spare (spec §3.9a; only that file
    /// leaves the Mac). The same two keys go into the website's lib/licensing/trustedKeys.ts.</para>
    /// <para>The fingerprint drill (L1 step 4) must pass before any release: the fingerprints a Release build's
    /// "fslicense trust" prints (first line FS-LICENSE-KEYS=production) must equal what the website's
    /// scripts/licensing/trusted-keys.ts prints, the printout made with fs-2026-1 and the spare's record sheet, for both
    /// kids. Any difference stops the launch.</para>
    /// For example:
    /// <code>private static IEnumerable&lt;TrustedKey&gt; ProductionKeys() =>
    /// [
    ///     TrustedKey.Production("fs-2026-1", "&lt;SubjectPublicKeyInfo, base64&gt;"),
    ///     TrustedKey.Production("fs-2027-1", "&lt;SubjectPublicKeyInfo, base64&gt;"),
    /// ];</code>
    /// </summary>
    private static IEnumerable<TrustedKey> ProductionKeys() => [];
}
