#nullable disable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using FilmSenseStudio.Data;

namespace FilmSenseStudio.Analysis;

/// <summary>
/// Builds an <see cref="EllipsometryData"/> dataset IN MEMORY from a live dynamic stream snapshot
/// (the per-parameter time series accumulated by <c>DynamicSeries</c>), so the Analysis window never
/// has to round-trip through the instrument's "Save External" file - which on the FS-8 comes back as
/// unparseable BINARY (<c>Film_Sense_Dyn_Bin_Data</c>).
/// <para>
/// The live stream sends per-wavelength Psi and Delta in DEGREES named "{LED} {channel}" (a SPACE,
/// e.g. "IR950 Psi"), plus scalars (AlignX/AlignY/AveInt). A saved .txt file instead uses
/// "{LED}_{N|C|S|P|I}" (an underscore) - both are handled by splitting on the LAST space/underscore
/// and treating the trailing token as the channel. Psi/Delta are converted to N/C/S by the standard
/// definitions; N/C/S names are used directly.
/// </para>
/// </summary>
public static class DynamicDataBuilder
{
    /// <summary>Scalar (non-per-wavelength) channels recognised in a live stream.</summary>
    private static readonly HashSet<string> KnownScalarNames =
        new(StringComparer.OrdinalIgnoreCase) { "AlignX", "AlignY", "AveInt", "AvgInt", "Temp", "TempSrc" };

    /// <summary>A per-wavelength channel parsed from a stream parameter name.</summary>
    private enum ChannelKind { Psi, Delta, N, C, S, P, I, None }

    /// <summary>One classified stream parameter: a per-wavelength channel, a scalar, or ignored.</summary>
    private readonly struct ParsedName
    {
        public ParsedName(string raw, string led, ChannelKind channel, bool isScalar)
        { Raw = raw; Led = led; Channel = channel; IsScalar = isScalar; }

        public string Raw { get; }
        public string Led { get; }              // LED label (per-wavelength channels only)
        public ChannelKind Channel { get; }     // per-wavelength channel
        public bool IsScalar { get; }           // scalar (AlignX/AlignY/AveInt/Temp/...)
    }

