using System.Security.Cryptography;

namespace FilmSense.Licensing;

/// <summary>
/// A license-signing public key this build trusts, bound to the formats it may verify (licensing spec §3.3).
/// </summary>
internal sealed class TrustedKey
{
    private const string P256Oid = "1.2.840.10045.3.1.7";
    private readonly byte[] _spki;

    /// <param name="kid">The key id envelopes name it by ("fs-2026-1").</param>
    /// <param name="publicKey">SubjectPublicKeyInfo (P-256), base64.</param>
    /// <param name="formats">The formats it verifies when the envelope names its kid.</param>
    /// <param name="kidlessFormats">The formats it verifies when the envelope has no kid (only "dev-1": License-1).</param>
    public TrustedKey(string kid, string publicKey, IEnumerable<string> formats, IEnumerable<string>? kidlessFormats = null)
    {
        if (string.IsNullOrEmpty(kid)) throw new ArgumentException("A trusted key needs a kid.", nameof(kid));
        Kid = kid;
        PublicKey = publicKey;
        _spki = Convert.FromBase64String(publicKey);
        using (var ec = ECDsa.Create())
        {
            ec.ImportSubjectPublicKeyInfo(_spki, out int read);
            if (read != _spki.Length || !IsP256(ec)) throw new ArgumentException($"Key \"{kid}\" is not a P-256 public key.", nameof(publicKey));
        }
        Formats = new HashSet<string>(formats, StringComparer.Ordinal);
        KidlessFormats = new HashSet<string>(kidlessFormats ?? [], StringComparer.Ordinal);
    }

    /// <summary>A production key: License-2 and CheckIn-1, with its kid only.</summary>
    public static TrustedKey Production(string kid, string publicKey) =>
        new(kid, publicKey, [LicenseFormats.License2, LicenseFormats.CheckIn1]);

    public string Kid { get; }
    /// <summary>SubjectPublicKeyInfo (P-256), base64.</summary>
    public string PublicKey { get; }
    public IReadOnlySet<string> Formats { get; }
    public IReadOnlySet<string> KidlessFormats { get; }

    /// <summary>ECDSA P-256 / SHA-256 over the exact payload bytes, with a 64-byte IEEE P1363 (r‖s) signature; any other
    /// length (DER included) is refused.</summary>
    public bool Verify(ReadOnlySpan<byte> payload, ReadOnlySpan<byte> signature)
    {
        if (signature.Length != 64) return false;
        try
        {
            using var ec = ECDsa.Create();
            ec.ImportSubjectPublicKeyInfo(_spki, out _);
            return ec.VerifyData(payload, signature, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        }
        catch (CryptographicException) { return false; }
    }

    private static bool IsP256(ECDsa ec)
    {
        if (ec.KeySize != 256) return false;
        var oid = ec.ExportParameters(false).Curve.Oid;
        return oid?.Value == P256Oid || oid?.FriendlyName is "nistP256" or "ECDSA_P256";
    }
}

/// <summary>
/// The license-signing keys this build trusts (licensing spec §3.3, §8.2): the production keys
/// (LicenseTrust.Production.cs, always compiled) and, only in builds with FilmSenseLicenseKeys=dev (Debug by default;
/// see Directory.Build.targets), the internal development key "dev-1" (LicenseTrust.Dev.cs, under FS_LICENSE_DEV_KEY).
/// The website keeps the same table, public keys only, in lib/licensing/trustedKeys.ts.
/// </summary>
internal static partial class LicenseTrust
{
#if FS_LICENSE_DEV_KEY
    /// <summary>"dev" when this build trusts the development key, else "production".</summary>
    public const string KeySet = "dev";
#else
    /// <summary>"dev" when this build trusts the development key, else "production".</summary>
    public const string KeySet = "production";
#endif

    /// <summary>The marker every build carries, for status output and the release gates:
    /// "FS-LICENSE-KEYS=dev" or "FS-LICENSE-KEYS=production".</summary>
    public const string BuildMarker = "FS-LICENSE-KEYS=" + KeySet;

    private static readonly IReadOnlyList<TrustedKey> Compiled = Checked(CompiledKeyList());
    private static IReadOnlyList<TrustedKey>? _testKeys;

    /// <summary>The keys in use: the compiled ones, or the ones a test installed with <see cref="UseForTesting"/>.</summary>
    public static IReadOnlyList<TrustedKey> Keys => Volatile.Read(ref _testKeys) ?? Compiled;

    /// <summary>The keys compiled into this build.</summary>
    public static IReadOnlyList<TrustedKey> CompiledKeys => Compiled;

    /// <summary>The trusted key ids, sent to the server as "kids" so it signs with a key this build knows.</summary>
    public static IReadOnlyList<string> Kids => Keys.Select(k => k.Kid).ToArray();

    /// <summary>The trusted key named <paramref name="kid"/> (exact, case-sensitive); null when there is none.</summary>
    public static TrustedKey? Find(string kid) => Keys.FirstOrDefault(k => string.Equals(k.Kid, kid, StringComparison.Ordinal));

    /// <summary>
    /// What `fslicense trust` and `filmsense license trust` print (spec §8.2), one line each: the build marker, then each
    /// compiled key as "&lt;kid&gt;: &lt;formats&gt;" (a key that also verifies kid-less files adds "; without a kid:
    /// &lt;formats&gt;"), with the line "  SHA-256 fingerprint of the SubjectPublicKeyInfo: &lt;lowercase hex&gt;" under it,
    /// worded and valued as the website's make-signing-key.mjs prints it (the fingerprint drill, spec §3.9a).
    /// </summary>
    public static IReadOnlyList<string> Describe()
    {
        var lines = new List<string> { BuildMarker };
        foreach (var k in CompiledKeys)
        {
            lines.Add($"{k.Kid}: {string.Join(", ", k.Formats)}" +
                      (k.KidlessFormats.Count > 0 ? $"; without a kid: {string.Join(", ", k.KidlessFormats)}" : ""));
            lines.Add("  SHA-256 fingerprint of the SubjectPublicKeyInfo: " +
                      Convert.ToHexStringLower(SHA256.HashData(Convert.FromBase64String(k.PublicKey))));
        }
        return lines;
    }

    /// <summary>Trusts only <paramref name="keys"/> (tests and fixtures with throwaway keys) until the returned scope is
    /// disposed; the compiled keys come back then. Product code never calls this.</summary>
    internal static IDisposable UseForTesting(IEnumerable<TrustedKey> keys)
    {
        var previous = Interlocked.Exchange(ref _testKeys, Checked(keys.ToList()));
        return new Restore(previous);
    }

    private sealed class Restore(IReadOnlyList<TrustedKey>? previous) : IDisposable
    {
        private int _done;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) == 0) Volatile.Write(ref _testKeys, previous);
        }
    }

    private static List<TrustedKey> CompiledKeyList()
    {
        var keys = new List<TrustedKey>(ProductionKeys());
        AddDevKeys(keys);
        return keys;
    }

    /// <summary>Adds "dev-1"; implemented only when FS_LICENSE_DEV_KEY is defined (LicenseTrust.Dev.cs), otherwise the
    /// call is compiled away and the key is not in the assembly at all.</summary>
    static partial void AddDevKeys(List<TrustedKey> keys);

    private static IReadOnlyList<TrustedKey> Checked(List<TrustedKey> keys)
    {
        var duplicate = keys.GroupBy(k => k.Kid, StringComparer.Ordinal).FirstOrDefault(g => g.Count() > 1);
        if (duplicate != null) throw new ArgumentException($"Key id \"{duplicate.Key}\" is trusted twice.");
        return keys.AsReadOnly();
    }
}
