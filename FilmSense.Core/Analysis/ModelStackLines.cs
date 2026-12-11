#nullable enable
using System.Collections.Generic;
using System.Linq;
using FilmSenseStudio.Model;

namespace FilmSenseStudio.Analysis;

/// <summary>
/// The text content of the model stack diagram, top layer first: per layer a subtitle and name, the thickness, then
/// one line per parameter GROUP (oscillators each get their own line; the gradient gets its own line). Values are
/// formatted with the given number of significant digits (the app passes its Options "Decimal places" setting);
/// <see cref="StackItem.Fit"/> marks fitted values (drawn highlighted).
/// Used by the Analysis Report and by the SDK's model text (FilmModel.Describe). The picture of the model (Copy Model
/// Image, the SDK's SVG) has its own content, <see cref="ModelStackCards"/>, in the look of the Analysis panel.
/// </summary>
public static class ModelStackLines
{
    public sealed record StackItem(string Name, string Value, bool Fit);

    /// <summary>One parameter line: an optional gray prefix ("Lorentz 1"), its parameters, and/or plain text.</summary>
    public sealed record StackLine(string Prefix, IReadOnlyList<StackItem> Items, string? Plain);

    public sealed record StackLayer(string Subtitle, string Name, string ColorHex, StackItem? Thickness, IReadOnlyList<StackLine> Lines);

    public static List<StackLayer> Build(ModelObject model, int sigDigits)
    {
        string Fmt(double v) => v.ToString("G" + System.Math.Max(1, sigDigits));

        StackItem Item(Parameter p)
        {
            // "Gradient: % = 25.8" — the line prefix already says what the % is.
            string name = p.Name switch
            {
                "%Inhomog" => "%",
                "%Top" => "top%",
                "%Bottom" => "bot%",
                _ => p.Name,
            };
            return new StackItem(name, Fmt(p.Value), p.Fit);
        }

        var layers = model.Layers.ToList();
        if (layers.Count > 1 && layers[0].IsSubstrate) layers.Reverse();   // top layer first

        var result = new List<StackLayer>();
        foreach (var layer in layers)
        {
            string subtitle = layer.IsSubstrate ? "Substrate"
                : layer.Material is EMAModel { IsRoughness: true } ? "Roughness"
                : $"Layer {layer.Index}";

            var raw = new List<(string Prefix, List<Parameter>? Params, string? Plain)>();
            AddMaterialLines(layer.Material, string.Empty, raw);
            var lines = raw.Select(l => new StackLine(
                l.Prefix,
                l.Params?.Where(p => p is not null).Select(Item).ToList() ?? new List<StackItem>(),
                l.Plain)).ToList();

            var thickness = !layer.IsSubstrate && layer.Thickness is { } th
                ? new StackItem("d", Fmt(th.Value), th.Fit)
                : null;
            result.Add(new StackLayer(subtitle, layer.Name, layer.LayerColor ?? "#6E7681", thickness, lines));
        }

        return result;
    }

