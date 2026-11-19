#nullable enable
using System.Collections.Generic;
using FilmSenseStudio.Production;

namespace FilmSenseStudio.Calibration;

/// <summary>A System Calibration outcome for the production history (Factory Setup, Windows).</summary>
public static class SystemCalOutcomeExtensions
{
    /// <summary>Every reported number, by name, for the production history (RMSEs raw).</summary>
    public static Dictionary<string, double> StageValues(this SystemCalOutcome o)
    {
        var v = new Dictionary<string, double>();
        if (o.SystemFitDiff is { } fd) v[CalStageKind.FitDiff] = fd;
        if (o.OffSampleFitDiff is { } ofd) v[CalStageKind.OffSampleFitDiff] = ofd;
        if (o.Values is { } c)
        {
            v["Src Rot"] = c.SrcRot; v["Det Rot"] = c.DetRot; v["Angle"] = c.Angle; v["Ave Int"] = c.AveInt;
            v["AlignX Cal"] = c.AlignX; v["AlignY Cal"] = c.AlignY; v["FrontX Cal"] = c.FrontX; v["FrontY Cal"] = c.FrontY;
            v["Ave S0"] = c.AveS0; v["Ave S1"] = c.AveS1; v["Ave W"] = c.AveW; v["Ave DP"] = c.AveDP;
            v["Pol Offset"] = c.PolOffset; v["Pol Offset Err"] = c.PolOffsetErr;
        }
        return v;
    }
}
