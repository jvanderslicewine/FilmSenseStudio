#nullable disable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using FilmSenseStudio.Data;

namespace FilmSenseStudio.Analysis;

/// <summary>
/// Serializes measured/simulated datasets to the Film Sense text formats the app re-opens: single-angle
/// ellipsometry (LED lineshapes + depol), dynamic time series, and maps.
/// </summary>
internal static class DataWriter
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    /// <summary>
    /// Single-angle Film Sense data file (Film_Sense_Data): LED lineshapes + N/C/S/degPol. Uses the
    /// first angle of incidence (the FS-1 instrument is single-angle).
    /// </summary>
    public static string ToFilmSenseData(EllipsometryData d)
    {
        if (d == null || d.Wavelengths.Length == 0)
            throw new InvalidOperationException("No ellipsometry data to save.");

        int nw = d.Wavelengths.Length;
        double aoi = d.AnglesOfIncidence.Count > 0 ? d.AnglesOfIncidence[0] : 65.0;
        var n = d.N.Count > 0 ? d.N[0] : new double[nw];
        var c = d.C.Count > 0 ? d.C[0] : new double[nw];
        var s = d.S.Count > 0 ? d.S[0] : new double[nw];
        var depol = d.Depolarization.Count > 0 ? d.Depolarization[0] : new double[nw];

        // a zone-averaged measurement's angle is written negative, as the instrument writes it
        var sb = new StringBuilder();
        sb.AppendLine("Film_Sense_Data");
        sb.Append(nw.ToString(Inv)).Append('\t').Append('1').Append('\t')
          .Append((d.ZoneAveraged == true ? -aoi : aoi).ToString("0.0##", Inv)).AppendLine();

        bool hasLs = d.LedLineshapes != null && d.LedLineshapes.Count == nw;
        for (int i = 0; i < nw; i++)
        {
            if (hasLs)
            {
                var ls = d.LedLineshapes[i];
                sb.Append(F(ls.P)).Append('\t').Append(F(ls.W)).Append('\t')
                  .Append(F(ls.E_L)).Append('\t').Append(F(ls.E_R)).Append('\t')
                  .Append(F(ls.E_L2)).Append('\t').Append(F(ls.E_R2)).Append('\t')
                  .Append(F(ls.S)).AppendLine();
            }
            else
            {
                // Wavelength + zero width: parses to a monochromatic LED (no spectral correction).
                sb.Append(F(d.Wavelengths[i])).Append('\t').Append("0").AppendLine();
            }
        }

        for (int i = 0; i < nw; i++)
        {
            double degPol = 1.0 - (i < depol.Length ? depol[i] : 0.0);
            sb.Append(F6(n[i])).Append('\t').Append(F6(c[i])).Append('\t')
              .Append(F6(s[i])).Append('\t').Append(F6(degPol)).AppendLine();
        }

        return sb.ToString();
    }

    /// <summary>
    /// Real-instrument dynamic time-series file (Film_Sense_Dyn_Data): LED lineshapes, a column-description
    /// header, then one row per time point holding time + (N,C,S,P,Int) per wavelength + scalar channels +
    /// model parameters. Mirrors the layout <see cref="FsDataParser.ParseDynamicTimeSeriesAllPoints"/> reads:
    /// the file stores TIME IN MINUTES (parser ×60 → seconds) and the polarization column as the
    /// degree-of-polarization P (parser stores Depolarization = 1 - P).
    /// </summary>
    public static string WriteDynamic(EllipsometryData d)
    {
        if (d == null || d.Wavelengths.Length == 0)
            throw new InvalidOperationException("No dynamic ellipsometry data to save.");

        int nw = d.Wavelengths.Length;
        int npts = d.DynamicTimes?.Length ?? 0;
        double aoi = d.AnglesOfIncidence.Count > 0 ? d.AnglesOfIncidence[0] : 65.0;

        // Scalar/model-parameter channels in their dictionary order (parser reads them by header name).
        var scalarNames = d.DynamicScalars != null ? new List<string>(d.DynamicScalars.Keys) : new List<string>();
        var paramNames = d.DynamicModelParams != null ? new List<string>(d.DynamicModelParams.Keys) : new List<string>();
        int nParms = paramNames.Count;

        var sb = new StringBuilder();
        sb.Append("Film_Sense_Dyn_Data").Append('\n');
        sb.Append(nw.ToString(Inv)).Append('\t').Append(npts.ToString(Inv)).Append('\t')
          .Append(F(d.ZoneAveraged == true ? -aoi : aoi)).Append('\t').Append(nParms.ToString(Inv)).Append('\n');

        // LED-lineshape rows (7 cols): P W E_L E_R E_L2 E_R2 S. Fallback: peak-nm + zeros (like ToFilmSenseData).
        bool hasLs = d.LedLineshapes != null && d.LedLineshapes.Count == nw;
        for (int k = 0; k < nw; k++)
        {
            if (hasLs)
            {
                var ls = d.LedLineshapes[k];
                sb.Append(F(ls.P)).Append('\t').Append(F(ls.W)).Append('\t')
                  .Append(F(ls.E_L)).Append('\t').Append(F(ls.E_R)).Append('\t')
                  .Append(F(ls.E_L2)).Append('\t').Append(F(ls.E_R2)).Append('\t')
                  .Append(F(ls.S)).Append('\n');
            }
            else
            {
                sb.Append(F(d.Wavelengths[k])).Append('\t').Append('0').Append('\t').Append('0').Append('\t')
                  .Append('0').Append('\t').Append('0').Append('\t').Append('0').Append('\t').Append('0').Append('\n');
            }
        }

        // Column-description header (REQUIRED): Time, then L{wl}_{N|C|S|P|I} grouped per wavelength (in order),
        // then scalar names, then model-parameter keys. Per-wavelength grouping in wavelength order guarantees
        // the parser maps LED groups to lineshape wavelengths correctly (BuildColumnLayout).
        sb.Append("Time(s)");   // seconds, like the instrument's files; the label tells this from the older minute files
        for (int k = 0; k < nw; k++)
        {
            string wl = d.Wavelengths[k].ToString("0", Inv);
            sb.Append('\t').Append('L').Append(wl).Append("_N")
              .Append('\t').Append('L').Append(wl).Append("_C")
              .Append('\t').Append('L').Append(wl).Append("_S")
              .Append('\t').Append('L').Append(wl).Append("_P")
              .Append('\t').Append('L').Append(wl).Append("_I");
        }
        foreach (var name in scalarNames) sb.Append('\t').Append(name);
        foreach (var name in paramNames) sb.Append('\t').Append(name);
        sb.Append('\n');

        // Bounds-safe accessors: arrays may be ragged or shorter than the time count.
        double Cell(List<double[]> list, int t, int k)
            => list != null && t < list.Count && list[t] != null && k < list[t].Length ? list[t][k] : 0.0;
        double Scalar(string name, int t)
            => d.DynamicScalars != null && d.DynamicScalars.TryGetValue(name, out var a) && t < a.Length ? a[t] : 0.0;
        double Param(string name, int t)
            => d.DynamicModelParams != null && d.DynamicModelParams.TryGetValue(name, out var a) && t < a.Length ? a[t] : double.NaN;

        for (int t = 0; t < npts; t++)
        {
            sb.Append(F(d.DynamicTimes[t]));   // seconds
            for (int k = 0; k < nw; k++)
            {
                double p = 1.0 - Cell(d.Depolarization, t, k);   // emit degree-of-polarization P (= 1 - depol)
                double inten = d.Intensity != null ? Cell(d.Intensity, t, k) : 0.0;
                sb.Append('\t').Append(F6(Cell(d.N, t, k)))
                  .Append('\t').Append(F6(Cell(d.C, t, k)))
                  .Append('\t').Append(F6(Cell(d.S, t, k)))
                  .Append('\t').Append(F6(p))
                  .Append('\t').Append(F(inten));
            }
            foreach (var name in scalarNames) sb.Append('\t').Append(F(Scalar(name, t)));
            foreach (var name in paramNames) sb.Append('\t').Append(F(Param(name, t)));
            sb.Append('\n');
        }

        return sb.ToString();
    }

    /// <summary>
    /// Film Sense mapping file (Film_Sense_TranslationData), laid out as the instrument writes it (FS-1
    /// SingMeas.cpp) so the instrument and <see cref="FsMapDataParser"/> both read it: header, LED lineshapes,
    /// one row per point (X Y AlignX AlignY AvgInt, then N C S P Int per wavelength, then the parameters),
    /// the parameter names, and the info line. CR LF line ends.
    /// </summary>
    public static string WriteMap(MapData map)
    {
        if (map == null || map.Wavelengths.Length == 0 || map.Points.Count == 0)
            throw new InvalidOperationException("No map data to save.");

        int nw = map.Wavelengths.Length, np = map.ParamNames.Count;
        const string Nl = "\r\n";
        var sb = new StringBuilder("Film_Sense_TranslationData");
        sb.Append(Nl).Append(nw.ToString(Inv)).Append('\t').Append(map.Points.Count.ToString(Inv)).Append('\t')
          .Append((map.ZoneAveraged ? -map.NominalAOI : map.NominalAOI).ToString("0.000", Inv)).Append('\t')
          .Append(np.ToString(Inv)).Append('\t')
          .Append(map.SubstrateShape == MapSubstrateShape.Rectangle ? '1' : '0').Append('\t')
          .Append(map.PatternType.ToString(Inv)).Append('\t')
          .Append(F6(map.XSize)).Append('\t').Append(F6(map.YSize)).Append('\t')
          .Append(map.ShowContour ? '1' : '0');

        bool hasLs = map.LedLineshapes != null && map.LedLineshapes.Count == nw;
        for (int i = 0; i < nw; i++)
        {
            sb.Append(Nl);
            if (hasLs)
            {
                var ls = map.LedLineshapes[i];
                sb.Append(F(ls.P)).Append('\t').Append(F(ls.W)).Append('\t')
                  .Append(F(ls.E_L)).Append('\t').Append(F(ls.E_R)).Append('\t')
                  .Append(F(ls.E_L2)).Append('\t').Append(F(ls.E_R2)).Append('\t')
                  .Append(F(ls.S));
            }
            else
            {
                sb.Append(F(map.Wavelengths[i])).Append("\t0");
            }
        }

        static double At(double[] a, int i) => a != null && i < a.Length ? a[i] : 0.0;
        foreach (var p in map.Points)
        {
            sb.Append(Nl).Append(p.X.ToString("0.000", Inv)).Append('\t').Append(p.Y.ToString("0.000", Inv)).Append('\t')
              .Append(p.AlignX.ToString("0.000", Inv)).Append('\t').Append(p.AlignY.ToString("0.000", Inv)).Append('\t')
              .Append(p.AvgIntensity.ToString("0.0000", Inv));
            for (int i = 0; i < nw; i++)
                sb.Append('\t').Append(At(p.N, i).ToString("0.00000", Inv))
                  .Append('\t').Append(At(p.C, i).ToString("0.00000", Inv))
                  .Append('\t').Append(At(p.S, i).ToString("0.00000", Inv))
                  .Append('\t').Append(At(p.DegPol, i).ToString("0.00000", Inv))
                  .Append('\t').Append(At(p.Intensity, i).ToString("0.0000", Inv));
            for (int k = 0; k < np; k++)
                sb.Append('\t').Append(F6(k < p.ParamValues.Length ? p.ParamValues[k] : double.NaN));
        }
        foreach (var name in map.ParamNames) sb.Append(Nl).Append(name);
        if (!string.IsNullOrWhiteSpace(map.Info)) sb.Append(Nl).Append(map.Info.Trim());
        return sb.ToString();
    }


    private static string F(double v) => v.ToString("0.######", Inv);

    private static string F6(double v) => v.ToString("0.000000", Inv);
}
