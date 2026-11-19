using System.Collections.Generic;

namespace FilmSenseStudio.Setup;

/// <summary>Factory QC report deserialized from {serial}.qc.json.</summary>
public sealed class QcReport
{
    public string InstrumentModel { get; set; } = string.Empty;
    public string SerialNumber { get; set; } = string.Empty;
    public string ReportDate { get; set; } = string.Empty;
    public string SoftwareVersion { get; set; } = string.Empty;
    public QcCalibrationInfo Calibration { get; set; } = new();
    public QcReferenceSample ReferenceSample { get; set; } = new();
}

public sealed class QcCalibrationInfo
{
    public double NominalAngleDeg { get; set; } = 65.0;
    public double NominalNativeOxThicknessNm { get; set; } = 1.5;
}

public sealed class QcReferenceSample
{
    public double Intensity { get; set; }
    public double AlignXDeg { get; set; }
    public double AlignYDeg { get; set; }
    public List<QcPadSpec> Pads { get; set; } = new();
}

public sealed class QcPadSpec
{
    public string Name { get; set; } = string.Empty;
    public double FitDiff { get; set; }
    public double FitDiffTolerance { get; set; }
    public double ThicknessNm { get; set; }
    public double ThicknessToleranceNm { get; set; }
}

public sealed class QcPadMeasurementResult
{
    public QcPadSpec Spec { get; init; } = new();
    public double MeasuredFitDiff { get; init; }
    public double MeasuredThicknessNm { get; init; }
    public bool FitDiffPass { get; init; }
    public bool ThicknessPass { get; init; }
    public bool Pass => FitDiffPass && ThicknessPass;

    public string Summary =>
        $"{Spec.Name}: Fit_Diff {MeasuredFitDiff:0.####} (target {Spec.FitDiff:0.####} ±{Spec.FitDiffTolerance}), " +
        $"Thick {MeasuredThicknessNm:0.##} nm (target {Spec.ThicknessNm:0.##} ±{Spec.ThicknessToleranceNm}) — {(Pass ? "PASS" : "FAIL")}";
}
