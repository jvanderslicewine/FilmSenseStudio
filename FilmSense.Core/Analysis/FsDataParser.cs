#nullable disable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using FilmSenseStudio.Data;

namespace FilmSenseStudio.Analysis;

/// <summary>
/// Parses Film Sense data files (Film_Sense_Data / Film_Sense_Dyn_Data) into
/// <see cref="EllipsometryData"/>.
/// </summary>
public static class FsDataParser
{
    private static readonly char[] Separators = { '\t', ' ' };

    public sealed class FsParseException : Exception
    {
        public FsParseException(string message) : base(message) { }
    }

    // First line of the real-instrument BINARY dynamic file (raw float matrix after an ASCII header).
    private const string BinaryDynamicMarker = "Film_Sense_Dyn_Bin_Data";

    /// <summary>Opens a Film Sense data file (supports multiple N/C/S datasets in one file).</summary>
    public static EllipsometryData Open(string filePath)
    {
        // Route the binary dynamic format (first line "Film_Sense_Dyn_Bin_Data") to the byte reader; its
        // raw float-matrix payload would be corrupted by the text line-splitter.
        if (IsBinaryDynamicFile(filePath))
            return OpenDynamicBinary(File.ReadAllBytes(filePath));
        return ParseWithDate(ReadLines(filePath));
    }

    /// <summary>Parses Film Sense data-file content from a string (e.g. bytes from "Save External").</summary>
    public static EllipsometryData OpenText(string content) => ParseWithDate(SplitLines(content));

    /// <summary>A Film Sense text file's lines; see <see cref="SplitLines"/>.</summary>
    public static string[] ReadLines(string filePath) => SplitLines(File.ReadAllText(filePath));

    /// <summary>
    /// Splits text into lines. Besides CR LF, LF and CR endings, CR CR LF counts as ONE line break: the Windows
    /// build of the FS-1 software (FS_Win) writes "\r\n" through a text-mode file, which stores it as "\r\r\n".
    /// Read as two breaks, every line would be followed by a blank one and the fixed-position headers would be
    /// misread. Like File.ReadAllLines, a final line break does not add an empty last line.
    /// </summary>
    public static string[] SplitLines(string text)
    {
        if (string.IsNullOrEmpty(text)) return Array.Empty<string>();
        text = text.Replace("\r\r\n", "\n").Replace("\r\n", "\n").Replace('\r', '\n');
        if (text.EndsWith('\n')) text = text[..^1];
        return text.Split('\n');
    }

    private static EllipsometryData ParseWithDate(string[] lines)
    {
        var data = ParseLines(lines);
        if (data != null) data.CollectedDate = FindCollectedDate(lines);
        return data;
    }

