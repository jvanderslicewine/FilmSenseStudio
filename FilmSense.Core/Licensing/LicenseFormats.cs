namespace FilmSense.Licensing;

/// <summary>
/// The document formats of Film Sense licensing (licensing spec §3.1). A format name is matched exactly and
/// case-sensitively; every signed v2 document repeats its format as the first payload field "fmt".
/// </summary>
internal static class LicenseFormats
{
    /// <summary>License from the internal tool: kid-less, verified only by "dev-1" in dev-key builds.</summary>
    public const string License1 = "FilmSense-License-1";
    /// <summary>License from the license server (.fslic), signed with a kid.</summary>
    public const string License2 = "FilmSense-License-2";
    /// <summary>The server's signed answer to a check-in.</summary>
    public const string CheckIn1 = "FilmSense-CheckIn-1";

    // client documents (§3.5) and local files (§8.6)
    public const string Activate1 = "FilmSense-Activate-1";
    public const string CheckInRequest1 = "FilmSense-CheckIn-Request-1";
    public const string Deactivation1 = "FilmSense-Deactivation-1";
    public const string LicenseRequest1 = "FilmSense-LicenseRequest-1";
    public const string Tombstones1 = "FilmSense-Tombstones-1";
    public const string LicenseState1 = "FilmSense-LicenseState-1";

    /// <summary>The formats a license file may have.</summary>
    public static readonly IReadOnlyList<string> LicenseFiles = [License1, License2];

    /// <summary>The format of a check-in response.</summary>
    public static readonly IReadOnlyList<string> CheckInResponses = [CheckIn1];

    /// <summary>Payload fields only a License-2 payload has, or ever had (v2 and v3): the License-1 refusal list of §3.3
    /// step 5. A v1 payload that carries any of them, even with a null value, or "fmt", is damaged, so a License-2 payload
    /// relabeled as License-1 can't lose its rules.</summary>
    public static readonly IReadOnlyList<string> V2OnlyFields =
        ["hardwareId", "instruments", "trial", "termEnds", "issuedAt", "leaseUntil", "activation", "replaces", "checkin", "nonce",
         "activationId", "dkh"];
}
