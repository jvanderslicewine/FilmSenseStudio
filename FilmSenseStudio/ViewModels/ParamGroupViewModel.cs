using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;

namespace FilmSenseStudio.ViewModels;

/// <summary>
/// A titled group of parameter rows in the selected-layer editor. Used to present an anisotropic
/// layer as its material arms (e.g. "Cauchy XY" / "Cauchy Z"; a biaxial layer's X, Y and Z), each with its own
/// parameters, and its orientation.
/// </summary>
public sealed class ParamGroupViewModel : ObservableObject
{
    public ParamGroupViewModel(string title)
    {
        Title = title;
    }

    /// <summary>Section header (e.g. "Cauchy XY"); null/empty for an untitled (isotropic) group.</summary>
    public string Title { get; }

    public bool HasTitle => !string.IsNullOrWhiteSpace(Title);

    /// <summary>The owning layer row (for material replacement / per-direction plotting).</summary>
    public LayerRowViewModel Owner { get; init; }

    /// <summary>True when this group is a replaceable uniaxial material arm (XY or Z).</summary>
    public bool IsMaterialArm { get; init; }

    /// <summary>True for the extraordinary (Z) arm; false for the ordinary (XY) arm.</summary>
    public bool IsZ { get; init; }

    /// <summary>True for a biaxial layer's Y arm.</summary>
    public bool IsY { get; init; }

    /// <summary>The direction this arm is: Z, a biaxial layer's Y, or the first (XY; a biaxial layer's X).</summary>
    public Analysis.OpticalAxis Arm => IsZ ? Analysis.OpticalAxis.Z : IsY ? Analysis.OpticalAxis.Y : Analysis.OpticalAxis.XY;

    /// <summary>0-based EMA constituent index when this group is an EMA material slot; -1 otherwise.</summary>
    public int EmaIndex { get; init; } = -1;

    /// <summary>True for the EMA mixing group ("EMA (Bruggeman)"): clicking its header picks the
    /// mixing method instead of a material.</summary>
    public bool IsEmaMix { get; init; }

    /// <summary>True for a graded layer's gradient group ("Gradient: Linear"): clicking its
    /// header picks the grade type (Linear / Standard).</summary>
    public bool IsGradient { get; init; }

    /// <summary>Choices for the inline "Shape" combo (the Standard gradient's depth profile);
    /// null/empty hides the combo.</summary>
    public System.Collections.Generic.IReadOnlyList<string> ProfileOptions { get; init; }

    public bool HasProfileOptions => ProfileOptions is { Count: > 0 };

    /// <summary>Called with the newly selected profile index when the user changes the Shape combo.</summary>
    public System.Action<int> ProfileSelected { get; init; }

    private int _profileIndex;

    /// <summary>Selected Shape index. Seeded via <see cref="InitialProfileIndex"/>; the callback
    /// fires only on a REAL change, so the ComboBox's initial selection is a no-op.</summary>
    public int ProfileIndex
    {
        get => _profileIndex;
        set { if (SetProperty(ref _profileIndex, value)) ProfileSelected?.Invoke(value); }
    }

    public int InitialProfileIndex { init => _profileIndex = value; }

    private bool _isExpanded = true;

    /// <summary>Shows/hides the parameter rows under the header. EMA constituent groups start
    /// collapsed (the mix percentage is the working knob; the parameterization is reference).</summary>
    public bool IsExpanded
    {
        get => _isExpanded;
        set
        {
            if (SetProperty(ref _isExpanded, value))
            {
                OnPropertyChanged(nameof(CollapseGlyph));
                OnPropertyChanged(nameof(ShowProfileCombo));
            }
        }
    }

    /// <summary>The Shape combo collapses with the rest of the group.</summary>
    public bool ShowProfileCombo => HasProfileOptions && IsExpanded;

    /// <summary>Chevron: down when expanded, right when collapsed.</summary>
    public string CollapseGlyph => IsExpanded ? "" : "";

    /// <summary>Only titled groups that actually have rows can collapse — except the EMA mix
    /// group: its percentage (and depolarization) stay permanently visible.</summary>
    public bool CanCollapse => HasTitle && Parameters.Count > 0 && !IsEmaMix;

