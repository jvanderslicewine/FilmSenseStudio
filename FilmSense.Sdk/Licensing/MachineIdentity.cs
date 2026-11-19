namespace FilmSense.Sdk.Licensing;

/// <summary>
/// A stable, anonymous identifier of this computer for licenses bound to it ("FS-" + 20 hex digits). Derived from the
/// operating system's own machine ID (Windows: the installation's MachineGuid; macOS: the hardware UUID; Linux:
/// /etc/machine-id), hashed so the raw ID never leaves the computer.
/// </summary>
public static class MachineIdentity
{
    /// <summary>This computer's ID, e.g. "FS-3F9A0C51D2E47B8812AF".</summary>
    /// <remarks>Never throws: if the operating system's ID can't be read, this is the ID made from the computer's name
    /// until a later read succeeds.</remarks>
    public static string Current =>
        FilmSense.Licensing.MachineIdentity.Current ?? FilmSense.Licensing.MachineIdentity.FromRaw("");
}