    /// <summary>
    /// Builds an <see cref="EllipsometryData"/> from a stream snapshot.
    /// </summary>
    /// <param name="snapshot">Times (seconds) and each parameter's value array (aligned to Times).</param>
    /// <param name="wavelengths">Exact measurement wavelengths (nm) in LED-group order; null/empty -> parse
    /// trailing digits from each LED label.</param>
    /// <param name="lineshapes">LED lineshapes parallel to <paramref name="wavelengths"/>; may be null.</param>
    /// <param name="nominalAoi">Nominal angle of incidence (deg).</param>
    /// <param name="latestPointOnly">When true, emit only the last time point's spectrum (live fitting of the
    /// current point); otherwise emit the full time series (point-selection/analysis after Stop).</param>
    public static EllipsometryData BuildFromSnapshot(
        (double[] Times, Dictionary<string, double[]> Values) snapshot,
        double[] wavelengths,
        List<LedLineshape> lineshapes,
        double nominalAoi,
        bool latestPointOnly)
    {
        var times = snapshot.Times ?? Array.Empty<double>();
        var values = snapshot.Values ?? new Dictionary<string, double[]>();
        if (times.Length == 0) return null;

        // Classify every streamed parameter and collect the LED labels in first-appearance order.
        var parsed = new Dictionary<string, ParsedName>(values.Count, StringComparer.OrdinalIgnoreCase);
        var ledOrder = new List<string>();
        var scalarNames = new List<string>();
        var otherNames = new List<string>();   // non-channel, non-scalar names (model-fit params etc.)
        foreach (var name in values.Keys)
        {
            var pn = ClassifyName(name);
            parsed[name] = pn;
            if (pn.IsScalar)
            {
                scalarNames.Add(name);
            }
            else if (pn.Channel != ChannelKind.None)
            {
                if (!ledOrder.Any(l => l.Equals(pn.Led, StringComparison.OrdinalIgnoreCase)))
                    ledOrder.Add(pn.Led);
            }
            else if (!(name ?? string.Empty).Trim().Equals("Time", StringComparison.OrdinalIgnoreCase))
            {
                otherNames.Add(name);   // e.g. Thickness#1 / Fit_Diff: kept as plottable time-series below
            }
        }

        int numWvls = ledOrder.Count;
        if (numWvls == 0)
        {
            // No per-wavelength ellipsometric channel in the stream. This happens for a MODEL-DRIVEN run
            // (the instrument streams fitted model parameters + scalars instead of Psi/Delta — per FS-API,
            // Psi/Delta are emitted only when the model is '(none)') or a stream whose channel names we do
            // not recognise. For the LIVE current-point path keep returning null (live fitting needs a
            // spectrum); for the post-Stop FULL series, build a scalars-only dataset so the captured
            // parameter/scalar time-series still load and plot on the Dynamic tab, instead of being
            // discarded with a misleading "no data" error.
            if (latestPointOnly || values.Count == 0) return null;
            return BuildScalarsOnly(times, values, scalarNames, otherNames, nominalAoi);
        }

        // Map LED label[k] -> wavelengths[k]. Prefer the exact values from a single measurement;
        // otherwise parse trailing digits from the label (e.g. "IR950" -> 950).
        var wls = new double[numWvls];
        bool haveExact = wavelengths != null && wavelengths.Length >= numWvls;
        for (int k = 0; k < numWvls; k++)
            wls[k] = haveExact ? wavelengths[k] : ParseLabelNm(ledOrder[k]);

        var ledIndex = new Dictionary<string, int>(numWvls, StringComparer.OrdinalIgnoreCase);
        for (int k = 0; k < numWvls; k++) ledIndex[ledOrder[k]] = k;

        // Trim lineshapes to the wavelength count (only valid when they correspond 1:1).
        List<LedLineshape> ls = (lineshapes != null && lineshapes.Count == numWvls) ? lineshapes : null;

        int first = latestPointOnly ? times.Length - 1 : 0;
        int pointCount = times.Length - first;

        var nL = new List<double[]>(pointCount); var cL = new List<double[]>(pointCount); var sL = new List<double[]>(pointCount);
        var depolL = new List<double[]>(pointCount); var psiL = new List<double[]>(pointCount); var deltaL = new List<double[]>(pointCount);
        var intL = new List<double[]>(pointCount);
        var scalars = new Dictionary<string, double[]>(scalarNames.Count, StringComparer.OrdinalIgnoreCase);

        // Whether each LED group carries Psi/Delta (convert) or N/C/S (use directly). Determined by the
        // channels actually present; mixed inputs are handled per channel below.
        for (int ti = first; ti < times.Length; ti++)
        {
            var n = new double[numWvls]; var c = new double[numWvls]; var s = new double[numWvls];
            var depol = new double[numWvls]; var inten = new double[numWvls];
            var psiDeg = new double[numWvls]; var deltaDeg = new double[numWvls];
            var hasPsi = new bool[numWvls]; var hasNcs = new bool[numWvls];

            foreach (var kv in values)
            {
                var pn = parsed[kv.Key];
                if (pn.IsScalar || pn.Channel == ChannelKind.None) continue;
                if (!ledIndex.TryGetValue(pn.Led, out int w)) continue;

                double v = ValueAt(kv.Value, ti);
                // The instrument streams a value for every LED even when a wavelength was NOT acquired
                // (e.g. a Fast-Mode scan of a subset, or short-wavelength LEDs not yet warmed up); those
                // come through as NaN. Only mark a channel present when the value is finite, so an
                // un-acquired wavelength is never converted into NaN N/C/S (which would corrupt the plot,
                // the fit, and the statistics). Such wavelengths keep their default 0 and read as no data.
                bool ok = !double.IsNaN(v) && !double.IsInfinity(v);
                switch (pn.Channel)
                {
                    case ChannelKind.Psi: if (ok) { psiDeg[w] = v; hasPsi[w] = true; } break;
                    case ChannelKind.Delta: if (ok) { deltaDeg[w] = v; hasPsi[w] = true; } break;
                    case ChannelKind.N: if (ok) { n[w] = v; hasNcs[w] = true; } break;
                    case ChannelKind.C: if (ok) { c[w] = v; hasNcs[w] = true; } break;
                    case ChannelKind.S: if (ok) { s[w] = v; hasNcs[w] = true; } break;
                    case ChannelKind.P: if (ok) depol[w] = 1.0 - v; break;   // P = degree of polarization
                    case ChannelKind.I: if (ok) inten[w] = v; break;
                }
            }

            // Convert Psi/Delta (degrees) -> N/C/S where N/C/S weren't streamed directly
            // (N = cos(2psi); C = sin(2psi)cos(delta); S = sin(2psi)sin(delta)).
            for (int w = 0; w < numWvls; w++)
            {
                if (hasNcs[w]) continue;
                if (!hasPsi[w]) continue;
                double psiR = psiDeg[w] * Math.PI / 180.0;
                double deltaR = deltaDeg[w] * Math.PI / 180.0;
                n[w] = Math.Cos(2 * psiR);
                double sin2psi = Math.Sin(2 * psiR);
                c[w] = sin2psi * Math.Cos(deltaR);
                s[w] = sin2psi * Math.Sin(deltaR);
            }

            FsDataParser.DerivePsiDelta(n, c, s, out var psi, out var delta);
            nL.Add(n); cL.Add(c); sL.Add(s); depolL.Add(depol); intL.Add(inten); psiL.Add(psi); deltaL.Add(delta);
        }

        var data = new EllipsometryData
        {
            Wavelengths = wls,
            AnglesOfIncidence = new List<double> { nominalAoi },
            SelectedAngles = new List<double> { nominalAoi },
            Psi = psiL, Delta = deltaL, N = nL, C = cL, S = sL, Depolarization = depolL,
            Intensity = intL,
            LedLineshapes = ls,
        };

        if (!latestPointOnly)
        {
            var pointTimes = new double[pointCount];
            Array.Copy(times, first, pointTimes, 0, pointCount);
            data.DynamicTimes = pointTimes;

            foreach (var name in scalarNames)
            {
                var src = values[name];
                var arr = new double[pointCount];
                for (int ti = 0; ti < pointCount; ti++) arr[ti] = ValueAt(src, first + ti);
                scalars[name] = arr;
            }
            data.DynamicScalars = scalars;
        }

        return data;
    }

