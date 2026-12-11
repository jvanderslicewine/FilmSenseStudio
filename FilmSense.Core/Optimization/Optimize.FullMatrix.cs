#nullable disable
using System;
using System.Collections.Generic;
using System.Numerics;
using FilmSenseStudio.Model;
using FilmSenseStudio.Model.Context;

namespace FilmSenseStudio.Optimization;

/// <summary>
/// The 4×4 forward model (<see cref="Berreman"/>) for a stack with in-plane anisotropy: a uniaxial layer whose optic
/// axis is off the surface normal, or a biaxial layer. It follows the 2×2 model step for step (layer order, graded
/// slices, roughness thickness accounting, thickness non-uniformity, angle spread, LED averaging, backside light,
/// transmission), so a stack without such a layer gives the same numbers either way; what it returns is the sample's
/// whole Mueller matrix instead of the three coherency sums an isotropic sample needs.
/// </summary>
public partial class Optimize
{
    /// <summary>A layer of <paramref name="m"/> (front or backside) needs the 4×4 model.</summary>
    public static bool NeedsFullMatrix(ModelObject m)
    {
        if (m?.Layers == null) return false;
        foreach (var layer in m.Layers)
            if (layer.Material is UniaxialModel { NeedsFullMatrix: true }) return true;
        if (m.BacksideLayers != null)
            foreach (var layer in m.BacksideLayers)
                if (layer.Material is UniaxialModel { NeedsFullMatrix: true }) return true;
        return false;
    }

    /// <summary>What one evaluation of the 4×4 model needs besides the layers' ordinary and extraordinary indices:
    /// per layer (combined index, <see cref="TotalLayerCount"/>) whether it needs the general solution, its rotation
    /// and, for a biaxial layer, its y′ index on the measurement grid and on the LED grid.</summary>
    private sealed class FullMatrixSetup
    {
        public bool[] General;
        public double[][] Rotation;
        public bool[] Biaxial;
        public Complex[][] Ny, NyQuad;
        public int StealBelow = -1;
        public double StealHalf;
        public int MaxSlabs;
    }

    private FullMatrixSetup BuildFullMatrixSetup(ModelObject m, WavelengthSet at, Complex[][] n, Complex[][] ne, Complex[][] nQuad,
        Complex[][] neQuad)
    {
        int total = TotalLayerCount(m);
        var s = new FullMatrixSetup
        {
            General = new bool[total],
            Rotation = new double[total][],
            Biaxial = new bool[total],
            Ny = new Complex[total][],
            NyQuad = new Complex[total][],
        };

        LayerChain main = null, led = null;
        LayerChain Known(double[] grid, Complex[][] kn, Complex[][] kne)
        {
            var chain = LayerChain.For(m, grid);
            for (int l = 0; l < total; l++) chain.Use(l, kn[l], kne?[l]);
            return chain;
        }

        int slabs = 2;
        for (int l = 0; l < total; l++)
        {
            var layer = LayerAt(m, l);
            slabs += layer.Material is GradedModel g ? Math.Max(1, g.SliceCount) : 1;
            if (layer.Material is not UniaxialModel { NeedsFullMatrix: true } uni) continue;
            s.General[l] = true;
            s.Rotation[l] = new double[9];
            uni.FillRotation(s.Rotation[l]);
            if (!uni.Biaxial) continue;
            s.Biaxial[l] = true;
            // the y′ index, with every other layer's constants at hand for a material that reads them
            s.Ny[l] = uni.CalculateYOpticalConstants(at.Main, main ??= Known(at.Main, n, ne)).N;
            if (nQuad != null && at.Grid != null)
                s.NyQuad[l] = uni.CalculateYOpticalConstants(at.Grid, led ??= Known(at.Grid, nQuad, neQuad)).N;
        }
        s.MaxSlabs = slabs;

        // roughness-inclusive thickness accounting, as in ComputeSystemMatrices
        if (m.RoughnessStealingEnabled ?? Services.AnalysisSettings.Current.RoughnessStealing)
        {
            for (int l = m.Layers.Count - 1; l >= 0; l--)
            {
                if (m.Layers[l].Material is EMAModel { IsRoughness: true })
                {
                    s.StealBelow = l - 1;
                    s.StealHalf = 0.5 * m.Layers[l].Thickness.Value;
                    break;
                }
            }
        }
        return s;
    }

