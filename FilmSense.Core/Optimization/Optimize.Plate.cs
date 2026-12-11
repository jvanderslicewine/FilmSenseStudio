#nullable disable
using System;
using System.Numerics;
using FilmSenseStudio.Model;
using FilmSenseStudio.Model.Context;

namespace FilmSenseStudio.Optimization;

/// <summary>
/// Thick-plate optics (the beam splitters of the System Model, and transmission ellipsometry): reflection AND transmission coherency of a
/// plate whose front films are <see cref="ModelObject.Layers"/> above the substrate and whose back films are
/// <see cref="ModelObject.BacksideLayers"/>, with the multiple reflections inside the substrate added
/// incoherently. Same interface, phase and N = n − ik conventions as the ellipsometry forward model.
/// </summary>
public partial class Optimize
{
    /// <summary>
    /// Plate coherency at one wavelength and angle of incidence (deg):
    /// <list type="bullet">
    /// <item>Reflection: rpp = Σ|E_p|², rss = Σ|E_s|², rps = Σ E_p·E_s* — the front reflection plus, when the model's
    /// backside reflection is on, the incoherent backside beams (<see cref="ComputeCoherency"/>).</item>
    /// <item>Transmission: tpp, tss, tps the same for the light leaving the back surface: the directly transmitted
    /// beam t_f·t_b plus (backside on) the beams after k internal round trips, t_f·(r′_f·r_b)^k·t_b, summed
    /// incoherently and scaled by the model's backside percentage (the collected fraction, as for the reflected
    /// backside beams). Ambient (n = 1) on both sides, so |t_f·t_b|² is the power transmittance.</item>
    /// </list>
    /// For a bare, transparent plate: R = 2R₁/(1+R₁) and T = (1−R₁)/(1+R₁) per polarization.
    /// </summary>
    internal static void ComputePlateCoherency(ModelObject m, double aoiDeg, double wvl, Complex[] layerN, Complex[] layerNe,
        out double rpp, out double rss, out Complex rps, out double tpp, out double tss, out Complex tps)
    {
        double th = aoiDeg * Math.PI / 180.0;
        var cosAmbient = new Complex(Math.Cos(th), 0);
        double sinThetaL = Math.Sin(th);
        int noOfLayers = m.Layers.Count;

        ComputeCoherency(m, noOfLayers, cosAmbient, sinThetaL, wvl, layerN, layerNe, m.IncludeBacksideReflection,
            out rpp, out rss, out rps);
        ComputeTransmissionCoherency(m, noOfLayers, cosAmbient, sinThetaL, wvl, layerN, layerNe, out tpp, out tss, out tps);
    }

