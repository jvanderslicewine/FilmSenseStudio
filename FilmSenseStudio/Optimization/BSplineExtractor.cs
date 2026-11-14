#nullable disable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FilmSenseStudio.Model;

namespace FilmSenseStudio.Optimization;

/// <summary>
/// Builds a Kramers-Kronig B-spline model for a layer by extraction, following the classic
/// transparent-anchored recipe:
///   1. the layer's current (user-confirmed transparent Cauchy) dispersion is converted to a
///      KK-consistent B-spline whose node GRID is laid out once over the full measured wavelength
///      range and never moves again (only node amplitudes are ever adjusted);
///   2. every eps2 node starts at zero; nodes in the transparent (Cauchy-modeled) region are pinned
///      at zero permanently - eps2 &gt;= 0 everywhere, so the result stays physically realistic;
///   3. the nodes above the transparent edge are marched ONE AT A TIME toward the UV: the fit
///      window covers the known region (transparent + already-marched nodes), the next node sits one
///      node spacing outside it, seeded from its lower-energy neighbour's fitted amplitude, and only
///      that node's amplitude is fit; then the window expands by one node spacing and the process
///      repeats until the spline spans the full measured range.
/// EpsInf supplies the constant transparent level and is FREE throughout the march: its seed (the
/// Cauchy's transparent eps1) already contains the KK tail of the absorption being marched in, and
/// the always-in-window transparent region keeps it pinned as it glides down. Anchor nodes beyond
/// the measured UV edge act as Johs &amp; Hale's "external basis functions" (slope-continued as a
/// seed, freed in the polish) with the outermost two pinned at zero so eps2 ties off smoothly. A
/// final full-range polish then reconciles the marched nodes + external nodes jointly with
/// thickness/EpsInf/roughness - the transparent nodes stay pinned at zero.
///
/// The fit itself is supplied by the caller via <paramref name="fitWindow"/> so this core is decoupled
/// from the data plumbing (single-sample Optimize vs multi-sample/reflectance OptimizeMSA) and is
/// directly unit-testable.
/// </summary>
public static class BSplineExtractor
{
    private const double EvNm = 1239.84193;

    public sealed class Options
    {
        /// <summary>Node spacing in eV.</summary>
        public double SpacingEv = 0.25;

        /// <summary>Short-wavelength (UV) edge of the transparent region (nm). Nodes at or below this
        /// energy stay at eps2 = 0; nodes above it are marched into the UV.</summary>
        public double TransparentMinWl = 500.0;

        /// <summary>Full measured span (nm). DataMinWl is the highest measured energy (deep UV edge).</summary>
        public double DataMinWl = 250.0;
        public double DataMaxWl = 1000.0;

        public int MaxIterPerStep = 40;
        public int FinalIter = 60;

        /// <summary>
        /// Run the greedy one-node-at-a-time UV march before the joint polish. The march builds the
        /// absorption gradually with EpsInf frozen (robust for sparse/under-determined data), but with
        /// dense reflectance it is counterproductive: the frozen EpsInf distorts the marched nodes into
        /// a worse starting state than zero, which the polish then has to undo. Set false to skip the
        /// march and fit all in-data nodes jointly from the transparent (eps2=0) seed.
        /// </summary>
        public bool GreedyMarch = true;

        /// <summary>Float the layer thickness during the final full-range polish.</summary>
        public bool FitThicknessInFinal = true;

        /// <summary>
        /// Float a surface-roughness (EMA) layer's thickness during the final full-range polish.
        /// Rough films (e.g. perovskite) reflect less than a smooth surface, especially in the UV; if
        /// the roughness is fixed too thin the fit cannot reach the measured (sub-Fresnel) reflectance
        /// and dumps the error into the film's eps2, corrupting the extracted UV absorption.
        /// </summary>
        public bool FitRoughnessInFinal = true;

