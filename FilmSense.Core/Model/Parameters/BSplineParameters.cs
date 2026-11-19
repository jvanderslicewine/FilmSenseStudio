#nullable disable
using System;
using System.Collections.Generic;
using Newtonsoft.Json;

namespace FilmSenseStudio.Model;

/// <summary>
/// Parameters for a KK-consistent B-spline material. The absorbing dielectric function eps2(E) is a
/// cubic spline through fixed node energies; the node *values* (<see cref="Eps2Nodes"/>) are the fit
/// parameters. Because eps2 is linear in those values the fit is well-conditioned (unlike nonlinear
/// oscillator fits). When <see cref="KkConsistent"/> is true, eps1 is computed from eps2 by
/// Kramers-Kronig (plus <see cref="EpsInf"/>); when false, an independent eps1 spline
/// (<see cref="Eps1Nodes"/>) is used instead.
/// </summary>
public sealed class BSplineParameters : BaseLayerParameters
{
    /// <summary>Node (control-point) photon energies (eV), ascending. Fixed positions; only the node
    /// values are fit. Nodes extend a few spacings beyond the measured spectrum on both sides so the KK
    /// integral and the band edges are well-determined (the outside-spectrum nodes are essentially a
    /// guess, as discussed in the B-spline ellipsometry literature).</summary>
    public double[] NodeEnergies { get; set; } = Array.Empty<double>();

    /// <summary>Uniform node spacing in eV used to lay out <see cref="NodeEnergies"/>.</summary>
    public double NodeSpacingEv { get; set; } = 0.25;

    /// <summary>eps2 value at each node (control points; the primary fit parameters).</summary>
    public List<Parameter> Eps2Nodes { get; set; } = new();

    /// <summary>Independent eps1 node values, used only when <see cref="KkConsistent"/> is false.</summary>
    public List<Parameter> Eps1Nodes { get; set; } = new();

    /// <summary>Constant eps1 offset (eps-infinity), anchoring the transparent-region level.</summary>
    public Parameter EpsInf { get; set; } = new("EpsInf", 1.0, false, -5.0, 50.0);

    /// <summary>
    /// True: eps1 = EpsInf + KramersKronig(eps2) (physical, fewer free parameters).
    /// False: eps1 = EpsInf + independent eps1 spline (more flexible; for diagnostics).
    /// </summary>
    public bool KkConsistent { get; set; } = true;

    [JsonIgnore]
    public override string DisplayName => KkConsistent ? "B-Spline (KK eps1)" : "B-Spline (free n,k)";
}
