using System;
using System.Linq;
using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using FilmSenseStudio.Analysis;
using FilmSenseStudio.Model;

namespace FilmSenseStudio.ViewModels;

/// <summary>A row in the layer stack: wraps a <see cref="LayerModel"/> plus its editable parameters.</summary>
public sealed class LayerRowViewModel : ObservableObject
{
    public LayerModel Layer { get; }

    public Action? Edited;

    public LayerRowViewModel(LayerModel layer, bool isBackside = false)
    {
        Layer = layer;
        IsBackside = isBackside;
        Parameters = new ObservableCollection<ParamRowViewModel>();
        ParameterGroups = new ObservableCollection<ParamGroupViewModel>();
        RebuildParameters();
    }

    /// <summary>True when this row is a film on the BACK surface of the substrate.</summary>
    public bool IsBackside { get; }

    private bool _isSelected;

    /// <summary>The selected layer: its parameters open in place, under its row in the stack.</summary>
    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (SetProperty(ref _isSelected, value)) OnPropertyChanged(nameof(IsExpanded));
        }
    }

    private bool _keepOpen;

    /// <summary>Kept open (Shift+click, or the layer menu's Keep open): its parameters stay open while another layer is
    /// selected, so several can be open at once.</summary>
    public bool KeepOpen
    {
        get => _keepOpen;
        set
        {
            if (SetProperty(ref _keepOpen, value)) OnPropertyChanged(nameof(IsExpanded));
        }
    }

    /// <summary>Its place in the stack's list (0 = the top row): neighbouring rows get different shades.</summary>
    public int ShadeIndex { get; set; }

    /// <summary>
    /// The layer's parameters are open under its row: it is selected (or kept open) and has some to show. A tabulated
    /// layer has none (its thickness is edited on the row itself), so it never opens.
    /// </summary>
    public bool IsExpanded => (IsSelected || KeepOpen) && (HasParameters || ShowDifferenceMode || ShowKkToggle || IsRoughnessRow);

    /// <summary>Flat list of parameter rows (legacy / isotropic editing).</summary>
    public ObservableCollection<ParamRowViewModel> Parameters { get; }

    /// <summary>
    /// Parameters grouped into titled sections. Isotropic layers have a single untitled group;
    /// uniaxial layers expose one section per direction (e.g. "Cauchy XY" / "Cauchy Z").
    /// </summary>
    public ObservableCollection<ParamGroupViewModel> ParameterGroups { get; }

    private ParamRowViewModel MakeRow(Parameter p, string label, bool startsLine = false)
    {
        var row = new ParamRowViewModel(p, label) { StartsLine = startsLine };
        row.Edited = () =>
        {
            Edited?.Invoke();
            if (Layer.Material is GradedModel) OnPropertyChanged(nameof(GradeShades));   // the strip follows the profile
        };
        return row;
    }

    /// <summary>Where a material's parameters break onto a new line: Cauchy's Urbach terms go below A, B, C (Cauchy FS: below n633, nSlope).</summary>
    private static bool StartsLine(IMaterialModel material, Parameter p) =>
        (material is CauchyModel c && ReferenceEquals(p, c.Params.kAmp))
        || (material is CauchyFsModel f && ReferenceEquals(p, f.Params.K633));

    /// <summary>
    /// A graded layer's colour strip, top to bottom: a shade at evenly spaced depths, from −1 (toward white: a lower
    /// index there) to +1 (toward a darker colour: a higher index). The bigger the index change, the stronger the
    /// shading; a grade too small to see (0 % included) still shows a faint gradient, in the direction of a positive
    /// grade (higher at the top), so a graded layer always reads as one. Null for any other layer.
    /// </summary>
    public double[] GradeShades
    {
        get
        {
            if (Layer.Material is not GradedModel g) return null;
            const int n = 17;
            const double fullScale = 10.0;   // % index change drawn at full strength
            const double minSpan = 0.35;     // the faintest gradient shown, top to bottom
            var pct = new double[n];
            for (int i = 0; i < n; i++)
            {
                double x = i / (double)(n - 1);   // depth fraction, 0 = top
                pct[i] = g.Type == GradeType.Linear ? g.Inhomogeneity.Value * (0.5 - x) : g.PercentAtDepthFraction(x);
            }
            // The index change itself sets each shade (the host index = the layer's own colour).
            var shade = pct.Select(p => Math.Clamp(p / fullScale, -1, 1)).ToArray();
            double span = shade.Max() - shade.Min();
            if (span < minSpan)
            {
                // Too faint to see: stretch it (around its middle) to the faintest visible gradient; flat = the default.
                double lo = pct.Min(), hi = pct.Max(), mid = (shade.Max() + shade.Min()) / 2;
                for (int i = 0; i < n; i++)
                {
                    double rel = hi - lo < 1e-9 ? 0.5 - i / (double)(n - 1) : (pct[i] - (lo + hi) / 2) / (hi - lo);
                    shade[i] = Math.Clamp(mid + rel * minSpan, -1, 1);
                }
            }
            return shade;
        }
    }

    /// <summary>Rebuilds the editable parameter rows/groups from the current material (e.g. after toggling difference mode).</summary>
    public void RebuildParameters()
    {
        Parameters.Clear();
        ParameterGroups.Clear();

        if (Layer.Material is UniaxialModel u)
        {
            // Ordinary (XY) arm; a biaxial layer's X arm.
            var xy = new ParamGroupViewModel($"{MaterialKindLabel(u.MaterialXY)} {(u.Biaxial ? "X" : "XY")}") { Owner = this, IsMaterialArm = true, IsZ = false };
            foreach (var p in LayerFactory.GetEditableParameters(u.MaterialXY))
                xy.Parameters.Add(MakeRow(p, p.Name, StartsLine(u.MaterialXY, p)));
            ParameterGroups.Add(xy);

            if (u.DifferenceMode)
            {
                // Difference offsets define the other indices from the first one.
                if (u.Biaxial)
                {
                    var dy = new ParamGroupViewModel("Difference Y (dAy, dBy, dCy)") { Owner = this };
                    dy.Parameters.Add(MakeRow(u.DiffYA, "dAy"));
                    dy.Parameters.Add(MakeRow(u.DiffYB, "dBy"));
                    dy.Parameters.Add(MakeRow(u.DiffYC, "dCy"));
                    ParameterGroups.Add(dy);
                }

                var dz = new ParamGroupViewModel("Difference Z (dA, dB, dC)") { Owner = this };
                dz.Parameters.Add(MakeRow(u.DiffA, "dA"));
                dz.Parameters.Add(MakeRow(u.DiffB, "dB"));
                dz.Parameters.Add(MakeRow(u.DiffC, "dC"));
                ParameterGroups.Add(dz);
            }
            else
            {
                if (u.Biaxial && u.MaterialY != null)
                {
                    var y = new ParamGroupViewModel($"{MaterialKindLabel(u.MaterialY)} Y") { Owner = this, IsMaterialArm = true, IsY = true };
                    foreach (var p in LayerFactory.GetEditableParameters(u.MaterialY))
                        y.Parameters.Add(MakeRow(p, p.Name, StartsLine(u.MaterialY, p)));
                    ParameterGroups.Add(y);
                }

                // Extraordinary (Z) arm.
                var z = new ParamGroupViewModel($"{MaterialKindLabel(u.MaterialZ)} Z") { Owner = this, IsMaterialArm = true, IsZ = true };
                foreach (var p in LayerFactory.GetEditableParameters(u.MaterialZ))
                    z.Parameters.Add(MakeRow(p, p.Name, StartsLine(u.MaterialZ, p)));
                ParameterGroups.Add(z);
            }

            // Where the axes point (Euler angles): Theta tilts Z away from the surface normal, Phi turns the tilted
            // material about the normal, Psi turns a biaxial material about its own Z axis.
            var orientation = new ParamGroupViewModel("Orientation (deg)") { Owner = this };
            orientation.Parameters.Add(MakeRow(u.Phi, "Phi"));
            orientation.Parameters.Add(MakeRow(u.Theta, "Theta"));
            if (u.Biaxial) orientation.Parameters.Add(MakeRow(u.Psi, "Psi"));
            ParameterGroups.Add(orientation);
        }
        else if (Layer.Material is OscillatorModel gen)
        {
            AddOscillatorGroups(gen);
        }
        else if (Layer.Material is EMAModel { IsInterfacialLayer: true } interfacial)
        {
            // Interfacial layer (the FS-1's): the layers directly below and above are its materials, so its one
            // parameter is "%Mix", the share of the layer above.
            var group = new ParamGroupViewModel(null);
            foreach (var (p, label) in LayerFactory.GetEditableParameterRows(interfacial))
                group.Parameters.Add(MakeRow(p, label));
            ParameterGroups.Add(group);
        }
        else if (Layer.Material is EMAModel ema && !ema.IsRoughness)
        {
            // Effective-medium film: "% material 2" is the mixing knob; each constituent is an
            // ordinary material shown as its own replaceable slot ("Material 1: (blank)" until
            // the user assigns one - any material kind works).
            var mix = new ParamGroupViewModel($"EMA ({MethodLabel(ema.Method)})")
            {
                Owner = this,
                IsMaterialArm = true,   // clickable header
                IsEmaMix = true,
            };
            if (ema.Params.Constituents.Count >= 2 && ema.Params.Constituents[1].Fraction != null)
                mix.Parameters.Add(MakeRow(ema.Params.Constituents[1].Fraction, "%Mat2"));
            if (ema.Method == EMAMethod.Bruggeman && ema.Params.Depol != null)
                mix.Parameters.Add(MakeRow(ema.Params.Depol, "Depol"));

            for (int i = 0; i < ema.Params.Constituents.Count; i++)
            {
                var c = ema.Params.Constituents[i];
                // Coupled/void constituents have Material == null BY DESIGN — the label (or the
                // constituent state) must win before the "(blank)" fallback.
                string kind =
                    !string.IsNullOrWhiteSpace(c.DisplayLabel) ? c.DisplayLabel
                    : c.IsVoid ? "Void"
                    : c.CoupledLayerIndex >= 0 ? "Coupled"
                    : c.Material is null ? "(blank)"
                    : MaterialKindLabel(c.Material);
                var grp = new ParamGroupViewModel($"Material {i + 1}: {kind}")
                {
                    Owner = this,
                    IsMaterialArm = true,
                    EmaIndex = i,
                    // Populated slots start collapsed: %Mat2 is the working knob, the
                    // constituent's parameterization is reference detail.
                    IsExpanded = c.Material is null,
                };
                if (c.Material != null)
                    foreach (var p in LayerFactory.GetEditableParameters(c.Material))
                        grp.Parameters.Add(MakeRow(p, p.Name, StartsLine(c.Material, p)));
                ParameterGroups.Add(grp);
            }

            // The mix percentage reads best BELOW the two constituents it blends.
            ParameterGroups.Add(mix);
        }
        else if (Layer.Material is GradedModel graded)
        {
            // The clickable "Gradient: <type>" section first (its header picks Linear vs Standard (EMA void) and,
            // for Standard, the depth profile), then the host material's parameters under it.
            var grad = new ParamGroupViewModel(GradientTitle(graded))
            {
                Owner = this,
                IsMaterialArm = true,   // clickable header
                IsGradient = true,
                // Standard grade: the depth-profile shape sits inline with the % knobs.
                ProfileOptions = graded.Type == GradeType.Standard ? ProfileNames : null,
                InitialProfileIndex = (int)graded.Profile,
                ProfileSelected = i =>
                {
                    graded.Profile = (GradeProfile)i;
                    Edited?.Invoke();
                    // The shape's fit parameter row (Rate/Power/Steepness) follows the selection.
                    // Rebuild DEFERRED: this fires from the combo's SelectionChanged, and clearing
                    // the groups would tear the combo down mid-event.
                    var dq = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
                    if (dq != null) dq.TryEnqueue(RebuildParameters);
                    else RebuildParameters();
                },
            };
            if (graded.Type == GradeType.Standard)
            {
                grad.Parameters.Add(MakeRow(graded.TopPercent, "Top %"));
                grad.Parameters.Add(MakeRow(graded.BottomPercent, "Bottom %"));
                if (graded.ActiveShapeParam is { } shapeParam)
                    grad.Parameters.Add(MakeRow(shapeParam, shapeParam.Name));
            }
            else
            {
                grad.Parameters.Add(MakeRow(graded.Inhomogeneity, "%Inhomog"));
            }

            grad.Parameters.Add(MakeRow(graded.Slices, "Slices"));
            ParameterGroups.Add(grad);

            // A graded oscillator layer (an AI result, say) shows its oscillators as an oscillator layer does.
            if (graded.Inner is OscillatorModel gradedOsc)
            {
                AddOscillatorGroups(gradedOsc);
            }
            else
            {
                var host = new ParamGroupViewModel(null);
                foreach (var (p, label) in LayerFactory.GetEditableParameterRows(graded.Inner))
                    host.Parameters.Add(MakeRow(p, label, StartsLine(graded.Inner, p)));
                ParameterGroups.Add(host);
            }
        }
        else
        {
            var g = new ParamGroupViewModel(null);
            foreach (var (p, label) in LayerFactory.GetEditableParameterRows(Layer.Material))
                g.Parameters.Add(MakeRow(p, label, StartsLine(Layer.Material, p)));
            ParameterGroups.Add(g);
        }

        // Mirror into the flat list (used by RefreshValues and HasParameters).
        foreach (var grp in ParameterGroups)
            foreach (var row in grp.Parameters)
                Parameters.Add(row);

        OnPropertyChanged(nameof(HasParameters));
        OnPropertyChanged(nameof(IsExpanded));
        OnPropertyChanged(nameof(GradeShades));
    }

    /// <summary>A distinct, theme-friendly accent colour per oscillator index (cycles for many oscillators).</summary>
    private static readonly string[] OscillatorPalette =
    {
        "#FF4F8DF7", // blue
        "#FF49B675", // green
        "#FFE0913A", // orange
        "#FFB066D9", // purple
        "#FFD9596B", // red
        "#FF2BB3B3", // teal
        "#FFC9A227", // gold
        "#FFE066B0", // pink
    };

    /// <summary>An oscillator group's name: its type run together ("Tauc-Lorentz" → "TaucLorentz"), numbered after it.</summary>
    private static string OscillatorName(string label) => new((label ?? "Oscillator").Where(char.IsLetterOrDigit).ToArray());

    private static string OscillatorAccent(int index) => OscillatorPalette[((index % OscillatorPalette.Length) + OscillatorPalette.Length) % OscillatorPalette.Length];

    /// <summary>"Gradient: Linear" / "Gradient: Standard" section header (the Standard profile
    /// shape lives in the inline Shape combo, not the title).</summary>
    /// <summary>The oscillator model this layer shows: its material, or a graded layer's host material.</summary>
    public OscillatorModel? OscillatorHost => Layer.Material is GradedModel g ? g.Inner as OscillatorModel : Layer.Material as OscillatorModel;

    private void AddOscillatorGroups(OscillatorModel gen)
    {
        // Oscillator: the real part's terms (ε∞ and the UV / IR poles) as one (neutral) group, then a header
        // for the imaginary part (with its Add button) over each oscillator as its own colour-coded group
        // ("Gaussian-1") whose parameter names carry the oscillator number (Amp.1, En.1, ...) so the
        // otherwise-identical Amp/En/Br rows are distinguishable.
        var bg = new ParamGroupViewModel("Real Component, ε₁") { Owner = this };
        bg.Parameters.Add(MakeRow(gen.Params.Background.Einf, "ε∞"));
        bg.Parameters.Add(MakeRow(gen.Params.Background.UVAmp, "UV Amp.", startsLine: true));
        bg.Parameters.Add(MakeRow(gen.Params.Background.UVEn, "UV En."));
        bg.Parameters.Add(MakeRow(gen.Params.Background.IRAmp, "IR Amp.", startsLine: true));
        ParameterGroups.Add(bg);
        ParameterGroups.Add(new ParamGroupViewModel("Imaginary Component, ε₂") { Owner = this, IsEps2Header = true });

        for (int i = 0; i < gen.Params.Oscillators.Count; i++)
        {
            var osc = gen.Params.Oscillators[i];
            int n = i + 1;
            var grp = new ParamGroupViewModel($"{OscillatorName(osc.Label)}-{n}")
            {
                Owner = this,
                AccentHex = OscillatorAccent(i),
                Oscillator = osc,
                OscillatorIndex = i,
            };
            foreach (var op in osc.Parameters)
                grp.Parameters.Add(MakeRow(op, $"{op.Name}.{n}"));
            ParameterGroups.Add(grp);
        }
    
    }

    internal static string GradientTitle(GradedModel g) => g.Type == GradeType.Standard
        ? "Gradient: Standard"
        : "Gradient: Linear";

    /// <summary>Shape-combo entries, index-aligned with <see cref="GradeProfile"/>.</summary>
    internal static readonly string[] ProfileNames = { "Linear", "Exponential", "Parabolic", "S-curve" };

    internal static string ProfileLabel(GradeProfile p) => GradeProfileNames.Label(p);

    private static string MaterialKindLabel(IMaterialModel material) => material is EMAModel { IsInterfacialLayer: true } ? "Interfacial"
        : material is UniaxialModel { Biaxial: true } ? "Biaxial" : material?.MaterialType switch
    {
        MaterialType.Cauchy => "Cauchy",
        MaterialType.CauchyFS => "Cauchy FS",
        MaterialType.Oscillator => "Oscillator",
        MaterialType.Tabulated => "Tabulated",
        MaterialType.EMA => "EMA",
        MaterialType.Void => "Void",
        MaterialType.Coupled => "Coupled",
        MaterialType.Uniaxial => "Uniaxial",
        MaterialType.Graded => "Graded",
        MaterialType.BSpline => "B-Spline",
        _ => material?.DisplayName ?? "Material",
    };

    public string Name
    {
        get => Layer.Name;
        set { if (Layer.Name != value) { Layer.Name = value; OnPropertyChanged(); } }
    }

    /// <summary>Row subtitle: the stack position + material kind ("Layer 1: Cauchy", "Substrate: Si",
    /// "Roughness: EMA", backside films "Layer -1: Cauchy" outward, as the FS-1 numbers them) — the name above it is
    /// just the material/file label.</summary>
    public string MaterialName =>
        Layer.IsSubstrate ? $"Substrate: {MaterialKindLabel(Layer.Material)}"
        : IsBackside ? $"Layer {-(Services.AppServices.Analysis.Model.BacksideLayers.IndexOf(Layer) + 1)}: {MaterialKindLabel(Layer.Material)}"
        : IsRoughnessRow ? RoughnessMixLabel()
        : $"Layer {Layer.Index}: {MaterialKindLabel(Layer.Material)}";

    /// <summary>The roughness row's subtitle: its mix of the layer below and void, "EMA 50:50 with void".</summary>
    private string RoughnessMixLabel()
    {
        var c = (Layer.Material as EMAModel)?.Params.Constituents;
        double? film = c?.FirstOrDefault(x => !x.IsVoid)?.Fraction.Value;
        double? air = c?.FirstOrDefault(x => x.IsVoid)?.Fraction.Value;
        if (film is not { } f || air is not { } v || f + v <= 0) return "EMA with void";
        double pf = Math.Round(100 * f / (f + v));
        return $"EMA {pf:0}:{100 - pf:0} with void";
    }

    public bool IsSubstrate => Layer.IsSubstrate;

    /// <summary>True for an opened FS-1 model's placeholder layer whose layer file was not found (shown in red
    /// until a material is chosen for it).</summary>
    public bool IsMissingMaterial => Layer.MissingMaterial != null;

    public bool ShowMaterialName => !IsMissingMaterial;

    public string MissingMaterialText => $"Layer file not found: {Layer.MissingMaterial}";

    /// <summary>True when this layer's material is anisotropic (uniaxial or biaxial).</summary>
    public bool IsUniaxial => Layer.Material is UniaxialModel;

    /// <summary>True when this layer's material is biaxial: X, Y and Z each have their own index.</summary>
    public bool IsBiaxial => Layer.Material is UniaxialModel { Biaxial: true };

    /// <summary>
    /// The anisotropic layer's kind in the layer editor's selector: 0 = uniaxial (one optic axis, Z; X and Y share an
    /// index), 1 = biaxial (X, Y and Z each have their own). Going biaxial gives the layer a Y material of its own,
    /// starting as a copy of the X one (difference mode uses the Y offsets instead); going back keeps it for next time.
    /// </summary>
    public int AnisotropyIndex
    {
        get => IsBiaxial ? 1 : 0;
        set
        {
            if (value < 0 || Layer.Material is not UniaxialModel u || u.Biaxial == (value == 1)) return;
            bool biaxial = value == 1;
            // every sample's copy of the layer (multi-sample: one structure)
            Services.AppServices.Analysis.EditLayerInEverySample(Layer, l =>
            {
                if (l.Material is not UniaxialModel ul) return;
                ul.Biaxial = biaxial;
                if (biaxial && ul.MaterialY == null && ul.MaterialXY != null) ul.MaterialY = ul.MaterialXY.DeepClone();
            });
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsBiaxial));
            OnPropertyChanged(nameof(DirectionHint));
            RebuildParameters();
            OnPropertyChanged(nameof(MaterialName));
            Edited?.Invoke();
        }
    }

    /// <summary>The layer editor's line under the anisotropy controls: how to give a direction its own material.</summary>
    public string DirectionHint => Layer.Material is not UniaxialModel u ? string.Empty
        : u.DifferenceMode ? "Click the material's name below to change it. The other directions are it plus their offsets."
        : u.Biaxial ? "Click a direction's name below (or right-click the layer) to set a different material for X, Y or Z."
        : "Click a direction's name below (or right-click the layer) to set a different material for XY or Z.";

    /// <summary>True for a user-built effective-medium film (not the auto roughness EMA).</summary>
    public bool IsEmaFilm => Layer.Material is EMAModel { IsRoughness: false, IsInterfacialLayer: false };

    /// <summary>True for the auto-generated roughness EMA row (shows the Thickness Approach picker).</summary>
    public bool IsRoughnessRow => Layer.Material is EMAModel { IsRoughness: true };

    private static string MethodLabel(EMAMethod m) => m switch
    {
        EMAMethod.MaxwellGarnett => "Maxwell-Garnett",
        EMAMethod.Linear => "Linear",
        EMAMethod.Looyenga => "Looyenga",
        _ => "Bruggeman",
    };

    /// <summary>True when uniaxial anisotropy can be added (not already uniaxial, not void/EMA/graded).</summary>
    public bool CanAddAnisotropy => Layer.Material is not (UniaxialModel or VoidModel or EMAModel or GradedModel);

    /// <summary>True when this layer's material is wrapped as a graded (index-gradient) layer.</summary>
    public bool IsGraded => Layer.Material is GradedModel;

    /// <summary>
    /// True when an index gradient can be added: films only (the substrate is semi-infinite), and
    /// not already graded/uniaxial/void/EMA.
    /// </summary>
    public bool CanAddGradient =>
        !Layer.IsSubstrate && Layer.Material is not (GradedModel or UniaxialModel or VoidModel or EMAModel);

    /// <summary>True when the difference-mode controls should be shown (uniaxial layers only).</summary>
    public bool ShowDifferenceMode => Layer.Material is UniaxialModel;

    /// <summary>
    /// Difference mode: the extraordinary (Z) index is the ordinary index plus a Cauchy-form offset
    /// (dA/dB/dC). When on, only the XY material is used.
    /// </summary>
    public bool DifferenceMode
    {
        get => (Layer.Material as UniaxialModel)?.DifferenceMode ?? false;
        set
        {
            if (Layer.Material is UniaxialModel u && u.DifferenceMode != value)
            {
                // every sample's copy of the layer (multi-sample: one structure)
                Services.AppServices.Analysis.EditLayerInEverySample(Layer, l => { if (l.Material is UniaxialModel ul) ul.DifferenceMode = value; });
                OnPropertyChanged();
                OnPropertyChanged(nameof(DirectionHint));
                RebuildParameters();
                OnPropertyChanged(nameof(MaterialName));
                Edited?.Invoke();
            }
        }
    }

    /// <summary>True when the Kramers-Kronig toggle should be shown (B-spline layers only).</summary>
    public bool ShowKkToggle => Layer.Material is BSplineModel;

    /// <summary>
    /// Kramers-Kronig consistency for a B-spline material: when on, eps1 is derived from eps2 via KK
    /// (plus EpsInf); when off, an independent eps1 spline is fit. Toggling rebuilds the parameter rows
    /// because the eps1 nodes are only editable when KK is off.
    /// </summary>
    public bool KkConsistent
    {
        get => (Layer.Material as BSplineModel)?.Params.KkConsistent ?? true;
        set
        {
            if (Layer.Material is BSplineModel bs && bs.Params.KkConsistent != value)
            {
                // every sample's copy of the layer (multi-sample: one structure)
                Services.AppServices.Analysis.EditLayerInEverySample(Layer, l => { if (l.Material is BSplineModel b) b.Params.KkConsistent = value; });
                OnPropertyChanged();
                RebuildParameters();
                OnPropertyChanged(nameof(MaterialName));
                Edited?.Invoke();
            }
        }
    }

    // The substrate is normally semi-infinite, so its thickness is hidden. It is exposed once it
    // actually matters to the forward model: transmission and backside reflection both use the
    // substrate bulk thickness for through-substrate absorption.
    public bool ShowThickness =>
        !Layer.IsSubstrate || Services.AppServices.Analysis.ShowSubstrateThickness;

    /// <summary>Re-evaluates the substrate-thickness visibility (transmission data and/or backside reflection).</summary>
    public void RefreshThicknessVisibility() => OnPropertyChanged(nameof(ShowThickness));

    public string ColorHex => Layer.LayerColor;

    public bool HasParameters => Parameters.Count > 0;

    /// <summary>MSA designation is only meaningful when multiple (appended) samples are loaded.</summary>
    public bool ShowMsa => Services.AppServices.Analysis.IsMultiSample;

    /// <summary>
    /// Thickness in the user's display units (canonical storage is nm). The substrate uses its own
    /// (bulk) thickness unit — substrates are ~mm thick, so they are shown separately from films.
    /// </summary>
    public double ThicknessValue
    {
        get => Layer.IsSubstrate
            ? Services.UnitConverter.SubstrateThicknessToDisplay(Layer.Thickness.Value)
            : Services.UnitConverter.ThicknessToDisplay(Layer.Thickness.Value);
        set
        {
            double canonical = Layer.IsSubstrate
                ? Services.UnitConverter.SubstrateThicknessToCanonical(value)
                : Services.UnitConverter.ThicknessToCanonical(value);
            if (Layer.Thickness.Value != canonical)
            {
                Layer.Thickness.Value = canonical;
                OnPropertyChanged();
                OnPropertyChanged(nameof(ThicknessDisplay));
                Edited?.Invoke();
            }
        }
    }

    /// <summary>Formatted thickness with unit suffix (for the compact layer row: to 0.01 nm).</summary>
    public string ThicknessDisplay => Layer.IsSubstrate
        ? Services.UnitConverter.FormatSubstrateThickness(Layer.Thickness.Value)
        : Services.UnitConverter.FormatLayerThickness(Layer.Thickness.Value);

    public string ThicknessHeader =>
        $"Thickness ({(Layer.IsSubstrate ? Services.UnitConverter.SubstrateThicknessSuffix : Services.UnitConverter.ThicknessSuffix)})";

    public bool ThicknessFit
    {
        get => Layer.Thickness.Fit;
        set
        {
            if (Layer.Thickness.Fit != value)
            {
                Layer.Thickness.Fit = value;
                OnPropertyChanged();
                Edited?.Invoke();
            }
        }
    }

    public bool ThicknessIsMSA
    {
        get => Layer.Thickness.IsMSA;
        set
        {
            if (Layer.Thickness.IsMSA != value)
            {
                // Checking MSA deliberately does NOT force Fit on (see ParamRowViewModel.IsMSA).
                Layer.Thickness.IsMSA = value;
                OnPropertyChanged();
                Edited?.Invoke();
            }
        }
    }

    /// <summary>The thickness parameter (for the Edit Parameter dialog).</summary>
    public Parameter ThicknessParam => Layer.Thickness;

    /// <summary>True when the thickness is coupled to (derived from) another parameter.</summary>
    public bool ThicknessCoupled => !string.IsNullOrEmpty(Layer.Thickness.CoupledTo);

    /// <summary>Inverse of <see cref="ThicknessCoupled"/> — grays out the thickness Fit/MSA toggles.</summary>
    public bool ThicknessNotCoupled => !ThicknessCoupled;

    public string ThicknessCouplingToolTip => ThicknessCoupled
        ? $"Coupled: value = {(string.IsNullOrWhiteSpace(Layer.Thickness.CouplingExpression) ? Layer.Thickness.CoupledTo : $"{Layer.Thickness.CouplingExpression}  where x = {Layer.Thickness.CoupledTo}")} " +
          "(not fit — determined by the master). Type '=' in the value box to change or unlink."
        : null;

    /// <summary>Refreshes the thickness display and triggers a regenerate (used after the edit dialog).</summary>
    public void ApplyEdited()
    {
        RefreshValues();
        Edited?.Invoke();
    }

    public void RefreshValues()
    {
        OnPropertyChanged(nameof(ThicknessValue));
        OnPropertyChanged(nameof(ThicknessDisplay));
        OnPropertyChanged(nameof(ThicknessHeader));
        OnPropertyChanged(nameof(ThicknessFit));
        OnPropertyChanged(nameof(ThicknessIsMSA));
        OnPropertyChanged(nameof(ThicknessCoupled));
        OnPropertyChanged(nameof(ThicknessNotCoupled));
        OnPropertyChanged(nameof(ThicknessCouplingToolTip));
        OnPropertyChanged(nameof(MaterialName));
        OnPropertyChanged(nameof(ShowMsa));
        OnPropertyChanged(nameof(GradeShades));
        foreach (var p in Parameters) p.Refresh();
    }
}
