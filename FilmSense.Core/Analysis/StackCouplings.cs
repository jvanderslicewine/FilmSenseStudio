#nullable disable
using System;
using System.Collections.Generic;
using System.Linq;
using FilmSenseStudio.Model;
using FilmSenseStudio.Optimization;

namespace FilmSenseStudio.Analysis;

/// <summary>
/// Keeps couplings on their layers through a structure change (a layer added, removed or moved, the roughness layer
/// toggled). Layers refer to each other by position: a coupled layer or EMA constituent by its combined index (the front
/// stack from the substrate up, then the backside films), a coupled parameter by its key ("Thickness.Layer2",
/// "Thickness.Backside0", ...). <see cref="Capture"/> the stack before the change, then <see cref="Follow"/> it.
/// </summary>
public static class StackCouplings
{
    /// <summary>The stack's layers in combined order and its parameters by key, before a structure change.</summary>
    public sealed record Before(List<LayerModel> Layers, Dictionary<string, Parameter> Keys)
    {
        /// <summary>How many of <see cref="Layers"/> were front layers (the rest were backside films).</summary>
        public int FrontCount { get; init; }
    }

    public static Before Capture(ModelObject m) => new(
        m.Layers.Concat(m.BacksideLayers).ToList(),
        Optimize.CollectAllParamsForModel(m).ToDictionary(kv => kv.Key, kv => kv.Value.Ref)) { FrontCount = m.Layers.Count };

    /// <summary>
    /// After the change: layer and parameter couplings point at the same layers as before. <paramref name="others"/> are
    /// the models that couple to this one as "@S{<paramref name="selfIndex"/>}.key" (the other beam splitters of a
    /// System Model, the other samples of a multi-sample set); their couplings follow too.
    /// </summary>
    public static void Follow(Before before, ModelObject m, int selfIndex = -1, IEnumerable<ModelObject> others = null)
    {
        RemapLayerReferences(before.Layers, m);
        RemapParameterCouplings(before.Keys, m, selfIndex, others);
    }

    /// <summary>
    /// After a structure change on several samples' models (<paramref name="models"/> by sample index, each changed one
    /// with its <paramref name="before"/>; null for a model that did not change): each changed model's own couplings
    /// follow, and so do the couplings between the samples that point into it ("@S{i}.key" parameters, cross-sample
    /// coupled layers), wherever they are.
    /// </summary>
    public static void FollowSamples(IReadOnlyList<Before> before, IReadOnlyList<ModelObject> models)
    {
        for (int i = 0; i < models.Count; i++)
        {
            if (i >= before.Count || before[i] == null || models[i] == null) continue;
            Follow(before[i], models[i], i, models.Where((o, j) => j != i && o != null).ToList());
            RemapSampleLayerReferences(before[i].Layers, models[i], i, models);
        }
    }

    /// <summary>Cross-sample coupled layers (in any of <paramref name="models"/>) that mirror a layer of sample
    /// <paramref name="sampleIndex"/> follow it to its new index; one whose target was deleted keeps the target's optical
    /// constants as an independent copy of its material.</summary>
    private static void RemapSampleLayerReferences(List<LayerModel> before, ModelObject target, int sampleIndex,
        IEnumerable<ModelObject> models)
    {
        var after = target.Layers.Concat(target.BacksideLayers).ToList();
        foreach (var m in models)
        {
            if (m == null) continue;
            foreach (var l in m.Layers.Concat(m.BacksideLayers))
            {
                if (l.Material is not CoupledModel cm || cm.TargetSampleIndex != sampleIndex) continue;
                int old = cm.TargetLayerIndex;
                if (old < 0 || old >= before.Count) continue;
                int nt = after.IndexOf(before[old]);
                if (nt >= 0) cm.TargetLayerIndex = nt;
                else l.Material = before[old].Material.DeepClone();
            }
        }
    }

