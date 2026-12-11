using System;
using CommunityToolkit.Mvvm.ComponentModel;
using FilmSenseStudio.Model;

namespace FilmSenseStudio.ViewModels;

/// <summary>Editable view of a single <see cref="Parameter"/> (value, Fit, MSA).</summary>
public sealed class ParamRowViewModel : ObservableObject
{
    public Parameter Param { get; }

    /// <summary>Invoked after the user edits value / Fit / MSA, so the host can regenerate.</summary>
    public Action? Edited;

    private readonly string? _displayName;

    public ParamRowViewModel(Parameter p, string? displayName = null)
    {
        Param = p;
        _displayName = displayName;
    }

    public string Name => _displayName ?? Param.Name;

    /// <summary>The name as the editor shows it, before the value: "ε∞ =".</summary>
    public string NameLabel => $"{Name} =";

    /// <summary>Starts a new line in the layer editor (Cauchy's Urbach terms; the oscillator background's UV and IR poles).</summary>
    public bool StartsLine { get; init; }

    /// <summary>The value as the layer editor shows it: 5 significant figures, trailing zeros dropped (the parameter
    /// keeps full precision; its settings show all of it).</summary>
    public string ValueText => FormatValue(Param.Value);

    internal static string FormatValue(double v)
    {
        if (!double.IsFinite(v)) return "-";
        double a = Math.Abs(v);
        if (a == 0) return "0";
        if (a >= 1e5 || a < 1e-3) return v.ToString("0.####E+0", System.Globalization.CultureInfo.InvariantCulture);
        int decimals = Math.Clamp(4 - (int)Math.Floor(Math.Log10(a)), 0, 7);
        return v.ToString(decimals == 0 ? "0" : "0." + new string('#', decimals), System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>What the value is, in full, and what clicking it does.</summary>
    public string CellToolTip =>
        $"{Name} = {Param.Value.ToString("R", System.Globalization.CultureInfo.InvariantCulture)}{(string.IsNullOrEmpty(Unit) ? "" : " " + Unit)}" +
        (IsCoupled ? "\nCoupled: click to change or unlink." : "\nClick: value, fit bounds, MSA, coupling.  Right-click: fit on / off.  Ctrl+right-click: multi-sample (MSA) on / off.  Shift+wheel: nudge.");

    public string Unit => Param.Unit;

    /// <summary>Integer-valued parameter (currently the gradient's slice count): typed or nudged
    /// values round to whole numbers, and the box steps by 1.</summary>
    public bool IsInteger => Param.Name == "Slices";

    /// <summary>NumberBox SmallChange: 1 for integer rows, the fine default otherwise.</summary>
    /// <summary>One wheel nudge: a percentage (a graded layer's %Inhomog, %Top, %Bottom) and an angle (an anisotropic
    /// layer's orientation) move 10x faster than other values.</summary>
    public double SmallStep => IsInteger ? 1.0 : Param.Unit is "%" or "°" ? 0.1 : 0.01;

    /// <summary>MSA designation is only meaningful when multiple (appended) samples are loaded.</summary>
    public bool ShowMsa => Services.AppServices.Analysis.IsMultiSample;

    public double Value
    {
        get => Param.Value;
        set
        {
            if (IsInteger && double.IsFinite(value))
                value = Math.Round(value);
            if (Param.Value != value)
            {
                Param.Value = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(ValueText));
                OnPropertyChanged(nameof(CellToolTip));
                Edited?.Invoke();
            }
        }
    }

    public bool Fit
    {
        get => Param.Fit;
        set
        {
            if (Param.Fit != value)
            {
                Param.Fit = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(CellToolTip));
                Edited?.Invoke();
            }
        }
    }

    public bool IsMSA
    {
        get => Param.IsMSA;
        set
        {
            if (Param.IsMSA != value)
            {
                // NOTE: checking MSA deliberately does NOT force Fit on. MSA only makes the VALUE (and
                // Fit choice) per-sample; whether each sample fits the parameter stays the user's call —
                // e.g. a no-film sample holds thickness 0 with Fit off while other samples fit theirs.
                Param.IsMSA = value;
                OnPropertyChanged();
                Edited?.Invoke();
            }
        }
    }

    /// <summary>True when this parameter is coupled to (derived from) another parameter.</summary>
    public bool IsCoupled => !string.IsNullOrEmpty(Param.CoupledTo);

    /// <summary>Inverse of <see cref="IsCoupled"/> — used to gray out the Fit/MSA toggles (a coupled
    /// parameter is derived from its master and is never an independent fit variable).</summary>
    public bool NotCoupled => !IsCoupled;

    public string CouplingToolTip => IsCoupled
        ? $"Coupled: value = {(string.IsNullOrWhiteSpace(Param.CouplingExpression) ? Param.CoupledTo : $"{Param.CouplingExpression}  where x = {Param.CoupledTo}")} " +
          "(not fit — determined by the master). Click it to change or unlink."
        : null;

    public double Min
    {
        get => Param.Min;
        set { if (Param.Min != value) { Param.Min = value; OnPropertyChanged(); } }
    }

    public double Max
    {
        get => Param.Max;
        set { if (Param.Max != value) { Param.Max = value; OnPropertyChanged(); } }
    }

    /// <summary>Refreshes the row's displayed values and triggers a regenerate (used after the edit dialog).</summary>
    public void ApplyEdited()
    {
        Refresh();
        Edited?.Invoke();
    }

    public void Refresh()
    {
        OnPropertyChanged(nameof(Value));
        OnPropertyChanged(nameof(ValueText));
        OnPropertyChanged(nameof(CellToolTip));
        OnPropertyChanged(nameof(Min));
        OnPropertyChanged(nameof(Max));
        OnPropertyChanged(nameof(Fit));
        OnPropertyChanged(nameof(IsMSA));
        OnPropertyChanged(nameof(ShowMsa));
        OnPropertyChanged(nameof(IsCoupled));
        OnPropertyChanged(nameof(NotCoupled));
        OnPropertyChanged(nameof(CouplingToolTip));
    }
}