    /// <summary>
    /// Builds a scalars-only dynamic dataset (no per-wavelength spectrum) from a stream that carried no
    /// ellipsometric channels: empty <see cref="EllipsometryData.Wavelengths"/> and empty per-time
    /// Psi/Delta/N/C/S arrays, but a populated <see cref="EllipsometryData.DynamicTimes"/> and
    /// <see cref="EllipsometryData.DynamicScalars"/> (the hardware scalars plus any model-fit parameter
    /// time-series). Lets a model-driven / Fast-Mode run still load and plot its parameter trends.
    /// </summary>
    private static EllipsometryData BuildScalarsOnly(
        double[] times, Dictionary<string, double[]> values,
        List<string> scalarNames, List<string> otherNames, double nominalAoi)
    {
        int n = times.Length;
        List<double[]> Empties()
        {
            var list = new List<double[]>(n);
            for (int i = 0; i < n; i++) list.Add(Array.Empty<double>());
            return list;
        }

        var scalars = new Dictionary<string, double[]>(StringComparer.OrdinalIgnoreCase);
        void Fold(string name)
        {
            if (string.IsNullOrEmpty(name) || scalars.ContainsKey(name) || !values.TryGetValue(name, out var src)) return;
            var arr = new double[n];
            for (int i = 0; i < n; i++) arr[i] = ValueAt(src, i);
            scalars[name] = arr;
        }
        foreach (var s in scalarNames) Fold(s);
        foreach (var o in otherNames) Fold(o);

        return new EllipsometryData
        {
            Wavelengths = Array.Empty<double>(),
            AnglesOfIncidence = new List<double> { nominalAoi },
            SelectedAngles = new List<double> { nominalAoi },
            Psi = Empties(), Delta = Empties(), N = Empties(), C = Empties(), S = Empties(),
            Depolarization = Empties(), Intensity = Empties(),
            LedLineshapes = null,
            DynamicTimes = (double[])times.Clone(),
            DynamicScalars = scalars,
        };
    }

