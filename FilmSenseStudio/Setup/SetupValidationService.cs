using System;
using FilmSenseStudio.Services;

namespace FilmSenseStudio.Setup;

/// <summary>Pass/fail rules for setup wizard steps.</summary>
public static class SetupValidationService
{
    public const double RoutineAlignToleranceDeg = 0.1;
    public const double HighAccuracyAlignToleranceDeg = 0.01;
    public const double NativeOxThicknessMinNm = 1.5;
    public const double NativeOxThicknessMaxNm = 3.5;

    public static bool IsConnected(FsConnectionState state) => state == FsConnectionState.Connected;

    public static bool IsHardwareReady(FsHardwareStatus? status)
        => status is { IsInitialized: true, HasErrors: false };

    public static bool IsAlignmentPass(double alignX, double alignY, double toleranceDeg)
        => Math.Abs(alignX) <= toleranceDeg && Math.Abs(alignY) <= toleranceDeg;

    public static bool IsIntensityAdequate(double aveInt, double? minFromQc = null)
    {
        if (aveInt <= 0) return false;
        if (minFromQc is > 0)
            return aveInt >= minFromQc.Value * 0.5;
        return aveInt >= 0.1;
    }

    public static bool IsCalibrationPass(int? status) => status == 0;

    public static string CalibrationStatusMessage(int status) => status switch
    {
        0 => "Calibration successful.",
        1 => "Source alignment error — repeat sample alignment (Step 6).",
        2 => "Detector alignment error — repeat sample alignment (Step 6).",
        3 => "FrontY calibration error.",
        4 => "Calibration error — verify sample alignment and repeat.",
        -1 => "Calibration in progress…",
        _ => $"Calibration returned status {status}.",
    };

    public static QcPadMeasurementResult EvaluatePad(QcPadSpec spec, double fitDiff, double thicknessNm)
    {
        bool fitPass = Math.Abs(fitDiff - spec.FitDiff) <= spec.FitDiffTolerance;
        bool thickPass = Math.Abs(thicknessNm - spec.ThicknessNm) <= spec.ThicknessToleranceNm;
        return new QcPadMeasurementResult
        {
            Spec = spec,
            MeasuredFitDiff = fitDiff,
            MeasuredThicknessNm = thicknessNm,
            FitDiffPass = fitPass,
            ThicknessPass = thickPass,
        };
    }

    public static bool IsNativeOxVerificationPass(double fitDiff, double thicknessNm)
        => thicknessNm >= NativeOxThicknessMinNm && thicknessNm <= NativeOxThicknessMaxNm && fitDiff < 0.05;
}