    /// <summary>Work arrays of the 4×4 model for one thread.</summary>
    private sealed class FullMatrixWork
    {
        public readonly Berreman.Scratch Scratch = new();
        public readonly Berreman.Modes[] Front, Back;                 // ambient, films, substrate (and the reverse below it)
        public readonly double[] FrontThickness, BackThickness;
        public readonly Berreman.Modes Ambient = new(), Substrate = new(), SubstrateNear = new();
        public readonly BandWork Band = new();
        public readonly Complex[] LayerN, LayerNe, LayerNy;           // every layer's indices at the wavelength in hand
        public readonly Complex[] F = new Complex[16], Node = new Complex[16];

        public FullMatrixWork(int maxSlabs, int totalLayers)
        {
            Front = new Berreman.Modes[maxSlabs + 2];
            Back = new Berreman.Modes[maxSlabs + 2];
            FrontThickness = new double[maxSlabs + 2];
            BackThickness = new double[maxSlabs + 2];
            LayerN = new Complex[totalLayers];
            LayerNe = new Complex[totalLayers];
            LayerNy = new Complex[totalLayers];
        }
    }

    /// <summary>What <see cref="ComputeModel()"/> returns when the 4×4 model ran: besides Psi, Delta, N, C, S and
    /// depolarization, the sample's Mueller matrix per angle and fitted wavelength (16 elements, row-major, normalized
    /// to m11; all zero but m11 where the stack could not be solved).</summary>
    private sealed class MuellerResult : Dictionary<double, (double[] psi, double[] delta, double[] Nmod, double[] Cmod, double[] Smod, double[] Dmod)>
    {
        public readonly Dictionary<double, double[][]> Elements;

        public MuellerResult(int capacity) : base(capacity) => Elements = new Dictionary<double, double[][]>(capacity);
    }

    /// <summary>The model's Mueller matrix in a result of <see cref="ComputeModel()"/>: per angle, at each fitted
    /// wavelength its 16 elements (row-major, normalized to m11). Null when the result is the 2×2 model's (then N, C, S
    /// and depolarization say all there is: <see cref="Data.MuellerData.IsotropicElement"/>).</summary>
    public static IReadOnlyDictionary<double, double[][]> MuellerElements(
        Dictionary<double, (double[] psi, double[] delta, double[] Nmod, double[] Cmod, double[] Smod, double[] Dmod)> calc)
        => (calc as MuellerResult)?.Elements;

    /// <summary>
    /// One LED's band over a thick anisotropic substrate (<see cref="BuildBandShares"/>), for one thread: per sample
    /// of the angle spread, whether the band needs shares and each quadrature node's shares.
    /// </summary>
    private sealed class BandWork
    {
        public bool[] On = new bool[1];
        public double[][] Share = new double[1][];                    // per angle: nodes × PhaseGrid² shares
        public double[] Down = [], Up = [], RateDown = [], RateUp = [];   // per node: the two phases and their turn per interval
        public sbyte[] SignDown = [], SignUp = [];                   // per node: −1 where its own two waves come in the other order
        public Complex[] Sum = [];                                    // nodes × harmonics: each harmonic's integral over the band

        public void Angles(int count)
        {
            if (On.Length >= count) return;
            On = new bool[count];
            Array.Resize(ref Share, count);
        }

        public void Nodes(int count, int harmonics)
        {
            if (Down.Length < count)
            {
                Down = new double[count]; Up = new double[count];
                RateDown = new double[count]; RateUp = new double[count];
                SignDown = new sbyte[count]; SignUp = new sbyte[count];
            }
            if (Sum.Length < count * harmonics) Sum = new Complex[count * harmonics];
        }
    }