    /// <summary>
    /// Coupled layers (<see cref="CoupledModel.TargetLayerIndex"/>, also under a grade) and EMA constituents coupled to a
    /// layer follow their target to its new combined index. When the target was deleted they keep its optical constants
    /// as an independent copy of its material. The roughness layer and interfacial layers go by their place in the
    /// stack instead: they re-anchor themselves (RecalculateLayerIndices, and here at the end).
    /// </summary>
    private static void RemapLayerReferences(List<LayerModel> before, ModelObject m)
    {
        var after = m.Layers.Concat(m.BacksideLayers).ToList();
        int NewIndex(int old) => old >= 0 && old < before.Count ? after.IndexOf(before[old]) : -1;
        IMaterialModel Deleted(int old) => old >= 0 && old < before.Count ? before[old].Material : null;

        IMaterialModel Follow(IMaterialModel mat)
        {
            switch (mat)
            {
                case CoupledModel { TargetSampleIndex: < 0 } cm:
                    int nt = NewIndex(cm.TargetLayerIndex);
                    if (nt >= 0) { cm.TargetLayerIndex = nt; return cm; }
                    return Deleted(cm.TargetLayerIndex) is { } gone ? Follow(gone.DeepClone()) : cm;
                case GradedModel g:
                    g.Inner = Follow(g.Inner);
                    return g;
                case EMAModel { IsRoughness: false, IsInterfacialLayer: false } ema when ema.Params?.Constituents != null:
                    foreach (var c in ema.Params.Constituents)
                    {
                        if (c == null || c.IsVoid || c.Material != null || c.CoupledLayerIndex < 0) continue;
                        int nc = NewIndex(c.CoupledLayerIndex);
                        if (nc >= 0) { c.CoupledLayerIndex = nc; continue; }
                        if (Deleted(c.CoupledLayerIndex) is not { } deletedTarget) continue;
                        c.Material = Follow(deletedTarget.DeepClone());
                        c.CoupledLayerIndex = -1;
                    }
                    return ema;
                default:
                    return mat;
            }
        }

        foreach (var l in after) l.Material = Follow(l.Material);
        m.AnchorRoughnessToLayerBelow();   // with the interfacial layers: whatever now sits beside them
    }

    /// <summary>
    /// Coupled parameters keep their master (the same parameter, under its new key). A coupling whose master was
    /// deleted is removed and the parameter keeps its value.
    /// </summary>
    private static void RemapParameterCouplings(Dictionary<string, Parameter> before, ModelObject m, int selfIndex,
        IEnumerable<ModelObject> others)
    {
        var now = new Dictionary<Parameter, string>(ReferenceEqualityComparer.Instance);
        foreach (var (key, fp) in Optimize.CollectAllParamsForModel(m)) now.TryAdd(fp.Ref, key);

        // The key a master named before has now; null when it left the model; unknown keys stay as they were.
        string Follow(string key) => before.TryGetValue(key, out var master) ? (now.TryGetValue(master, out var k) ? k : null) : key;

        foreach (var p in now.Keys)
            if (!string.IsNullOrEmpty(p.CoupledTo) && !p.CoupledTo.StartsWith(Optimize.CrossSamplePrefix, StringComparison.Ordinal))
                Retarget(p, Follow(p.CoupledTo));

        if (selfIndex < 0 || others == null) return;
        string prefix = $"{Optimize.CrossSamplePrefix}{selfIndex}.";
        foreach (var other in others)
            foreach (var fp in Optimize.CollectAllParamsForModel(other).Values)
                if (fp.Ref.CoupledTo is { } k && k.StartsWith(prefix, StringComparison.Ordinal))
                    Retarget(fp.Ref, Follow(k[prefix.Length..]) is { } nk ? prefix + nk : null);

        static void Retarget(Parameter p, string key)
        {
            if (key == p.CoupledTo) return;
            p.CoupledTo = key;
            if (key == null) p.CouplingExpression = null;
        }
    }
}