    /// <summary>Reads value[index], or NaN when the array is shorter than the time grid.</summary>
    private static double ValueAt(double[] arr, int index)
        => arr != null && index >= 0 && index < arr.Length ? arr[index] : double.NaN;

    /// <summary>
    /// Splits a stream parameter name on the LAST space or underscore: the trailing token is the channel
    /// (Psi/Delta/N/C/S/P/I/Int, case-insensitive), the leading part is the LED label. Names that match a
    /// known scalar are scalars; everything else is ignored.
    /// </summary>
    private static ParsedName ClassifyName(string name)
    {
        string trimmed = (name ?? string.Empty).Trim();
        if (KnownScalarNames.Contains(trimmed))
            return new ParsedName(trimmed, null, ChannelKind.None, isScalar: true);

        int split = Math.Max(trimmed.LastIndexOf(' '), trimmed.LastIndexOf('_'));
        if (split > 0 && split < trimmed.Length - 1)
        {
            string led = trimmed.Substring(0, split).Trim();
            string chanToken = trimmed.Substring(split + 1).Trim();
            var chan = ParseChannel(chanToken);
            if (chan != ChannelKind.None && led.Length > 0)
                return new ParsedName(trimmed, led, chan, isScalar: false);
        }

        return new ParsedName(trimmed, null, ChannelKind.None, isScalar: false);
    }

    /// <summary>Maps a channel token to a <see cref="ChannelKind"/> (single-letter N/C/S/P/I or Psi/Delta/Int).</summary>
    private static ChannelKind ParseChannel(string token)
    {
        if (string.IsNullOrEmpty(token)) return ChannelKind.None;
        if (token.Equals("Psi", StringComparison.OrdinalIgnoreCase)) return ChannelKind.Psi;
        if (token.Equals("Delta", StringComparison.OrdinalIgnoreCase)) return ChannelKind.Delta;
        if (token.Equals("Int", StringComparison.OrdinalIgnoreCase)) return ChannelKind.I;
        if (token.Length == 1)
        {
            switch (char.ToUpperInvariant(token[0]))
            {
                case 'N': return ChannelKind.N;
                case 'C': return ChannelKind.C;
                case 'S': return ChannelKind.S;
                case 'P': return ChannelKind.P;
                case 'I': return ChannelKind.I;
            }
        }

        return ChannelKind.None;
    }

    /// <summary>
    /// The FS-1's colour-word LED labels (WtApp.cpp LEDcolors: "UV", "Violet", "Blue", "Green", "Yellow", "Red") at their
    /// nominal peaks (FsLedDefaults.Fs8Table; Violet ~405 nm). Labels with digits ("IR735", "UV280") carry their own.
    /// </summary>
    private static readonly Dictionary<string, double> NominalLedNm = new(StringComparer.OrdinalIgnoreCase)
    {
        ["UV"] = 368.64, ["Violet"] = 405.0, ["Blue"] = 450.78, ["Green"] = 519.63, ["Yellow"] = 593.75, ["Red"] = 656.19,
    };

    /// <summary>Parses the trailing run of digits from an LED label (e.g. "IR950" -> 950), or a colour word's nominal
    /// peak ("Blue" -> 450.78); NaN if neither.</summary>
    private static double ParseLabelNm(string label)
    {
        if (string.IsNullOrEmpty(label)) return double.NaN;
        int end = label.Length;
        int start = end;
        while (start > 0 && char.IsDigit(label[start - 1])) start--;
        if (start >= end) return NominalLedNm.TryGetValue(label.Trim(), out double nominal) ? nominal : double.NaN;
        return int.TryParse(label.Substring(start, end - start), NumberStyles.Integer, CultureInfo.InvariantCulture, out int nm)
            ? nm
            : double.NaN;
    }
}