    /// <summary>The medium of layer <paramref name="l"/> at one wavelength, from its indices (N = n − ik) turned to
    /// this evaluation's orientation. <see cref="Berreman"/> works with the complex conjugate.</summary>
    private static Berreman.Medium MediumOf(FullMatrixSetup s, int l, Complex no, Complex ne, Complex ny, double thickness)
    {
        Complex ex = Complex.Conjugate(no * no);
        var med = new Berreman.Medium { Thickness = thickness };
        if (!s.General[l])
        {
            med.Exx = med.Eyy = med.Ezz = ex;
            if (ne != Complex.Zero)
            {
                med.Kind = Berreman.MediumKind.UniaxialNormal;
                med.Ezz = Complex.Conjugate(ne * ne);
            }
            return med;
        }

        Complex ey = s.Biaxial[l] && ny != Complex.Zero ? Complex.Conjugate(ny * ny) : ex;
        Complex ez = ne != Complex.Zero ? Complex.Conjugate(ne * ne) : ex;
        var r = s.Rotation[l];
        med.Kind = Berreman.MediumKind.General;
        med.Exx = r[0] * r[0] * ex + r[1] * r[1] * ey + r[2] * r[2] * ez;
        med.Exy = r[0] * r[3] * ex + r[1] * r[4] * ey + r[2] * r[5] * ez;
        med.Exz = r[0] * r[6] * ex + r[1] * r[7] * ey + r[2] * r[8] * ez;
        med.Eyy = r[3] * r[3] * ex + r[4] * r[4] * ey + r[5] * r[5] * ez;
        med.Eyz = r[3] * r[6] * ex + r[4] * r[7] * ey + r[5] * r[8] * ez;
        med.Ezz = r[6] * r[6] * ex + r[7] * r[7] * ey + r[8] * r[8] * ez;
        return med;
    }