    /// <summary>
    /// Transmission coherency tpp = Σ|E_p|², tss = Σ|E_s|², tps = Σ E_p·E_s* of the light leaving the back of the
    /// sample (see <see cref="ComputePlateCoherency"/>): the directly transmitted beam, plus the beams after internal
    /// round trips in the substrate when the model's backside reflection is on. Used for the plate optics and for
    /// transmission ellipsometry; <paramref name="thicknessScale"/> scales the front films (thickness non-uniformity).
    /// </summary>
    internal static void ComputeTransmissionCoherency(ModelObject m, int noOfLayers, Complex cosAmbient, double sinThetaL,
        double wvl, Complex[] layerN, Complex[] layerNe, out double tpp, out double tss, out Complex tps,
        double thicknessScale = 1.0)
    {
        bool backside = m.IncludeBacksideReflection;
        ComputeSystemMatrices(m, noOfLayers, cosAmbient, sinThetaL, wvl, layerN, layerNe, out Mat2 Sp, out Mat2 Ss,
            thicknessScale);
        Complex tfP = Complex.One / Sp.a00, tfS = Complex.One / Ss.a00;     // ambient → substrate
        Complex rfP = -Sp.a01 / Sp.a00, rfS = -Ss.a01 / Ss.a00;             // front stack seen from inside

        int subIdx = 0;
        while (subIdx < noOfLayers && !m.Layers[subIdx].IsSubstrate) subIdx++;
        if (subIdx >= noOfLayers) { tpp = tss = 0; tps = Complex.Zero; return; }   // no substrate: nothing transmits
        Complex nSub = layerN[subIdx];
        Complex sinThetaLSq = new Complex(sinThetaL * sinThetaL, 0);
        Complex cosSubS = Complex.Sqrt(Complex.One - sinThetaLSq / (nSub * nSub));
        Complex cosSubP = cosSubS;
        if (layerNe != null && layerNe[subIdx] != Complex.Zero)
        {
            Complex neSub = layerNe[subIdx];
            cosSubP = Complex.Sqrt(Complex.One - sinThetaLSq / (neSub * neSub));
        }

        // Back surface (with its films) for light leaving the substrate: r_b = S10/S00, t_b = 1/S00.
        ComputeBacksideMatrices(m, noOfLayers, layerN, nSub, cosSubS, cosSubP, cosAmbient, sinThetaLSq, wvl,
            out Mat2 Bp, out Mat2 Bs);
        Complex rbP = Bp.a10 / Bp.a00, rbS = Bs.a10 / Bs.a00;
        Complex tbP = Complex.One / Bp.a00, tbS = Complex.One / Bs.a00;

        // Single-pass intensity attenuation and p-s retardation through the substrate (as in ComputeCoherency).
        double dSub = m.Layers[subIdx].Thickness.Value;
        double aS = Math.Exp(4.0 * Math.PI * (nSub * cosSubS).Imaginary * dSub / wvl);
        double aP = Math.Exp(4.0 * Math.PI * (nSub * cosSubP).Imaginary * dSub / wvl);
        double singlePassRetardation = (2.0 * Math.PI * dSub / wvl) * (nSub * (cosSubP - cosSubS)).Real;
        // e^(−i·retardation): a wave advances as e^(−iβ) (see ComputeCoherency)
        Complex gPassPS = Math.Sqrt(aP * aS) * Complex.Exp(-Complex.ImaginaryOne * singlePassRetardation);
        Complex gRoundPS = (aP * aS) * Complex.Exp(-Complex.ImaginaryOne * 2.0 * singlePassRetardation);

        Complex fwdP = tfP * tbP, fwdS = tfS * tbS;
        double fwdP2 = fwdP.Real * fwdP.Real + fwdP.Imaginary * fwdP.Imaginary;
        double fwdS2 = fwdS.Real * fwdS.Real + fwdS.Imaginary * fwdS.Imaginary;
        tpp = fwdP2 * aP;
        tss = fwdS2 * aS;
        tps = fwdP * Complex.Conjugate(fwdS) * gPassPS;
        if (!backside) return;

        // Beams after k >= 1 internal round trips, scaled like the reflected backside beams by the collected fraction
        // (they leave the plate laterally displaced and may miss the detector).
        double collected = Math.Clamp((m.BacksidePercent?.Value ?? 100.0) / 100.0, 0, 1);
        Complex loopP = rfP * rbP, loopS = rfS * rbS;
        double denP = 1.0 - (loopP.Real * loopP.Real + loopP.Imaginary * loopP.Imaginary) * aP * aP;
        double denS = 1.0 - (loopS.Real * loopS.Real + loopS.Imaginary * loopS.Imaginary) * aS * aS;
        Complex denPS = Complex.One - loopP * Complex.Conjugate(loopS) * gRoundPS;
        if (denP < 1e-12 || denS < 1e-12) return;
        tpp *= 1 + collected * (1 / denP - 1);
        tss *= 1 + collected * (1 / denS - 1);
        tps *= 1 + collected * (Complex.One / denPS - 1);
    }

    /// <summary>Optical constants of every layer of <paramref name="m"/> (front stack, then backside films) at
    /// <paramref name="wavelengths"/>: N[layer][wavelength], and Ne for uniaxial layers (null otherwise). Coupled
    /// layers and EMA constituents resolve against any other layer (<see cref="LayerChain"/>), as in the forward model.</summary>
    internal static (Complex[][] N, Complex[][] Ne) LayerConstants(ModelObject m, double[] wavelengths)
    {
        var chain = LayerChain.For(m, wavelengths).ComputeAll();
        return (chain.N, chain.Ne);
    }
}