    private static void AddMaterialLines(IMaterialModel material, string prefix,
        List<(string Prefix, List<Parameter>? Params, string? Plain)> lines)
    {
        static string Join(string a, string b) => a.Length == 0 ? b : $"{a} {b}";
        switch (material)
        {
            case CauchyModel c:
                lines.Add((prefix, new List<Parameter>
                {
                    c.Params.A, c.Params.B, c.Params.C, c.Params.kAmp, c.Params.Exp, c.Params.Eg,
                }.Concat(c.Params.UsesD ? new[] { c.Params.D } : Array.Empty<Parameter>()).ToList(), null));
                break;
            case CauchyFsModel cfs:
                var cfsParams = new List<Parameter>
                {
                    cfs.Params.N633, cfs.Params.Nslope, cfs.Params.K633, cfs.Params.Kslope,
                };
                if (cfs.Params.UsesCauchyXTerms) cfsParams.AddRange(new[] { cfs.Params.Cn, cfs.Params.Dn });
                lines.Add((prefix, cfsParams, null));
                break;
            case OscillatorModel o:
            {
                var bg = o.Params.Background;
                lines.Add((Join(prefix, "Background"), new List<Parameter>
                {
                    bg.Einf, bg.UVAmp, bg.UVEn, bg.IRAmp,
                }, null));
                for (int i = 0; i < o.Params.Oscillators.Count; i++)
                {
                    var osc = o.Params.Oscillators[i];
                    lines.Add((Join(prefix, $"{osc.Label} {i + 1}"), osc.Parameters.ToList(), null));
                }

                break;
            }

            case BSplineModel bs:
                lines.Add((prefix, new List<Parameter> { bs.Params.EpsInf },
                    $"{bs.Params.Eps2Nodes.Count} spline nodes"));
                break;
            case UniaxialModel u:
                AddMaterialLines(u.MaterialXY, Join(prefix, u.Biaxial ? "X" : "XY"), lines);
                if (u.DifferenceMode)
                {
                    // the other directions are the first plus an offset: their own material is not in use
                    if (u.Biaxial) lines.Add((Join(prefix, "Y difference"), new List<Parameter> { u.DiffYA, u.DiffYB, u.DiffYC }, null));
                    lines.Add((Join(prefix, "Z difference"), new List<Parameter> { u.DiffA, u.DiffB, u.DiffC }, null));
                }
                else
                {
                    if (u.Biaxial && u.MaterialY != null) AddMaterialLines(u.MaterialY, Join(prefix, "Y"), lines);
                    AddMaterialLines(u.MaterialZ, Join(prefix, "Z"), lines);
                }

                if (u.NeedsFullMatrix || u.Phi.Fit || u.Theta.Fit)   // the orientation, once it is in use
                    lines.Add((Join(prefix, "Orientation"),
                        u.Biaxial ? new List<Parameter> { u.Phi, u.Theta, u.Psi } : new List<Parameter> { u.Phi, u.Theta }, null));
                break;
            case GradedModel g:
                AddMaterialLines(g.Inner, prefix, lines);
                if (g.Type == GradeType.Standard)
                {
                    var gradPs = new List<Parameter> { g.TopPercent, g.BottomPercent };
                    if (g.ActiveShapeParam is { } shapeP) gradPs.Add(shapeP);
                    gradPs.Add(g.Slices);
                    lines.Add((Join(prefix, $"Gradient ({Model.GradeProfileNames.Label(g.Profile)})"), gradPs, null));
                }
                else
                {
                    lines.Add((Join(prefix, "Gradient"), new List<Parameter> { g.Inhomogeneity, g.Slices }, null));
                }

                break;
            case EMAModel { IsInterfacialLayer: true } interfacial:
                // its one parameter (%Mix): the layers below and above are what it mixes
                lines.Add((Join(prefix, "Interfacial"), new List<Parameter> { interfacial.Params.Constituents[1].Fraction }, null));
                break;
            case EMAModel ema when !ema.IsRoughness:
            {
                var mix = new List<Parameter>();
                if (ema.Params.Constituents.Count >= 2 && ema.Params.Constituents[1].Fraction is { } frac)
                    mix.Add(frac);
                if (ema.Params.Depol is { } depol) mix.Add(depol);
                if (mix.Count > 0) lines.Add((Join(prefix, "EMA"), mix, null));
                for (int i = 0; i < ema.Params.Constituents.Count; i++)
                {
                    if (ema.Params.Constituents[i].Material is { } cmat)
                        AddMaterialLines(cmat, Join(prefix, $"Mat{i + 1}"), lines);
                }

                break;
            }

            case EMAModel:
                lines.Add((prefix, null, "void / underlying-layer mix"));
                break;
            case CoupledModel cm:
                lines.Add((prefix, null, $"coupled to layer {cm.TargetLayerIndex}"));
                break;
            case VoidModel:
                lines.Add((prefix, null, "void"));
                break;
            default:
                lines.Add((prefix, null, "tabulated n,k"));
                break;
        }
    }
}