    /// <summary>
    /// Adds <paramref name="weight"/> × the coherency (Σ J ⊗ J*, <see cref="Berreman.AddCoherency"/>) of the reflected
    /// — or, with <paramref name="transmission"/>, transmitted — light at one wavelength and angle to
    /// <paramref name="f"/>. With <paramref name="plate"/> the substrate is a thick plate: its back surface (with the
    /// backside films) sends light back, added incoherently and scaled by the model's backside percentage, as in
    /// <see cref="ComputeCoherency"/>; transmission always crosses it. With <paramref name="share"/> the wavelength is
    /// a node of an LED's band whose phases through an anisotropic substrate the nodes alone cannot follow: the plate
    /// is taken at turned phases with the node's shares (<see cref="BuildBandShares"/>, PhaseGrid² of them from
    /// <paramref name="shareAt"/>), which hold the node's quadrature weight. False (nothing added) when the stack
    /// could not be solved.
    /// </summary>
    private static bool AddFullMatrixCoherency(ModelObject m, FullMatrixSetup s, FullMatrixWork wk, int noOfLayers,
        double sinThetaL, double wvl, Complex[] layerN, Complex[] layerNe, Complex[] layerNy,
        bool transmission, bool plate, double thicknessScale, double[] share, int shareAt, Complex[] f, double weight)
    {
        var scratch = wk.Scratch;
        Complex K = sinThetaL;
        double k0 = 2.0 * Math.PI / wvl;

        var ambientMedium = new Berreman.Medium { Kind = Berreman.MediumKind.Isotropic, Exx = Complex.One, Eyy = Complex.One, Ezz = Complex.One };
        if (!Berreman.SolveModes(ambientMedium, K, wk.Ambient, scratch)) return false;

        // the bottom layer is the medium the front stack sits on (the substrate), as in ComputeSystemMatrices
        Complex Ny(int l) => layerNy != null ? layerNy[l] : Complex.Zero;
        var substrate = MediumOf(s, 0, layerN[0], layerNe != null ? layerNe[0] : Complex.Zero, Ny(0), 0.0);
        if (!Berreman.SolveModes(substrate, K, wk.Substrate, scratch)) return false;

        // front films from the top down (graded layers in slices)
        int count = 0;
        var front = wk.Front;
        var filmModes = scratch.ModesFor(s.MaxSlabs);
        front[0] = wk.Ambient;
        for (int i = noOfLayers - 1; i >= 1; i--)
        {
            var layer = m.Layers[i];
            bool isSubstrate = layer.IsSubstrate;
            GradedModel graded = isSubstrate ? null : layer.Material as GradedModel;
            int slices = graded?.SliceCount ?? 1;
            double dLayer = layer.Thickness.Value;
            if (i == s.StealBelow) dLayer = Math.Max(0.0, dLayer - s.StealHalf);
            double sliceThickness = isSubstrate ? 0.0 : dLayer * thicknessScale / slices;
            Complex baseNe = layerNe != null ? layerNe[i] : Complex.Zero;
            for (int j = 0; j < slices; j++)
            {
                Complex no = graded != null ? graded.SliceIndex(layerN[i], j, slices) : layerN[i];
                Complex ne = baseNe == Complex.Zero ? Complex.Zero : graded != null ? graded.SliceIndex(baseNe, j, slices) : baseNe;
                var med = MediumOf(s, i, no, ne, Ny(i), sliceThickness);
                count++;
                if (!Berreman.SolveModes(med, K, filmModes[count - 1], scratch)) return false;
                front[count] = filmModes[count - 1];
                wk.FrontThickness[count] = sliceThickness;
            }
        }
        front[count + 1] = wk.Substrate;

        bool substrateIsPlate = (plate || transmission) && m.Layers[0].IsSubstrate;
        if (!Berreman.StackScattering(front, wk.FrontThickness, count, k0, substrateIsPlate, scratch,
                out var rf, out var tf, out var tpf, out var rpf))
            return false;

        if (!substrateIsPlate)
        {
            if (transmission) return true;   // no substrate to cross: nothing transmits (as the 2×2 model)
            Berreman.AddCoherency(f, rf, weight);
            return true;
        }

        // back surface: substrate → backside films (nearest the substrate first) → ambient below
        int backCount = m.BacksideLayers?.Count ?? 0;
        var back = wk.Back;
        back[0] = wk.Substrate;
        for (int j = 0; j < backCount; j++)
        {
            int l = noOfLayers + j;
            var med = MediumOf(s, l, layerN[l], layerNe != null ? layerNe[l] : Complex.Zero, Ny(l), m.BacksideLayers[j].Thickness.Value);
            var slot = scratch.ModesFor(s.MaxSlabs + backCount)[s.MaxSlabs + j];
            if (!Berreman.SolveModes(med, K, slot, scratch)) return false;
            back[j + 1] = slot;
            wk.BackThickness[j + 1] = med.Thickness;
        }
        back[backCount + 1] = wk.Ambient;
        if (!Berreman.StackScattering(back, wk.BackThickness, backCount, k0, false, scratch,
                out var rb, out var tb, out _, out _))
            return false;

        double collected = plate ? Math.Clamp((m.BacksidePercent?.Value ?? 100.0) / 100.0, 0, 1) : 0.0;

        // across the substrate: down waves decay top to bottom, up waves bottom to top
        var q = wk.Substrate.Q;
        double x = k0 * m.Layers[0].Thickness.Value;
        Complex pd0 = Berreman.Phase(q[0], x), pd1 = Berreman.Phase(q[1], x);
        Complex pu0 = Berreman.Phase(-q[2], x), pu1 = Berreman.Phase(-q[3], x);

        if (share == null)
        {
            Berreman.AddPlate(f, weight, transmission, collected, rf, tf, tpf, rpf, rb, tb, pd0, pd1, pu0, pu1, scratch);
            return true;
        }

        // A node of an LED band (BuildBandShares): the plate over a whole turn of the phase between its two down
        // waves and, when light reflected at the back is collected, of the phase between its two up waves.
        bool both = collected > 0;
        for (int a = 0; a < PhaseGrid; a++)
        {
            Complex down = pd0 * PhaseTurn[a];
            for (int b = 0; b < (both ? PhaseGrid : 1); b++)
            {
                double part = share[shareAt + a * PhaseGrid + b];
                if (part == 0) continue;
                Berreman.AddPlate(f, weight * part, transmission, collected, rf, tf, tpf, rpf, rb, tb,
                    down, pd1, both ? pu0 * PhaseTurn[b] : pu0, pu1, scratch);
            }
        }
        return true;
    }

