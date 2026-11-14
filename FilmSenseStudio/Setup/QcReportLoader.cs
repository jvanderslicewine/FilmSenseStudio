using System;
using System.IO;
using FilmSenseStudio.Services;
using Newtonsoft.Json;

namespace FilmSenseStudio.Setup;

/// <summary>Loads per-instrument QC reports from the configured folder.</summary>
public static class QcReportLoader
{
    private static readonly JsonSerializerSettings JsonSettings = new()
    {
        MissingMemberHandling = MissingMemberHandling.Ignore,
        NullValueHandling = NullValueHandling.Ignore,
    };

    public static string ExpectedFilePath(string serialNumber)
    {
        string folder = SetupSettings.Current.QcReportsFolder;
        string safe = SanitizeSerial(serialNumber);
        return Path.Combine(folder, $"{safe}.qc.json");
    }

    public static QcReport? TryLoadForSerial(string serialNumber)
    {
        if (string.IsNullOrWhiteSpace(serialNumber)) return null;

        string path = ExpectedFilePath(serialNumber);
        if (File.Exists(path))
            return TryLoadFile(path);

        // Simulation fallback: bundled sample report.
        if (AppServices.Instrument.UseSimulation)
            return TryLoadBundledSample();

        return null;
    }

    public static QcReport? TryLoadFile(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            string json = File.ReadAllText(path);
            return JsonConvert.DeserializeObject<QcReport>(json, JsonSettings);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"Failed to load QC report '{path}': {ex.Message}");
            return null;
        }
    }

    public static QcReport? TryLoadBundledSample()
    {
        try
        {
            string baseDir = AppContext.BaseDirectory;
            string path = Path.Combine(baseDir, "Assets", "QCReports", "260507.qc.json");
            if (File.Exists(path))
                return TryLoadFile(path);
        }
        catch
        {
            // Ignore.
        }

        return BuildDefaultSample();
    }

    public static QcReport BuildDefaultSample() => new()
    {
        InstrumentModel = "FS-8",
        SerialNumber = "260507",
        ReportDate = "2026-05-20",
        SoftwareVersion = "4.00",
        Calibration = new QcCalibrationInfo { NominalAngleDeg = 65.142, NominalNativeOxThicknessNm = 1.5268 },
        ReferenceSample = new QcReferenceSample
        {
            Intensity = 23.016,
            AlignXDeg = 0.003,
            AlignYDeg = 0.001,
            Pads =
            [
                new QcPadSpec { Name = "Native Ox", FitDiff = 0.0014, FitDiffTolerance = 0.002, ThicknessNm = 1.801, ThicknessToleranceNm = 0.4 },
                new QcPadSpec { Name = "100nm Ox", FitDiff = 0.0054, FitDiffTolerance = 0.004, ThicknessNm = 100.95, ThicknessToleranceNm = 0.8 },
                new QcPadSpec { Name = "1000nm Ox", FitDiff = 0.0084, FitDiffTolerance = 0.020, ThicknessNm = 1007.2, ThicknessToleranceNm = 3.0 },
            ],
        },
    };

    public static void EnsureDefaultFolderExists()
    {
        try
        {
            Directory.CreateDirectory(SetupSettings.Current.QcReportsFolder);
        }
        catch
        {
            // Ignore.
        }
    }

    private static string SanitizeSerial(string serial)
    {
        foreach (char c in Path.GetInvalidFileNameChars())
            serial = serial.Replace(c, '_');
        return serial.Trim();
    }
}