    /// <summary>
    /// The collection date from FS-1's footer line, "Model: ..., Date: yyyy-MM-dd HH:mm, Ver: ...,
    /// Temp: ..." (SingMeas.cpp SaveDataFile). Searched from the end, where the footer sits.
    /// </summary>
    private static DateTime? FindCollectedDate(string[] lines)
    {
        for (int i = lines.Length - 1; i >= 0; i--)
        {
            var m = System.Text.RegularExpressions.Regex.Match(lines[i], @"Date:\s*(\d{4}-\d{1,2}-\d{1,2}(?:\s+\d{1,2}:\d{2})?)");
            if (m.Success && DateTime.TryParse(m.Groups[1].Value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
                return d;
        }

        return null;
    }

    /// <summary>True when the bytes begin with the binary dynamic marker (peeks only the first line).</summary>
    public static bool IsBinaryDynamic(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < BinaryDynamicMarker.Length) return false;
        for (int i = 0; i < BinaryDynamicMarker.Length; i++)
            if (bytes[i] != (byte)BinaryDynamicMarker[i]) return false;
        return true;
    }

    /// <summary>True when the bytes begin with the binary dynamic marker.</summary>
    public static bool IsBinaryDynamic(byte[] bytes) => bytes != null && IsBinaryDynamic((ReadOnlySpan<byte>)bytes);

    private static bool IsBinaryDynamicFile(string filePath)
    {
        using var fs = File.OpenRead(filePath);
        Span<byte> buf = stackalloc byte[BinaryDynamicMarker.Length];
        int read = fs.Read(buf);
        return IsBinaryDynamic(buf.Slice(0, read));
    }

    private static EllipsometryData ParseLines(string[] lines)
    {
        if (lines.Length < 3)
            throw new FsParseException("File too short.");

        string token = lines[0].Trim();
        if (!token.StartsWith("Film_Sense_Data") && !token.StartsWith("Film_Sense_Dyn_Data"))
            throw new FsParseException($"Not a Film Sense data file. First line is: '{token}'");

        var headerParts = lines[1].Split(Separators, StringSplitOptions.RemoveEmptyEntries);
        if (headerParts.Length < 3)
            throw new FsParseException("Header line (line 2) has insufficient fields.");

        if (!int.TryParse(headerParts[0], out int numWavelengths) || numWavelengths < 1)
            throw new FsParseException("Invalid number of wavelengths on line 2.");

        int numDataSets = 1;
        if (headerParts.Length > 1) int.TryParse(headerParts[1], out numDataSets);
        if (numDataSets < 1) numDataSets = 1;

        double nominalAoi = 65.0;
        bool? zoneAveraged = null;
        if (headerParts.Length > 2 && double.TryParse(headerParts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out double parsedAoi))
        {
            nominalAoi = Math.Abs(parsedAoi);
            zoneAveraged = parsedAoi < 0;   // the instrument writes the angle negative for a zone-averaged measurement
        }

        int lineshapeStart = 2;
        int ncsStart = lineshapeStart + numWavelengths;
        if (lines.Length < ncsStart)
            throw new FsParseException($"File too short. Expected at least {ncsStart} lines for {numWavelengths} wavelength lineshapes.");

        var wavelengths = new double[numWavelengths];
        var ledLineshapes = ParseLineshapes(lines, lineshapeStart, numWavelengths, wavelengths);

        // Real-instrument dynamic files store a TIME SERIES after the lineshapes: a column-description
        // line, then one row per time point holding time + (N,C,S,P,Int)*wvls + AlignX,AlignY,AveInt,
        // Temp,TempSrc + model params. Load the FULL series (one spectrum per time point) so it can be
        // analyzed/picked over time. The app's own multi-dataset dynamic export (N/C/S blocks) falls through.
        if (token.StartsWith("Film_Sense_Dyn_Data") && TryDetectTimeSeries(lines, ncsStart, numWavelengths, out int tsDataStart))
        {
            var series = ParseDynamicTimeSeriesAllPoints(lines, tsDataStart, numWavelengths, nominalAoi, wavelengths, ledLineshapes);
            if (series != null) series.ZoneAveraged = zoneAveraged;
            return series;
        }

        if (lines.Length < ncsStart + numWavelengths)
            throw new FsParseException($"File too short. Expected at least {ncsStart + numWavelengths} lines for {numWavelengths} wavelengths.");

        EllipsometryData data = null;

        for (int ds = 0; ds < numDataSets; ds++)
        {
            int dsNcsStart = ncsStart + ds * numWavelengths;
            if (lines.Length < dsNcsStart + numWavelengths)
                break;

            ParseNcsBlock(lines, dsNcsStart, numWavelengths, out var nArr, out var cArr, out var sArr, out var depol, out var psiArr, out var deltaArr);

            if (ds == 0)
            {
                data = new EllipsometryData
                {
                    Wavelengths = wavelengths,
                    AnglesOfIncidence = new List<double> { nominalAoi },
                    SelectedAngles = new List<double> { nominalAoi },
                    Psi = new List<double[]> { psiArr },
                    Delta = new List<double[]> { deltaArr },
                    N = new List<double[]> { nArr },
                    C = new List<double[]> { cArr },
                    S = new List<double[]> { sArr },
                    Depolarization = new List<double[]> { depol },
                    LedLineshapes = ledLineshapes,
                    ZoneAveraged = zoneAveraged,
                };
            }
            else
            {
                data.Psi.Add(psiArr);
                data.Delta.Add(deltaArr);
                data.N.Add(nArr);
                data.C.Add(cArr);
                data.S.Add(sArr);
                data.Depolarization.Add(depol);
            }
        }

        return data;
    }

    /// <summary>Parses a single-dataset Film Sense file (used for multi-sample append).</summary>
    public static EllipsometryData ParseSingle(string filePath)
    {
        string[] lines = ReadLines(filePath);
        if (lines.Length < 3) return null;

        string token = lines[0].Trim();
        if (!token.StartsWith("Film_Sense_Data") && !token.StartsWith("Film_Sense_Dyn_Data"))
            return null;

        var headerParts = lines[1].Split(Separators, StringSplitOptions.RemoveEmptyEntries);
        if (headerParts.Length < 3) return null;
        if (!int.TryParse(headerParts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int numWavelengths) || numWavelengths < 1) return null;

        double nominalAoi = 65.0;
        bool? zoneAveraged = null;
        if (headerParts.Length > 2 && double.TryParse(headerParts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out double parsedAoi))
        {
            nominalAoi = Math.Abs(parsedAoi);
            zoneAveraged = parsedAoi < 0;   // as ParseLines
        }

        int lineshapeStart = 2;
        int ncsStart = lineshapeStart + numWavelengths;
        if (lines.Length < ncsStart) return null;

        var wavelengths = new double[numWavelengths];
        var ledLineshapes = ParseLineshapes(lines, lineshapeStart, numWavelengths, wavelengths);
        if (ledLineshapes == null) return null;

        // Dynamic time-series file: load the final time point's spectrum (see ParseLines).
        if (token.StartsWith("Film_Sense_Dyn_Data") && TryDetectTimeSeries(lines, ncsStart, numWavelengths, out int tsDataStart))
        {
            var last = ParseDynamicTimeSeriesLastPoint(lines, tsDataStart, numWavelengths, nominalAoi, wavelengths, ledLineshapes);
            if (last != null) last.ZoneAveraged = zoneAveraged;
            return last;
        }

        if (lines.Length < ncsStart + numWavelengths) return null;

        ParseNcsBlock(lines, ncsStart, numWavelengths, out var nArr, out var cArr, out var sArr, out var depol, out var psiArr, out var deltaArr);

        return new EllipsometryData
        {
            Wavelengths = wavelengths,
            AnglesOfIncidence = new List<double> { nominalAoi },
            SelectedAngles = new List<double> { nominalAoi },
            Psi = new List<double[]> { psiArr },
            Delta = new List<double[]> { deltaArr },
            N = new List<double[]> { nArr },
            C = new List<double[]> { cArr },
            S = new List<double[]> { sArr },
            Depolarization = new List<double[]> { depol },
            LedLineshapes = ledLineshapes,
            ZoneAveraged = zoneAveraged,
        };
    }

    /// <summary>
    /// Reads the transmission spectrum from the per-wavelength Intensity channel of a Film Sense
    /// "+Transmission" data file (the 5th value per wavelength: N,C,S,P,Intensity). Handles the static
    /// block format (intensity = 5th field per wavelength line) and the dynamic time-series format
    /// (5th of the 5 values per wavelength on the last data row). Returns false (no throw) for any file
    /// that is not a Film Sense "+Transmission" file or has no usable intensity column. Gating on the
    /// "+Transmission" marker matters: a plain ellipsometry/dynamic file also has an Intensity column,
    /// but there it is the raw beam intensity (not normalized transmittance).
    /// </summary>
    public static bool TryReadIntensitySpectrum(string filePath, out double[] wavelengths, out double[] intensity)
    {
        wavelengths = Array.Empty<double>();
        intensity = Array.Empty<double>();
        try
        {
            string[] lines = ReadLines(filePath);
            if (lines.Length < 3) return false;

            // Only files Film Sense marks "+Transmission" carry transmittance in their Intensity
            // column. (Binary dynamic blobs are never +Transmission, so they fall through to false.)
            string token = lines[0].Trim();
            bool isFs = token.StartsWith("Film_Sense_Data") || token.StartsWith("Film_Sense_Dyn_Data");
            if (!isFs || token.IndexOf("+Transmission", StringComparison.OrdinalIgnoreCase) < 0) return false;

            var headerParts = lines[1].Split(Separators, StringSplitOptions.RemoveEmptyEntries);
            if (headerParts.Length < 1 ||
                !int.TryParse(headerParts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int numWavelengths) ||
                numWavelengths < 1)
                return false;

            int lineshapeStart = 2;
            int ncsStart = lineshapeStart + numWavelengths;
            if (lines.Length < ncsStart) return false;

            var wls = new double[numWavelengths];
            var lineshapes = ParseLineshapes(lines, lineshapeStart, numWavelengths, wls);

            // Dynamic time-series: read the last full data row; intensity = 5th of (N,C,S,P,Int)/wvl.
            if (token.StartsWith("Film_Sense_Dyn_Data") &&
                TryDetectTimeSeries(lines, ncsStart, numWavelengths, out int tsStart))
            {
                int needed = 1 + 5 * numWavelengths;
                string[] lastRow = null;
                for (int li = tsStart; li < lines.Length; li++)
                {
                    if (string.IsNullOrWhiteSpace(lines[li])) continue;
                    var parts = lines[li].Split(Separators, StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length < needed) continue;
                    lastRow = parts;
                }

                if (lastRow == null) return false;
                var dynInten = new double[numWavelengths];
                for (int w = 0; w < numWavelengths; w++)
                    double.TryParse(lastRow[5 * w + 5], NumberStyles.Float, CultureInfo.InvariantCulture, out dynInten[w]);
                wavelengths = wls;
                intensity = dynInten;
                return true;
            }

            // Static block: one wavelength per line; intensity is the 5th field (N,C,S,P,Int).
            if (lines.Length < ncsStart + numWavelengths) return false;
            var inten = new double[numWavelengths];
            for (int i = 0; i < numWavelengths; i++)
            {
                var parts = lines[ncsStart + i].Split(Separators, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 5 ||
                    !double.TryParse(parts[4], NumberStyles.Float, CultureInfo.InvariantCulture, out inten[i]))
                    return false; // no intensity column present
            }

            wavelengths = wls;
            intensity = inten;
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Detects the real-instrument dynamic time-series layout: the line after the lineshapes is either a
    /// non-numeric column-description header (data starts on the next line) or already a wide numeric data
    /// row (time + 5 values per wavelength; data starts here). A narrow numeric "N C S P" row is the app's
    /// own multi-dataset export, NOT a time series.
    /// </summary>
    private static bool TryDetectTimeSeries(string[] lines, int afterLineshapes, int numWavelengths, out int dataStart)
    {
        dataStart = afterLineshapes;
        if (afterLineshapes >= lines.Length) return false;

        var first = lines[afterLineshapes].Split(Separators, StringSplitOptions.RemoveEmptyEntries);
        if (first.Length == 0) return false;

        bool firstNumeric = double.TryParse(first[0], NumberStyles.Float, CultureInfo.InvariantCulture, out _);
        int wide = 1 + 5 * numWavelengths;   // time + (N,C,S,P,Int) per wavelength

        if (!firstNumeric)
        {
            dataStart = afterLineshapes + 1;  // skip the column-description header
            return dataStart < lines.Length;
        }

        if (first.Length >= wide)
        {
            dataStart = afterLineshapes;       // no header; data begins immediately
            return true;
        }

        return false;   // narrow "N C S P" rows -> multi-dataset export
    }

    /// <summary>
    /// Parses the FINAL time point of a dynamic time-series file into an <see cref="EllipsometryData"/>
    /// spectrum. Each data row is: time, then 5 values (N,C,S,P=degree-of-polarization,Intensity) per
    /// wavelength, then AlignX,AlignY,AveInt,Temp,TempSrc, then model parameters. (Loading the last point
    /// makes the file openable now; full time-series analysis is handled separately.)
    /// </summary>
    private static EllipsometryData ParseDynamicTimeSeriesLastPoint(
        string[] lines, int dataStart, int numWavelengths, double nominalAoi,
        double[] wavelengths, List<LedLineshape> ledLineshapes)
    {
        int needed = 1 + 5 * numWavelengths;
        string[] lastRow = null;
        for (int li = dataStart; li < lines.Length; li++)
        {
            if (string.IsNullOrWhiteSpace(lines[li])) continue;
            var parts = lines[li].Split(Separators, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < needed) continue;     // not a data row (or truncated)
            lastRow = parts;
        }

        if (lastRow == null)
            throw new FsParseException("Dynamic file has no parseable time-point rows.");

        var n = new double[numWavelengths];
        var c = new double[numWavelengths];
        var s = new double[numWavelengths];
        var depol = new double[numWavelengths];
        for (int w = 0; w < numWavelengths; w++)
        {
            int b = 1 + 5 * w;   // skip the leading time column
            double.TryParse(lastRow[b], NumberStyles.Float, CultureInfo.InvariantCulture, out n[w]);
            double.TryParse(lastRow[b + 1], NumberStyles.Float, CultureInfo.InvariantCulture, out c[w]);
            double.TryParse(lastRow[b + 2], NumberStyles.Float, CultureInfo.InvariantCulture, out s[w]);
            double.TryParse(lastRow[b + 3], NumberStyles.Float, CultureInfo.InvariantCulture, out double degPol);
            depol[w] = 1.0 - degPol;
        }

        DerivePsiDelta(n, c, s, out var psiArr, out var deltaArr);

        return new EllipsometryData
        {
            Wavelengths = wavelengths,
            AnglesOfIncidence = new List<double> { nominalAoi },
            SelectedAngles = new List<double> { nominalAoi },
            Psi = new List<double[]> { psiArr },
            Delta = new List<double[]> { deltaArr },
            N = new List<double[]> { n },
            C = new List<double[]> { c },
            S = new List<double[]> { s },
            Depolarization = new List<double[]> { depol },
            LedLineshapes = ledLineshapes,
        };
    }

    /// <summary>Column classes in a dynamic time-series header.</summary>
    private enum DynColKind { Time, Channel, Scalar, ModelParam }

    /// <summary>One classified column of the time-series row layout.</summary>
    private readonly struct DynColumn
    {
        public DynColumn(DynColKind kind, string name, int wavelengthIndex, char channel)
        { Kind = kind; Name = name; WavelengthIndex = wavelengthIndex; Channel = channel; }

        public DynColKind Kind { get; }
        public string Name { get; }                 // column name (scalar/model-param key)
        public int WavelengthIndex { get; }         // for Channel columns: 0-based wavelength
        public char Channel { get; }                // for Channel columns: N/C/S/P/I (upper-cased)
    }

    // Scalar (non-model-parameter) channel names recognised in a dynamic header.
    private static readonly HashSet<string> KnownScalarNames =
        new(StringComparer.OrdinalIgnoreCase) { "AlignX", "AlignY", "AveInt", "AvgInt", "Temp", "TempSrc" };

    /// <summary>
    /// Parses the FULL dynamic time-series (Film_Sense_Dyn_Data) into a multi-point
    /// <see cref="EllipsometryData"/>: each Psi/Delta/N/C/S/Depolarization/Intensity list holds one
    /// entry per TIME POINT (parallel to <see cref="EllipsometryData.DynamicTimes"/>), the scalar
    /// channels (AlignX/AlignY/AveInt/Temp/TempSrc) are kept in
    /// <see cref="EllipsometryData.DynamicScalars"/> and the per-point model parameters in
    /// <see cref="EllipsometryData.DynamicModelParams"/>.
    /// <para>
    /// The row layout is driven by the file's COLUMN-DESCRIPTION header (the line immediately before
    /// the data): <c>Time</c>, then <c>{LED}_{N|C|S|P|I}</c> channel columns grouped per LED (in
    /// lineshape order), then the scalar columns, then the model-parameter columns. The number of
    /// scalars varies between files (FS-4 here has 4, no TempSrc), and the model-parameter columns are
    /// EMPTY for early time points (those rows are shorter) so columns are read by index and yield NaN
    /// when absent. When no header is present the parser falls back to a fixed positional layout.
    /// </para>
    /// </summary>
    private static EllipsometryData ParseDynamicTimeSeriesAllPoints(
        string[] lines, int dataStart, int numWavelengths, double nominalAoi,
        double[] wavelengths, List<LedLineshape> ledLineshapes)
    {
        // Header is the line before the first data row (TryDetectTimeSeries advanced past it).
        bool hasHeader = dataStart > 0 && !IsNumericRow(lines[dataStart - 1]);
        var columns = hasHeader
            ? BuildColumnLayout(lines[dataStart - 1], numWavelengths)
            : BuildPositionalLayout(lines, dataStart, numWavelengths);

        int needed = 1 + 5 * numWavelengths;     // a real data row has at least time + (N,C,S,P,Int)*wvls

        var acc = new DynAccumulator { TimeScale = hasHeader ? TimeScale(lines[dataStart - 1]) : 1.0 };
        for (int li = dataStart; li < lines.Length; li++)
        {
            if (string.IsNullOrWhiteSpace(lines[li])) continue;
            var p = lines[li].Split(Separators, StringSplitOptions.RemoveEmptyEntries);
            if (p.Length < needed) continue;     // not a data row (truncated / stray header)

            double Get(int idx) => idx < p.Length
                && double.TryParse(p[idx], NumberStyles.Float, CultureInfo.InvariantCulture, out double v) ? v : double.NaN;
            acc.AddRow(columns, numWavelengths, Get);
        }

        if (acc.Times.Count == 0)
            throw new FsParseException("Dynamic file has no parseable time-point rows.");

        return acc.Build(wavelengths, nominalAoi, ledLineshapes);
    }

    /// <summary>
    /// Opens the real-instrument BINARY dynamic file (first line <c>Film_Sense_Dyn_Bin_Data</c>). The
    /// header is ASCII and identical in structure to the text dynamic format — a dims line, one LED
    /// lineshape row per wavelength, then a column-description line — but the per-point data that follows
    /// is a raw little-endian <see cref="float"/> matrix (one row per time point, one column per header
    /// name) rather than tab-separated text. We parse the ASCII header with the same helpers as the text
    /// path, then read the float matrix into the same multi-point time series.
    /// </summary>
    public static EllipsometryData OpenDynamicBinary(byte[] bytes)
    {
        if (!IsBinaryDynamic(bytes))
            throw new FsParseException("Not a Film Sense binary dynamic file.");

        int pos = 0;
        string marker = ReadAsciiLine(bytes, ref pos);                 // line 1: Film_Sense_Dyn_Bin_Data
        string dims = ReadAsciiLine(bytes, ref pos);                   // line 2: nWvls nPoints AOI flag
        var dimParts = (dims ?? string.Empty).Split(Separators, StringSplitOptions.RemoveEmptyEntries);
        if (dimParts.Length < 1 || !int.TryParse(dimParts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int numWavelengths) || numWavelengths < 1)
            throw new FsParseException("Invalid wavelength count on line 2 of the binary dynamic file.");

        double nominalAoi = 65.0;
        if (dimParts.Length >= 3 && double.TryParse(dimParts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out double aoi))
            nominalAoi = Math.Abs(aoi);
        int declaredPoints = dimParts.Length >= 2 && int.TryParse(dimParts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int dp) ? dp : -1;

        // One LED lineshape row per wavelength — reuse the text helper via a tiny [marker, dims, ls..] header.
        var hdr = new List<string>(2 + numWavelengths) { marker, dims };
        for (int i = 0; i < numWavelengths; i++)
        {
            string ls = ReadAsciiLine(bytes, ref pos);
            if (ls == null) throw new FsParseException("Binary dynamic file is truncated within the lineshape block.");
            hdr.Add(ls);
        }
        var wavelengths = new double[numWavelengths];
        var ledLineshapes = ParseLineshapes(hdr.ToArray(), 2, numWavelengths, wavelengths);

        string colHeader = ReadAsciiLine(bytes, ref pos);              // column-description line
        if (string.IsNullOrWhiteSpace(colHeader) || IsNumericRow(colHeader))
            throw new FsParseException("Binary dynamic file has no column-description header before the data.");
        int binaryStart = pos;                                         // first byte of the float matrix

        var columns = BuildColumnLayout(colHeader, numWavelengths);
        int nCols = columns.Count;
        if (nCols < 1 + 5 * numWavelengths)
            throw new FsParseException($"Binary dynamic header lists only {nCols} columns for {numWavelengths} wavelength(s).");

        int recordSize = nCols * sizeof(float);
        int dataBytes = bytes.Length - binaryStart;
        if (dataBytes < recordSize)
            throw new FsParseException("Binary dynamic file contains no complete data records.");
        int nPoints = dataBytes / recordSize;

        // Strong self-check: line 2 independently declares the point count. A mismatch means the assumed
        // record layout (nCols × little-endian float32, one row per point) is wrong, so fail loudly rather
        // than load a misaligned matrix as silent garbage. (Verified against a real FS-8 1-LED file.)
        if (declaredPoints > 0 && declaredPoints != nPoints)
            throw new FsParseException(
                $"Binary dynamic layout mismatch: header declares {declaredPoints} points but the payload " +
                $"({dataBytes} bytes / {nCols} cols × 4) yields {nPoints}. The file may use a different record format.");
        if (dataBytes % recordSize != 0)
            Services.AppLog.Warn($"Binary dynamic file has {dataBytes % recordSize} trailing bytes after {nPoints} records; ignoring them.");

        var acc = new DynAccumulator { TimeScale = TimeScale(colHeader) };
        for (int r = 0; r < nPoints; r++)
        {
            int rowBase = binaryStart + r * recordSize;
            // Windows x64 is little-endian (matches the FS-API byte order), so BitConverter reads directly.
            double Get(int col) => BitConverter.ToSingle(bytes, rowBase + col * sizeof(float));
            acc.AddRow(columns, numWavelengths, Get);
        }

        if (acc.Times.Count == 0)
            throw new FsParseException("Binary dynamic file has no data records.");
        return acc.Build(wavelengths, nominalAoi, ledLineshapes);
    }

    /// <summary>Reads one ASCII line (up to the next '\n') from a byte buffer, trimming a trailing '\r'.</summary>
    private static string ReadAsciiLine(byte[] bytes, ref int pos)
    {
        if (pos >= bytes.Length) return null;
        int start = pos;
        while (pos < bytes.Length && bytes[pos] != (byte)'\n') pos++;
        int end = pos;
        if (pos < bytes.Length) pos++;                                 // consume the '\n'
        if (end > start && bytes[end - 1] == (byte)'\r') end--;
        return System.Text.Encoding.ASCII.GetString(bytes, start, end - start);
    }

    /// <summary>
    /// Accumulates dynamic time-series rows from either the text or binary path. A row is read through a
    /// <c>get(columnIndex)</c> accessor so the two formats share the identical column-classification and
    /// Psi/Delta derivation; only the value source (parsed text vs little-endian float32) differs.
    /// </summary>
    private sealed class DynAccumulator
    {
        public readonly List<double> Times = new();
        /// <summary>Seconds per unit of the file's Time column (see <see cref="FsDataParser.TimeScale"/>).</summary>
        public double TimeScale { get; init; } = 1.0;
        private readonly List<double[]> _n = new(), _c = new(), _s = new(), _depol = new(), _psi = new(), _delta = new(), _int = new();
        private readonly Dictionary<string, List<double>> _scalars = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, List<double>> _modelParams = new(StringComparer.OrdinalIgnoreCase);

        public void AddRow(List<DynColumn> columns, int numWavelengths, Func<int, double> get)
        {
            var n = new double[numWavelengths]; var c = new double[numWavelengths]; var s = new double[numWavelengths];
            var degPol = new double[numWavelengths]; var inten = new double[numWavelengths];

            for (int col = 0; col < columns.Count; col++)
            {
                var def = columns[col];
                switch (def.Kind)
                {
                    case DynColKind.Time:
                        Times.Add(get(col) * TimeScale);   // stored in seconds
                        break;
                    case DynColKind.Channel:
                        int w = def.WavelengthIndex;
                        switch (def.Channel)
                        {
                            case 'N': n[w] = get(col); break;
                            case 'C': c[w] = get(col); break;
                            case 'S': s[w] = get(col); break;
                            case 'P': degPol[w] = get(col); break;
                            case 'I': inten[w] = get(col); break;
                        }
                        break;
                    case DynColKind.Scalar:
                        Append(_scalars, def.Name, get(col));
                        break;
                    case DynColKind.ModelParam:
                        Append(_modelParams, def.Name, get(col));
                        break;
                }
            }

            var depol = new double[numWavelengths];
            for (int w = 0; w < numWavelengths; w++)
                depol[w] = 1.0 - degPol[w];          // file stores P (degree of polarization); depol = 1 - P

            DerivePsiDelta(n, c, s, out var psi, out var delta);
            _n.Add(n); _c.Add(c); _s.Add(s); _depol.Add(depol); _int.Add(inten); _psi.Add(psi); _delta.Add(delta);
        }

        public EllipsometryData Build(double[] wavelengths, double nominalAoi, List<LedLineshape> ledLineshapes) => new()
        {
            Wavelengths = wavelengths,
            AnglesOfIncidence = new List<double> { nominalAoi },
            SelectedAngles = new List<double> { nominalAoi },
            Psi = _psi, Delta = _delta, N = _n, C = _c, S = _s, Depolarization = _depol,
            Intensity = _int,
            LedLineshapes = ledLineshapes,
            DynamicTimes = Times.ToArray(),
            DynamicScalars = ToArrays(_scalars),
            DynamicModelParams = ToArrays(_modelParams),
        };
    }

    private static void Append(Dictionary<string, List<double>> bag, string key, double value)
    {
        if (!bag.TryGetValue(key, out var list)) { list = new List<double>(); bag[key] = list; }
        list.Add(value);
    }

    private static Dictionary<string, double[]> ToArrays(Dictionary<string, List<double>> bag)
    {
        var result = new Dictionary<string, double[]>(bag.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var kv in bag) result[kv.Key] = kv.Value.ToArray();
        return result;
    }

    /// <summary>True when the row's first field parses as a number (i.e. it is data, not a header).</summary>
    private static bool IsNumericRow(string line)
    {
        var parts = line.Split(Separators, StringSplitOptions.RemoveEmptyEntries);
        return parts.Length > 0 && double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out _);
    }

    /// <summary>
    /// Classifies each column of a dynamic time-series from its description-header name: <c>Time</c>,
    /// <c>{LED}_{N|C|S|P|I}</c> channels (grouped by LED label, mapped to wavelengths in first-appearance
    /// order), the known scalar names, and any remaining name as a model parameter.
    /// </summary>
    /// <summary>
    /// Seconds per unit of a dynamic file's Time column. The instrument writes SECONDS (its dTime, from the
    /// measurement clock; the web UI only DISPLAYS minutes), and so does FS Studio, under "Time(s)". A
    /// "Time(min)" header means minutes. FS Studio saved minutes under a plain "Time" header before 2026-10:
    /// those files are recognised by their wavelength-named channels ("L450_N"; the instrument names its
    /// channels by LED colour, "Blue_N") and read as minutes.
    /// </summary>
    private static double TimeScale(string headerLine)
    {
        var names = (headerLine ?? "").Split(Separators, StringSplitOptions.RemoveEmptyEntries);
        string time = names.FirstOrDefault(n => n.StartsWith("Time", StringComparison.OrdinalIgnoreCase)) ?? "";
        if (time.Equals("Time(min)", StringComparison.OrdinalIgnoreCase)) return 60.0;
        if (!time.Equals("Time", StringComparison.OrdinalIgnoreCase)) return 1.0;
        bool olderStudioFile = names.Any(n => System.Text.RegularExpressions.Regex.IsMatch(n, @"^L\d+(\.\d+)?_[NCSPI]$",
                                                  System.Text.RegularExpressions.RegexOptions.IgnoreCase));
        return olderStudioFile ? 60.0 : 1.0;
    }

    private static List<DynColumn> BuildColumnLayout(string headerLine, int numWavelengths)
    {
        var names = headerLine.Split(Separators, StringSplitOptions.RemoveEmptyEntries);
        var columns = new List<DynColumn>(names.Length);
        var ledOrder = new List<string>();   // distinct LED labels in first-appearance order

        foreach (var raw in names)
        {
            string name = raw.Trim();
            if (name.Equals("Time", StringComparison.OrdinalIgnoreCase) || name.StartsWith("Time(", StringComparison.OrdinalIgnoreCase))
            {
                columns.Add(new DynColumn(DynColKind.Time, name, -1, '\0'));
                continue;
            }

            int us = name.LastIndexOf('_');
            char chan = us >= 0 && us == name.Length - 2 ? char.ToUpperInvariant(name[name.Length - 1]) : '\0';
            if (us > 0 && "NCSPI".IndexOf(chan) >= 0)
            {
                string led = name.Substring(0, us);
                int wIdx = ledOrder.FindIndex(l => l.Equals(led, StringComparison.OrdinalIgnoreCase));
                // Only treat as a wavelength channel for an already-seen LED, or a new LED while we are
                // still under the declared wavelength count. A model param that merely ENDS in _N/_C/_S/_P/_I
                // (e.g. "n_S") appearing after the LED set must NOT claim a new channel slot — that would
                // index the fixed-size N/C/S/P/I arrays out of range and crash the open (IndexOutOfRange).
                if (wIdx >= 0 || ledOrder.Count < numWavelengths)
                {
                    if (wIdx < 0) { wIdx = ledOrder.Count; ledOrder.Add(led); }
                    columns.Add(new DynColumn(DynColKind.Channel, name, wIdx, chan));
                    continue;
                }
            }

            columns.Add(KnownScalarNames.Contains(name)
                ? new DynColumn(DynColKind.Scalar, name, -1, '\0')
                : new DynColumn(DynColKind.ModelParam, name, -1, '\0'));
        }

        if (ledOrder.Count != 0 && ledOrder.Count != numWavelengths)
            Services.AppLog.Warn($"Dynamic header lists {ledOrder.Count} LED groups but line 2 declares {numWavelengths} wavelengths; using the header grouping.");

        return columns;
    }

    /// <summary>
    /// Fallback layout when the file has NO column-description header (numeric data starts immediately):
    /// time, (N,C,S,P,Int) per wavelength, up to 5 scalars (AlignX,AlignY,AveInt,Temp,TempSrc), then any
    /// trailing columns as model parameters named "Param1".. (inferred from the first data row's width).
    /// </summary>
    private static List<DynColumn> BuildPositionalLayout(string[] lines, int dataStart, int numWavelengths)
    {
        int width = 0;
        for (int li = dataStart; li < lines.Length; li++)
        {
            if (string.IsNullOrWhiteSpace(lines[li])) continue;
            width = lines[li].Split(Separators, StringSplitOptions.RemoveEmptyEntries).Length;
            break;
        }

        int perWvl = 5 * numWavelengths;
        string[] scalarNames = { "AlignX", "AlignY", "AveInt", "Temp", "TempSrc" };
        int afterChannels = 1 + perWvl;
        int remaining = Math.Max(0, width - afterChannels);
        int nScalars = Math.Min(5, remaining);

        var columns = new List<DynColumn>(Math.Max(width, afterChannels));
        columns.Add(new DynColumn(DynColKind.Time, "Time", -1, '\0'));
        for (int w = 0; w < numWavelengths; w++)
        {
            columns.Add(new DynColumn(DynColKind.Channel, $"N{w}", w, 'N'));
            columns.Add(new DynColumn(DynColKind.Channel, $"C{w}", w, 'C'));
            columns.Add(new DynColumn(DynColKind.Channel, $"S{w}", w, 'S'));
            columns.Add(new DynColumn(DynColKind.Channel, $"P{w}", w, 'P'));
            columns.Add(new DynColumn(DynColKind.Channel, $"I{w}", w, 'I'));
        }
        for (int i = 0; i < nScalars; i++)
            columns.Add(new DynColumn(DynColKind.Scalar, scalarNames[i], -1, '\0'));
        for (int i = afterChannels + nScalars, pIdx = 1; i < width; i++, pIdx++)
            columns.Add(new DynColumn(DynColKind.ModelParam, $"Param{pIdx}", -1, '\0'));

        return columns;
    }

    /// <summary>Parses one LED lineshape row per wavelength (shared with the mapping-data parser).</summary>
    internal static List<LedLineshape> ParseLineshapes(string[] lines, int start, int numWavelengths, double[] wavelengths)
    {
        var ledLineshapes = new List<LedLineshape>(numWavelengths);
        for (int i = 0; i < numWavelengths; i++)
        {
            var parts = lines[start + i].Split(Separators, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 1 || !double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double peakWl))
                throw new FsParseException($"Cannot parse wavelength on line {start + i + 1}.");

            wavelengths[i] = peakWl;
            var ls = new LedLineshape { P = peakWl };
            if (parts.Length >= 2 && double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double wVal)) ls.W = wVal;
            if (parts.Length >= 3 && double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out double elVal)) ls.E_L = elVal; else if (ls.W > 0) ls.E_L = ls.W * 0.5;
            if (parts.Length >= 4 && double.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out double erVal)) ls.E_R = erVal; else if (ls.W > 0) ls.E_R = ls.W * 0.5;
            if (parts.Length >= 5 && double.TryParse(parts[4], NumberStyles.Float, CultureInfo.InvariantCulture, out double el2Val)) ls.E_L2 = el2Val; else ls.E_L2 = 1.0;
            if (parts.Length >= 6 && double.TryParse(parts[5], NumberStyles.Float, CultureInfo.InvariantCulture, out double er2Val)) ls.E_R2 = er2Val; else ls.E_R2 = 1.0;
            if (parts.Length >= 7 && double.TryParse(parts[6], NumberStyles.Float, CultureInfo.InvariantCulture, out double sVal)) ls.S = sVal;
            ledLineshapes.Add(ls);
        }

        return ledLineshapes;
    }

    private static void ParseNcsBlock(string[] lines, int start, int numWavelengths,
        out double[] nArr, out double[] cArr, out double[] sArr, out double[] depol, out double[] psiArr, out double[] deltaArr)
    {
        nArr = new double[numWavelengths];
        cArr = new double[numWavelengths];
        sArr = new double[numWavelengths];
        depol = new double[numWavelengths];

        for (int i = 0; i < numWavelengths; i++)
        {
            var parts = lines[start + i].Split(Separators, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 4)
                throw new FsParseException($"Cannot parse N,C,S data on line {start + i + 1}. Found {parts.Length} fields, need 4.");

            double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out nArr[i]);
            double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out cArr[i]);
            double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out sArr[i]);
            double.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out double degPol);
            depol[i] = 1.0 - degPol;
        }

        DerivePsiDelta(nArr, cArr, sArr, out psiArr, out deltaArr);
    }

    /// <summary>Psi/Delta (degrees) from N/C/S, Delta wrapped to the canonical range (shared helper).</summary>
    internal static void DerivePsiDelta(double[] nArr, double[] cArr, double[] sArr, out double[] psiArr, out double[] deltaArr)
    {
        int len = nArr.Length;
        psiArr = new double[len];
        deltaArr = new double[len];
        for (int i = 0; i < len; i++)
        {
            double n = Math.Max(-1.0, Math.Min(1.0, nArr[i]));
            psiArr[i] = 0.5 * Math.Acos(n) * 180.0 / Math.PI;
            deltaArr[i] = DeltaConvention.Canonical(Math.Atan2(sArr[i], cArr[i]) * 180.0 / Math.PI);
        }
    }
}