    // An LED's band over a thick anisotropic substrate.
    //
    // What the plate sends out depends on two phases, each with period 2π: between its two down waves and between
    // its two up waves. Over an LED's band they can turn many times while everything else about the sample hardly
    // changes, so the quadrature nodes alone cannot follow them (from about a quarter turn between nodes on, node
    // sampling is plainly wrong). The plate's output is therefore taken as a double Fourier series in the two phases
    // and each harmonic averaged over the band for itself:
    //   - the constant harmonic gets the nodes' quadrature weights, exactly as a sample without such phases;
    //   - every other harmonic is integrated over the band with the LED's lineshape, its amplitude interpolated
    //     between the nodes by the cubic through the four nodes around (the basis the FS-1 node weights come from,
    //     so a harmonic that does not turn gets the node weights back), and its phase, interpolated the same way,
    //     integrated exactly within each step, however fast it turns;
    //   - a harmonic that turns slowly at a node (below BlendStart per interval) is taken at the node itself, with
    //     a smooth change to the integral up to BlendEnd, so a slow substrate gives what node sampling gives.
    // The harmonics come from PhaseGrid evaluations per phase (PhaseGrid², or PhaseGrid when only the down phase
    // matters): each node's part of the LED average is a set of shares of those evaluations.
    // Checked against dense integration over the lineshape: a few 1e-4 of a Mueller element or better from thin
    // plates to 50 mm, with and without films, for both node sets.
    private const int PhaseGrid = 7;             // evaluations per phase over a turn: harmonics up to PhaseHarmonics
    private const int PhaseHarmonics = 3;
    private const int BandSteps = 8;             // Simpson steps per node interval
    private const double BlendStart = 0.1;       // rad per interval: below, a harmonic is taken at the node
    private const double BlendEnd = 0.4;         // above, integrated over the band (smooth change between)

    private static readonly Complex[] PhaseTurn = BuildPhaseTurn();

    private static Complex[] BuildPhaseTurn()
    {
        var turn = new Complex[PhaseGrid];
        for (int a = 0; a < PhaseGrid; a++) turn[a] = Complex.FromPolarCoordinates(1.0, 2.0 * Math.PI * a / PhaseGrid);
        return turn;
    }

    // The harmonics (α of the down phase, β of the up phase) kept, one of each pair of opposites (the other is its
    // complex conjugate): first those of the down phase alone, which is all there is without light from the back.
    private static readonly sbyte[] HarmonicDown = BuildHarmonics(false), HarmonicUp = BuildHarmonics(true);
    private const int HarmonicsDownOnly = PhaseHarmonics;

    private static sbyte[] BuildHarmonics(bool up)
    {
        var list = new List<sbyte>();
        for (int alpha = 1; alpha <= PhaseHarmonics; alpha++) list.Add((sbyte)(up ? 0 : alpha));
        for (int beta = 1; beta <= PhaseHarmonics; beta++) list.Add((sbyte)(up ? beta : 0));
        for (int alpha = 1; alpha <= PhaseHarmonics; alpha++)
            for (int beta = -PhaseHarmonics; beta <= PhaseHarmonics; beta++)
                if (beta != 0) list.Add((sbyte)(up ? beta : alpha));
        return list.ToArray();
    }

    private static double ShapeAt(Data.LedLineshape shape, double wavelength)
    {
        double v = shape.Evaluate(wavelength);
        return double.IsFinite(v) && v > 0 ? v : 0.0;
    }

    /// <summary>The Lagrange basis of <paramref name="count"/> (2 to 4) equally spaced points at 0, 1, … at
    /// <paramref name="u"/>.</summary>
    private static void LagrangeBasis(double u, int count, Span<double> basis)
    {
        if (count == 4)
        {
            double u1 = u - 1, u2 = u - 2, u3 = u - 3;
            basis[0] = -u1 * u2 * u3 / 6; basis[1] = u * u2 * u3 / 2; basis[2] = -u * u1 * u3 / 2; basis[3] = u * u1 * u2 / 6;
        }
        else if (count == 3)
        {
            basis[0] = (u - 1) * (u - 2) / 2; basis[1] = -u * (u - 2); basis[2] = u * (u - 1) / 2;
        }
        else
        {
            basis[0] = 1 - u; basis[1] = u;
        }
    }

