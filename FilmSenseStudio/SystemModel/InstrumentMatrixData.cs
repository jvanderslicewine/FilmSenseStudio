#nullable enable
using System;
using System.Collections.Generic;
using FilmSenseStudio.Data;

namespace FilmSenseStudio.SystemModel;

/// <summary>
/// Gen4 instrument matrices from an FS-1 straight-through / system calibration: per record (one calibration)
/// and per LED, the 4x4 matrix the instrument fitted (rows = detectors 1-4, columns = Stokes S0..S3, element
/// [0,0] = 1). STcal_auto.txt holds a time series of records; STcal_diag.txt and RScal_diag.txt hold one.
/// </summary>
public sealed class InstrumentMatrixData
{
    public string FilePath { get; init; } = "";

    /// <summary>"STcal_auto", "STcal_diag", "RScal_diag", or <see cref="SimulationKind"/>.</summary>
    public string SourceKind { get; init; } = "";

    public const string SimulationKind = "Simulation";

    /// <summary>A simulation: the model with no measured matrices (nothing to fit or compare with).</summary>
    public bool IsSimulation => SourceKind == SimulationKind;

    /// <summary>A simulation of <paramref name="ledCount"/> LEDs (set the wavelengths next). Its one record has no
    /// measurement (NaN matrices) and only gives the per-LED structure the System Model works on.</summary>
    public static InstrumentMatrixData CreateSimulation(int ledCount)
    {
        var none = new double[ledCount][,];
        for (int i = 0; i < ledCount; i++)
        {
            none[i] = new double[4, 4];
            for (int r = 0; r < 4; r++)
                for (int c = 0; c < 4; c++) none[i][r, c] = double.NaN;
        }
        var data = new InstrumentMatrixData { FilePath = "System simulation", SourceKind = SimulationKind, MatrixDecimals = 6 };
        data.Records.Add(new InstrumentMatrixRecord { Matrices = none, Fs1 = new Fs1OpticsResult?[ledCount] });
        return data;
    }

    /// <summary>Decimals the matrices were written with (6 in STcal_auto, 4 in the diag files).</summary>
    public int MatrixDecimals { get; init; }

    /// <summary>LED peak wavelengths (nm), from the instrument's WvlCal.txt (or nominal FS-8 values).</summary>
    public double[] Wavelengths { get; set; } = Array.Empty<double>();

    /// <summary>LED lineshapes from WvlCal.txt (null with nominal wavelengths).</summary>
    public LedLineshape[]? Lineshapes { get; set; }

    /// <summary>Where the wavelengths came from (file path or "nominal FS-8").</summary>
    public string WavelengthSource { get; set; } = "";

    public List<InstrumentMatrixRecord> Records { get; } = new();

    /// <summary>
    /// The other per-LED columns FS-1 logs with each STcal_auto record (column name = <c>Column</c> + LED index), with
    /// display names. Psi / Del / P are the straight-through reading the instrument would give with its reference
    /// calibration, the first record's (so exactly 45° / 0° / 1 there): FS-1.cpp FitSTCal simulates each record's
    /// waveplate-free straight-through signals from that record's fit and analyzes them with the saved calibration, so
    /// they show the drift since that calibration. "Zone avg." averages the two polarizer zones. <c>Drift</c> marks those.
    /// </summary>
    public static readonly (string Column, string Label, bool Drift)[] LoggedLedColumns =
    {
        ("Psi", "Straight-through Psi", true), ("Del", "Straight-through Delta", true), ("P", "Straight-through P", true),
        ("PsiZA", "Straight-through Psi (zone avg.)", true), ("DelZA", "Straight-through Delta (zone avg.)", true),
        ("P_ZA", "Straight-through P (zone avg.)", true),
        ("WP_Ret", "Waveplate retardance", false), ("WP_Az", "Waveplate azimuth", false),
        ("Src11_", "Source Src11", false), ("Src12_", "Source Src12", false), ("Src30_", "Source Src30", false),
        ("Src31_", "Source Src31", false), ("Src32_", "Source Src32", false),
    };

    /// <summary>Records skipped because the instrument's fit was cancelled (Fit Diff 999).</summary>
    public int SkippedRecords { get; init; }

    public int LedCount => Records.Count > 0 ? Records[0].Matrices.Length : 0;
}

/// <summary>One calibration: when it ran, the conditions, the S-T Fit Diff, and per LED the matrix plus FS-1's
/// own optical-element results (for comparison).</summary>
public sealed class InstrumentMatrixRecord
{
    public double TimeHours { get; init; }
    public double Temperature { get; init; } = double.NaN;
    public double SourceTemperature { get; init; } = double.NaN;
    public double AlignX { get; init; } = double.NaN;
    public double AlignY { get; init; } = double.NaN;

    /// <summary>The S-T calibration's overall Fit Diff.</summary>
    public double StFitDiff { get; init; } = double.NaN;

    /// <summary>Per LED: the 4x4 matrix [detector, Stokes].</summary>
    public double[][,] Matrices { get; init; } = Array.Empty<double[,]>();

    /// <summary>Per LED: FS-1's fitted optical elements, as logged.</summary>
    public Fs1OpticsResult?[] Fs1 { get; init; } = Array.Empty<Fs1OpticsResult?>();

    /// <summary>FS-1's other logged per-LED values (STcal_auto only), keyed by
    /// <see cref="InstrumentMatrixData.LoggedLedColumns"/> column: straight-through Psi/Delta/P drift, waveplate, source.</summary>
    public Dictionary<string, double[]> LedLogged { get; init; } = new();
}

/// <summary>FS-1's per-LED optical-element fit as logged (FS-1.cpp FitSTCal): what FS Studio's replica must reproduce.</summary>
public sealed class Fs1OpticsResult
{
    /// <summary>The S-T calibration Fit Diff at this LED (FD).</summary>
    public double StFitDiff { get; init; } = double.NaN;

    /// <summary>The optical-elements Fit Diff (OE_FD / "Opt. Elements Fit. Diff.").</summary>
    public double OpticsFitDiff { get; init; } = double.NaN;

    public double Cw { get; init; } = double.NaN;
    public double Sw { get; init; } = double.NaN;
    public double RotP2 { get; init; } = double.NaN;
    public double RotP3 { get; init; } = double.NaN;
    public double RetComp { get; init; } = double.NaN;
    public double RotComp { get; init; } = double.NaN;
    public double RotDet { get; init; } = double.NaN;

    /// <summary>Beam splitter angles of incidence P1A..P4A (deg).</summary>
    public double[] BsAoi { get; init; } = { double.NaN, double.NaN, double.NaN, double.NaN };

    /// <summary>Detector gains D2..D4.</summary>
    public double[] Gains { get; init; } = { double.NaN, double.NaN, double.NaN };
}
