namespace FilmSense.Licensing;

internal static partial class LicenseTrust
{
    /// <summary>
    /// The production license-signing keys (licensing spec §3.3): "fs-2026-1", which signs from launch, and the spare
    /// "fs-2027-1", pre-loaded in every release, each verifying FilmSense-License-2 and FilmSense-CheckIn-1, with its kid
    /// only. Public keys only.
    /// <para>Added at launch step L1 (spec §9.2), 2026-12-09, copied from the website's lib/licensing/trustedKeys.ts
    /// (commit 99271c9), which must hold the same two keys. The owner made both with the website's
    /// scripts/licensing/make-signing-key.mjs --encrypt: fs-2026-1's public key from its
    /// license-signing-fs-2026-1.public.txt, and fs-2027-1's from the license-signing-fs-2027-1.public.txt made on the
    /// separate Mac that keeps the spare (spec §3.9a; only that file leaves the Mac).</para>
    /// <para>The fingerprint drill (L1 step 4) must pass before any release: the fingerprints a Release build's
    /// "fslicense trust" prints (first line FS-LICENSE-KEYS=production) must equal what the website's
    /// scripts/licensing/trusted-keys.ts prints, the printout made with fs-2026-1 and the spare's record sheet, for both
    /// kids. Any difference stops the launch.</para>
    /// </summary>
    private static IEnumerable<TrustedKey> ProductionKeys() =>
    [
        TrustedKey.Production("fs-2026-1",
            "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEWgt2CLpAf+Uyi+e5uCXj8ZeOvuBLi2c8oZRqce70fp/SRMG4SLiSBRQbDL/OEOjFRwe3rAtdPLSIB9aFAL+avw=="),
        TrustedKey.Production("fs-2027-1",
            "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEdP+xXoa+PiNgyGyhzUqE55QWAULPEu4DBk1v+/grU8eqEz2PWSKiuNzGiEOIqt3AHWXtkCyFH/VyCfhIi0wyTw=="),
    ];
}