    /// <summary>
    /// Each quadrature node's shares of one LED's average at one angle, for a thick anisotropic substrate (see above):
    /// node q's are <paramref name="share"/>[q·PhaseGrid² + a·PhaseGrid + b] for the plate with the phase between its
    /// two down waves turned by a/PhaseGrid of a turn and that between its up waves by b/PhaseGrid (b = 0 only when
    /// no light reflected at the back is collected); they add up to the node's quadrature weight. The nodes
    /// (<paramref name="nodes"/>, equally spaced, with the substrate's indices from <paramref name="at"/> on) carry
    /// the weights <paramref name="weights"/>. The nodes are <paramref name="moved"/> nm from where the lineshape
    /// <paramref name="shape"/> has them (the model's wavelength shift moves an LED's band as a whole). False when the
    /// nodes' weights alone do: no thick substrate that light crosses, an isotropic one, or phases slow enough for the
    /// nodes.
    /// </summary>
    private static bool BuildBandShares(ModelObject m, FullMatrixSetup s, FullMatrixWork wk, double sinThetaL,
        double[] nodes, double[] weights, Data.LedLineshape shape, double moved, Complex[] no, Complex[] ne, Complex[] ny, int at,
        bool transmission, bool plate, ref double[] share)
    {
        const int G = PhaseGrid, H = PhaseHarmonics;
        int n = nodes.Length;
        if (n < 2 || shape == null || !m.Layers[0].IsSubstrate) return false;
        bool both = plate && (m.BacksidePercent?.Value ?? 100.0) > 0;      // light reflected at the back is collected
        if (!both && !transmission) return false;
        if (!s.General[0] && (ne == null || ne[at] == Complex.Zero)) return false;   // isotropic: its waves travel in step

        int count = both ? HarmonicDown.Length : HarmonicsDownOnly;
        var band = wk.Band;
        band.Nodes(n, count);
        double[] down = band.Down, up = band.Up, rateDown = band.RateDown, rateUp = band.RateUp;
        sbyte[] signDown = band.SignDown, signUp = band.SignUp;

        // the two phases at every node, followed from node to node (the same two waves: paired by their wavevectors)
        Complex K = sinThetaL;
        double thickness = m.Layers[0].Thickness.Value;
        var modes = wk.SubstrateNear;
        Complex p0 = default, p1 = default, p2 = default, p3 = default;
        int sd = 1, su = 1;
        for (int q = 0; q < n; q++)
        {
            var medium = MediumOf(s, 0, no[at + q], ne != null ? ne[at + q] : Complex.Zero, ny != null ? ny[at + q] : Complex.Zero, 0.0);
            if (!Berreman.SolveModes(medium, K, modes, wk.Scratch)) return false;
            var v = modes.Q;
            if (q > 0)
            {
                if ((v[0] - p0).Magnitude + (v[1] - p1).Magnitude > (v[0] - p1).Magnitude + (v[1] - p0).Magnitude) sd = -sd;
                if ((v[2] - p2).Magnitude + (v[3] - p3).Magnitude > (v[2] - p3).Magnitude + (v[3] - p2).Magnitude) su = -su;
            }
            p0 = v[0]; p1 = v[1]; p2 = v[2]; p3 = v[3];
            double x = 2.0 * Math.PI / nodes[q] * thickness;
            down[q] = sd * x * (v[0] - v[1]).Real;
            up[q] = both ? su * x * (v[3] - v[2]).Real : 0.0;
            signDown[q] = (sbyte)sd;
            signUp[q] = (sbyte)su;
        }

        // how far they turn per node interval; slow enough everywhere for the nodes themselves: nothing to do
        double fastest = 0;
        for (int q = 0; q < n; q++)
        {
            int lo = Math.Max(0, q - 1), hi = Math.Min(n - 1, q + 1);
            rateDown[q] = (down[hi] - down[lo]) / (hi - lo);
            rateUp[q] = (up[hi] - up[lo]) / (hi - lo);
            fastest = Math.Max(fastest, H * (Math.Abs(rateDown[q]) + Math.Abs(rateUp[q])));
        }
        if (!(fastest > BlendStart)) return false;

        // every harmonic's integral over the band, split between the nodes by the cubic basis: Simpson steps, the
        // lineshape times a node's basis quadratic over a step, the phase straight across it
        var sum = band.Sum;
        Array.Clear(sum, 0, n * count);
        int stencil = Math.Min(4, n);
        double step = (nodes[n - 1] - nodes[0]) / (n - 1);
        Span<double> la = stackalloc double[4], lb = stackalloc double[4], lc = stackalloc double[4];
        Span<double> g0 = stackalloc double[4], g1 = stackalloc double[4], g2 = stackalloc double[4];
        Span<Complex> midD = stackalloc Complex[H + 1], turnD = stackalloc Complex[H + 1];
        Span<Complex> midU = stackalloc Complex[2 * H + 1], turnU = stackalloc Complex[2 * H + 1];
        double total = 0;
        double lineC = ShapeAt(shape, nodes[0] - moved);
        for (int i = 0; i < n - 1; i++)
        {
            int j0 = Math.Clamp(i - 1, 0, n - stencil);
            for (int k = 0; k < BandSteps; k++)
            {
                double xb = i + (k + 0.5) / BandSteps, xc = i + (k + 1.0) / BandSteps;
                LagrangeBasis(i + (double)k / BandSteps - j0, stencil, la);
                LagrangeBasis(xb - j0, stencil, lb);
                LagrangeBasis(xc - j0, stencil, lc);
                double lineA = lineC, lineB = ShapeAt(shape, nodes[0] + xb * step - moved);
                lineC = ShapeAt(shape, nodes[0] + xc * step - moved);
                total += (lineA + 4 * lineB + lineC) / 3;

                double da = 0, db = 0, dc = 0, ua = 0, ub = 0, uc = 0;
                for (int j = 0; j < stencil; j++)
                {
                    double pd = down[j0 + j], pu = up[j0 + j];
                    da += la[j] * pd; db += lb[j] * pd; dc += lc[j] * pd;
                    ua += la[j] * pu; ub += lb[j] * pu; uc += lc[j] * pu;
                    double ga = lineA * la[j], gb = lineB * lb[j], gc = lineC * lc[j];
                    g0[j] = gb; g1[j] = 0.5 * (gc - ga); g2[j] = 0.5 * (gc + ga) - gb;
                }

                // each phase across the step: its Simpson mean, turning by 2θ; and their multiples
                double thetaD = 0.5 * (dc - da), thetaU = 0.5 * (uc - ua);
                Complex md = Complex.FromPolarCoordinates(1.0, (da + 4 * db + dc) / 6), td = Complex.FromPolarCoordinates(1.0, thetaD);
                midD[0] = turnD[0] = Complex.One;
                for (int a = 1; a <= H; a++) { midD[a] = midD[a - 1] * md; turnD[a] = turnD[a - 1] * td; }
                if (both)
                {
                    Complex mu = Complex.FromPolarCoordinates(1.0, (ua + 4 * ub + uc) / 6), tu = Complex.FromPolarCoordinates(1.0, thetaU);
                    midU[H] = turnU[H] = Complex.One;
                    for (int b = 1; b <= H; b++)
                    {
                        midU[H + b] = midU[H + b - 1] * mu; turnU[H + b] = turnU[H + b - 1] * tu;
                        midU[H - b] = Complex.Conjugate(midU[H + b]); turnU[H - b] = Complex.Conjugate(turnU[H + b]);
                    }
                }

                for (int h = 0; h < count; h++)
                {
                    int alpha = HarmonicDown[h], beta = HarmonicUp[h];
                    Complex e = midD[alpha], t = turnD[alpha];
                    double theta = alpha * thetaD;
                    if (beta != 0) { e *= midU[H + beta]; t *= turnU[H + beta]; theta += beta * thetaU; }

                    // ∫ over the step (−1…1) of 1, t and t² times e^(iθt): the second is i·m1
                    double m0, m1, m2;
                    if (Math.Abs(theta) < 0.05)
                    {
                        double t2 = theta * theta;
                        m0 = 2 * (1 - t2 / 6 + t2 * t2 / 120);
                        m1 = 2 * theta * (1.0 / 3 - t2 / 30 + t2 * t2 / 840);
                        m2 = 2 * (1.0 / 3 - t2 / 10 + t2 * t2 / 168);
                    }
                    else
                    {
                        double sn = t.Imaginary, cs = t.Real;
                        m0 = 2 * sn / theta;
                        m1 = 2 * (sn - theta * cs) / (theta * theta);
                        m2 = 2 * ((theta * theta - 2) * sn + 2 * theta * cs) / (theta * theta * theta);
                    }

                    for (int j = 0; j < stencil; j++)
                        sum[(j0 + j) * count + h] += e * new Complex(g0[j] * m0 + g2[j] * m2, g1[j] * m1);
                }
            }
        }
        if (!(total > 0)) return false;

        // the shares: each harmonic's part for the node (its integral, or the node weight while it turns slowly
        // there) back to the evaluations: share[a, b] = Σ part(α, β)·e^(−2πi(αa + βb)/G) / G², over all harmonics
        if (share == null || share.Length < n * G * G) share = new double[n * G * G];
        Array.Clear(share, 0, n * G * G);
        Span<Complex> part = stackalloc Complex[count];
        int grid = both ? G : 1;
        for (int q = 0; q < n; q++)
        {
            double w = weights[q];
            bool nodeOnly = true;
            for (int h = 0; h < count; h++)
            {
                int alpha = HarmonicDown[h], beta = HarmonicUp[h];
                double speed = Math.Abs(alpha * rateDown[q] + beta * rateUp[q]);
                if (!(speed > BlendStart)) { part[h] = w; continue; }
                nodeOnly = false;
                double u = Math.Min(1.0, (speed - BlendStart) / (BlendEnd - BlendStart));
                Complex integral = sum[q * count + h] / total * Complex.FromPolarCoordinates(1.0, -(alpha * down[q] + beta * up[q]));
                part[h] = w + u * u * (3 - 2 * u) * (integral - w);
            }

            int first = q * G * G;
            if (nodeOnly) { share[first] = w; continue; }
            for (int a = 0; a < G; a++)
                for (int b = 0; b < grid; b++)
                {
                    // the node's own two waves may come in the other order than the phases were followed in
                    double value = w;
                    for (int h = 0; h < count; h++)
                    {
                        int turn = (((signDown[q] * HarmonicDown[h] * a + signUp[q] * HarmonicUp[h] * b) % G) + G) % G;
                        value += 2.0 * (part[h].Real * PhaseTurn[turn].Real + part[h].Imaginary * PhaseTurn[turn].Imaginary);
                    }
                    share[first + a * G + b] = value / (G * grid);
                }
        }
        return true;
    }