        /// <summary>
        /// Free EpsInf during the final full-range polish. (EpsInf is also free during the march
        /// itself: its Cauchy-derived seed contains the KK tail of the absorption being marched in,
        /// and the always-in-window transparent region pins it as it glides down - see MarchAsync.)
        /// </summary>
        public bool FitEpsInfInFinal = true;
    }

    /// <summary>
    /// Converts the layer to a KK B-spline and marches eps2 nodes into the UV.
    /// </summary>
    /// <param name="model">The model whose layer is converted in place.</param>
    /// <param name="layerIndex">Index into <c>model.Layers</c>.</param>
    /// <param name="opt">Marching options.</param>
    /// <param name="fitWindow">Applies the [minWl, maxWl] fit window and runs a fit for up to
    /// <c>maxIter</c> iterations, returning the resulting MSE. The caller owns whether this is a
    /// single-sample or multi-sample fit.</param>
    public static async Task<BSplineModel> MarchAsync(
        ModelObject model, int layerIndex, Options opt,
        Func<double, double, int, Task<double>> fitWindow,
        Action<string> progress = null, CancellationToken ct = default)
    {
        if (model == null) throw new ArgumentNullException(nameof(model));
        if (layerIndex < 0 || layerIndex >= model.Layers.Count) throw new ArgumentOutOfRangeException(nameof(layerIndex));
        if (fitWindow == null) throw new ArgumentNullException(nameof(fitWindow));
        opt ??= new Options();
        if (!(opt.SpacingEv > 0)) opt.SpacingEv = 0.25;

        // 1) Convert the current dispersion (e.g. a Cauchy transparent fit) to a seeded B-spline.
        double minEv = EvNm / opt.DataMaxWl;
        double maxEv = EvNm / opt.DataMinWl;
        var src = model.Layers[layerIndex].Material;
        var bsp = BSplineModel.SeedFromDispersion(src, minEv, maxEv, opt.SpacingEv, kkConsistent: true);

        // Preserve an index-gradient wrapper: the gradient is part of the film's STRUCTURE (found by
        // the transparent anchor), not of the dispersion being replaced. It stays frozen during the
        // extraction; the oscillator stages refit it.
        if (src is GradedModel gradedSrc)
        {
            var wrap = new GradedModel(bsp)
            {
                Type = gradedSrc.Type,
                Profile = gradedSrc.Profile,
            };
            wrap.Inhomogeneity.Value = gradedSrc.Inhomogeneity.Value;
            wrap.Inhomogeneity.Fit = false;
            wrap.TopPercent.Value = gradedSrc.TopPercent.Value;
            wrap.TopPercent.Fit = false;
            wrap.BottomPercent.Value = gradedSrc.BottomPercent.Value;
            wrap.BottomPercent.Fit = false;
            wrap.ShapeRate.Value = gradedSrc.ShapeRate.Value;
            wrap.ShapePower.Value = gradedSrc.ShapePower.Value;
            wrap.ShapeSteepness.Value = gradedSrc.ShapeSteepness.Value;
            wrap.Slices.Value = gradedSrc.Slices.Value;
            model.Layers[layerIndex].Material = wrap;
        }
        else
        {
            model.Layers[layerIndex].Material = bsp;
        }

        var en = bsp.Params.NodeEnergies;
        var nodes = bsp.Params.Eps2Nodes;
        if (en == null || en.Length == 0 || nodes.Count != en.Length) return bsp;

        double e0 = EvNm / opt.TransparentMinWl;  // UV edge of the transparent region
        double eMaxData = EvNm / opt.DataMinWl;    // highest measured energy

        // 2) Start every eps2 node at zero and fixed; freeze the thickness for the march (the
        // transparent Cauchy fit pinned it). EpsInf is FREE throughout the march: the seed value is
        // the Cauchy's full transparent eps1, which already CONTAINS the Kramers-Kronig tail of the
        // in-range absorption about to be marched in - if EpsInf stayed frozen, every node would have
        // to satisfy a transparent eps1 that is double-counted, which distorts the marched amplitudes
        // beyond what the polish can recover on strong absorbers (TiO2: strands at MSE 150). The
        // transparent region is always inside the fit window ("we know the answer there"), so EpsInf
        // is well-pinned and simply glides down as the nodes' KK contribution grows.
        foreach (var p in nodes) { p.Value = 0.0; p.Fit = false; }
        bsp.Params.EpsInf.Fit = true;
        model.Layers[layerIndex].Thickness.Fit = false;
        foreach (var l in model.Layers)
            if (l.Material is EMAModel { IsRoughness: true }) l.Thickness.Fit = false;   // roughness re-freed in the polish

        // 3) March the UV nodes (ascending energy), adding ONE node per step (optional - see
        // Options.GreedyMarch): the new node is seeded from its lower-energy neighbour's fitted
        // amplitude, the window expands one node spacing to cover it, and every node added so far
        // keeps fitting. The already-added nodes MUST stay free: Kramers-Kronig is nonlocal, so an
        // early node's amplitude cannot be finalized before the absorption above it is known -
        // while the window is still mostly transparent, the observed eps1 dispersion slope can only
        // be produced by the KK tail of the first free node, which therefore spikes (verified on
        // TiO2: a frozen-predecessor march bakes in a 4-10 eps2 spike at the band edge and strands
        // the fit at Fit Diff ~150); as the window reaches the real absorption, the cumulative
        // refit redistributes that weight onto the true band.
        int lastFitIdx = -1;
        if (opt.GreedyMarch)
        {
            for (int j = 0; j < en.Length; j++)
            {
                if (ct.IsCancellationRequested) break;
                if (en[j] <= e0) continue;             // transparent / IR side: stays at zero
                if (en[j] > eMaxData) break;           // beyond the data: handled as an anchor below

                nodes[j].Fit = true;

                // Warm start from the lower-energy neighbour (continuity along the absorption curve).
                double prev = j > 0 ? nodes[j - 1].Value : 0.0;
                if (nodes[j].Value <= 0.0) nodes[j].Value = prev;

                // Fit window: the known region (transparent range + already-marched nodes) EXPANDED by
                // one node spacing to just cover the new node - the node starts outside the known
                // region and the window grows one node width per step, per the extraction recipe. The
                // window must reach the node's energy: determining an amplitude from its basis/KK tails
                // alone is ill-conditioned and strands the march (verified: MSE 285 vs 6 on synthetic
                // data). The long-wavelength fringes always stay in (they pin n*d).
                double winShort = EvNm / Math.Min(eMaxData, en[j]);
                progress?.Invoke($"B-spline node {en[j]:F2} eV");
                await fitWindow(winShort, opt.DataMaxWl, opt.MaxIterPerStep);
                lastFitIdx = j;
            }

            bsp.Params.EpsInf.Fit = false;   // re-freed below per Options.FitEpsInfInFinal

            // 4) UV termination per Johs & Hale (pss (a) 205, 715 (2008), §4). The clamped basis holds
            // the LAST node's value right up to the final knot, so leaving the anchors at a rising
            // extrapolation ends eps2 in a cliff whose Kramers-Kronig image is spurious eps1 structure
            // at the UV data edge (the paper's Fig. 3 problem). Instead: the anchor nodes beyond the
            // measured edge act as the paper's "external basis functions" carrying the above-range
            // absorption - seed them by continuing the band edge's local slope - while the OUTERMOST
            // TWO nodes are pinned to zero so eps2 ties off smoothly (a discontinuous termination has
            // no KK transform).
            if (lastFitIdx >= 0)
            {
                double last = nodes[lastFitIdx].Value;
                double prevV = lastFitIdx > 0 ? nodes[lastFitIdx - 1].Value : last;
                double dE = lastFitIdx > 0 ? (en[lastFitIdx] - en[lastFitIdx - 1]) : 1.0;
                double slope = dE > 1e-9 ? Math.Max(0.0, (last - prevV) / dE) : 0.0;
                for (int i = 0; i < en.Length; i++)
                    if (en[i] > eMaxData)
                    {
                        bool tieOff = i >= en.Length - 2;
                        double ext = last + slope * (en[i] - en[lastFitIdx]);
                        nodes[i].Value = tieOff ? 0.0 : Math.Clamp(ext, 0.0, nodes[i].Max);
                        nodes[i].Fit = false;
                    }
            }
        }

        // 5) Final full-range polish: thickness (optional), EpsInf (optional), any roughness (EMA)
        // thickness (optional) and all freed nodes co-adjust to reconcile KK consistency with the
        // interference fringes and the (sub-Fresnel) reflectance level.
        if (!ct.IsCancellationRequested)
        {
            if (opt.FitThicknessInFinal) model.Layers[layerIndex].Thickness.Fit = true;
            if (opt.FitEpsInfInFinal) bsp.Params.EpsInf.Fit = true;

            // Free the marched (absorbing-region) nodes jointly for the polish; a joint fit against
            // the dense data reaches the optimum the greedy march alone cannot. The transparent-region
            // nodes stay PINNED at eps2 = 0: the user confirmed that region is transparent with the
            // Cauchy fit, so any eps2 the polish would put there is unphysical compensation. The
            // EXTERNAL (above-range) anchor nodes are freed too - they are the Johs & Hale "external
            // basis functions" that model out-of-range absorption, regularised by their KK coupling
            // into the measured range and bounded so the rank-deficient UV cannot run away - except
            // the outermost two tie-off nodes, which stay pinned at zero so eps2 terminates smoothly.
            double maxInData = 0.0;
            for (int i = 0; i < en.Length; i++)
                if (en[i] <= eMaxData)
                    maxInData = Math.Max(maxInData, nodes[i].Value);

            double externalCap = Math.Max(2.0 * maxInData + 5.0, 5.0);
            for (int i = 0; i < en.Length; i++)
            {
                bool inData = en[i] <= eMaxData;
                bool tieOff = i >= en.Length - 2;
                if (inData)
                {
                    nodes[i].Fit = en[i] > e0;
                }
                else
                {
                    nodes[i].Fit = !tieOff;
                    if (!tieOff) nodes[i].Max = Math.Min(nodes[i].Max, externalCap);
                }
            }

            var roughLayers = new List<LayerModel>();
            if (opt.FitRoughnessInFinal)
                foreach (var l in model.Layers)
                    if (l.Material is EMAModel { IsRoughness: true }) { roughLayers.Add(l); l.Thickness.Fit = true; }

            // Polish to STEADY STATE instead of always burning the whole FinalIter budget. After the
            // greedy march each node was already fit against the data, so the model is usually near the
            // joint optimum: the first chunk captures the remaining gain and further iterations only spin
            // (the "takes forever and does nothing" the user saw). Run in chunks and stop as soon as an
            // extra chunk no longer lowers the MSE; the FinalIter cap still bounds the worst case.
            progress?.Invoke("B-spline polish");
            int chunk = Math.Clamp(opt.FinalIter, 10, 30);
            double prevMse = double.PositiveInfinity;
            int settled = 0;
            for (int used = 0; used < opt.FinalIter && !ct.IsCancellationRequested; used += chunk)
            {
                double mse = await fitWindow(opt.DataMinWl, opt.DataMaxWl, chunk);
                if (!double.IsFinite(mse)) break;
                double rel = (prevMse - mse) / Math.Max(1e-9, prevMse);
                prevMse = mse;
                progress?.Invoke($"B-spline polish: Fit Diff {mse:F4}");

                // Settled only after TWO consecutive low-gain chunks: LM restarts each chunk with
                // fresh damping, so a single slow chunk can be a stall it would recover from.
                if (rel < 0.003) { if (++settled >= 2) break; }
                else settled = 0;
            }

            model.Layers[layerIndex].Thickness.Fit = false;
            bsp.Params.EpsInf.Fit = false;
            foreach (var p in nodes) p.Fit = false;
            foreach (var l in roughLayers) l.Thickness.Fit = false;
        }

        return bsp;
    }
}