    /// <summary>
    /// Accent colour (ARGB hex, e.g. "#FF4F8DF7") used to visually distinguish one oscillator's set of
    /// parameters from the next: a coloured left bar plus a coloured small header. Null for the
    /// background and material-arm groups (no accent).
    /// </summary>
    public string AccentHex { get; init; }

    public bool HasAccent => !string.IsNullOrEmpty(AccentHex);

    /// <summary>A clickable material-arm header (replace material / graph direction).</summary>
    public bool ShowArmHeader => IsMaterialArm;

    /// <summary>A small accent-coloured header for an oscillator group (e.g. "TaucLorentz-1").</summary>
    public bool ShowOscillatorHeader => HasAccent && HasTitle;

    /// <summary>The oscillator an oscillator group edits (its eye and trash buttons act on it); null otherwise.</summary>
    public Model.Oscillators.OscillatorBase Oscillator { get; init; }

    /// <summary>Position of <see cref="Oscillator"/> in the layer's oscillator list; -1 for other groups.</summary>
    public int OscillatorIndex { get; init; } = -1;

    public bool IsOscillator => Oscillator != null;

    public bool OscillatorEnabled => Oscillator?.Enabled ?? true;

    /// <summary>Eye when the oscillator is on, crossed-out eye when it is off.</summary>
    public string EyeGlyph => OscillatorEnabled ? "" : "";

    public string EyeToolTip => OscillatorEnabled
        ? "Switch this oscillator off (it adds nothing to the dispersion and is not fit; its values are kept)"
        : "Switch this oscillator back on";

    /// <summary>A switched-off oscillator's rows are dimmed.</summary>
    public double RowsOpacity => OscillatorEnabled ? 1.0 : 0.45;

    public void RefreshOscillatorState()
    {
        OnPropertyChanged(nameof(OscillatorEnabled));
        OnPropertyChanged(nameof(EyeGlyph));
        OnPropertyChanged(nameof(EyeToolTip));
        OnPropertyChanged(nameof(RowsOpacity));
    }

    /// <summary>A plain (non-clickable) titled header, e.g. the background or difference-mode offsets group.</summary>
    public bool ShowPlainHeader => HasTitle && !IsMaterialArm && !HasAccent;

    // The plain header in two parts, so a trailing symbol shows larger: "Real Component, " + "ε₁".
    private int SymbolStart => Title?.LastIndexOf(", ε", System.StringComparison.Ordinal) is int i and >= 0 ? i + 2 : -1;

    public string TitleText => SymbolStart < 0 ? Title : Title[..SymbolStart];

    public string TitleSymbol => SymbolStart < 0 ? string.Empty : Title[SymbolStart..];

    /// <summary>The oscillator layer's "Imaginary Component, ε₂" header: no rows of its own (the oscillators follow
    /// it), with an Add button for a new oscillator.</summary>
    public bool IsEps2Header { get; init; }

    public ObservableCollection<ParamRowViewModel> Parameters { get; } = new();

    /// <summary>
    /// The parameters as the editor lays them out, side by side: a new line where a parameter
    /// <see cref="ParamRowViewModel.StartsLine"/> (each line still wraps when the panel is narrow).
    /// Read when the editor shows the group, after its parameters are in.
    /// </summary>
    public System.Collections.Generic.IReadOnlyList<ParamLineViewModel> Lines
    {
        get
        {
            var lines = new System.Collections.Generic.List<ParamLineViewModel>();
            foreach (var p in Parameters)
            {
                if (lines.Count == 0 || p.StartsLine) lines.Add(new ParamLineViewModel { MinItemWidth = IsGradient ? 180 : 120 });
                lines[^1].Parameters.Add(p);
            }
            return lines;
        }
    }
}

/// <summary>One line of a parameter group in the layer editor.</summary>
public sealed class ParamLineViewModel
{
    public System.Collections.Generic.List<ParamRowViewModel> Parameters { get; } = new();

    /// <summary>The narrowest cell on this line. A gradient's names are long: in a 120 cell "%Inhomog =" left room for
    /// about three characters before the next cell cut the value off, so -2.2937 read as -2.2.</summary>
    public double MinItemWidth { get; init; } = 120;
}