    /// <summary>
    /// N, C, S and depolarization as the instrument reports them for a sample with the Mueller matrix
    /// <paramref name="mm"/> (16, row-major, any scale): its reduction assumes an isotropic sample and solves N, C, S
    /// exactly from the light detected with the source polarizer at +45°, then again at −45° when it averages the two
    /// zones (high accuracy), each normalized, the two averaged and normalized again (FS-1 calcNCS, ZoneAveMeas). For an
    /// isotropic sample this is its own N, C, S; for an anisotropic one, what its measurement shows.
    /// </summary>
    internal static void ReduceToNcs(double[] mm, bool zoneAverage, out double n, out double c, out double s, out double depol)
    {
        n = c = s = 0;
        double dop = 0;
        int zones = zoneAverage ? 2 : 1;
        for (int z = 0; z < zones; z++)
        {
            double sg = z == 0 ? 1.0 : -1.0;                 // incident (1, 0, ±1, 0)
            double p = mm[0] + sg * mm[2];
            double nz = -(mm[4] + sg * mm[6]);
            double cz = sg * (mm[8] + sg * mm[10]);
            double sz = -sg * (mm[12] + sg * mm[14]);
            double norm = Math.Sqrt(nz * nz + cz * cz + sz * sz);
            if (!(norm > 0) || !(p > 0)) continue;
            n += nz / norm; c += cz / norm; s += sz / norm;
            dop += norm / p;
        }
        n /= zones; c /= zones; s /= zones; dop /= zones;
        double mag = Math.Sqrt(n * n + c * c + s * s);
        if (mag > 1e-12) { n /= mag; c /= mag; s /= mag; }
        depol = Math.Clamp(1.0 - dop, 0.0, 1.0);
    }
}
