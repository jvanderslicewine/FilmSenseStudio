#nullable disable
using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace FilmSenseStudio.Model;

/// <summary>
/// One scalar of an optical model: its value, bounds, grid-search step, and fit / multi-sample / coupling flags.
/// Every change raises <see cref="PropertyChanged"/> (the layer editor binds to it); <see cref="SetValueSilently"/>
/// updates the value without notifying, for the optimizer's inner loops.
/// </summary>
public sealed class Parameter : INotifyPropertyChanged
{
    private double _value, _min, _max, _increment, _adjustment = 1.0;
    private bool _fit, _isMSA;
    private string _unit, _coupledTo, _couplingExpression;

    public Parameter(string name, double value, bool fit, double min, double max, double increment = 0, string unit = "")
    {
        Name = name;
        _value = value;
        _fit = fit;
        _min = min;
        _max = max;
        _increment = increment;
        _unit = unit;
    }

    public event PropertyChangedEventHandler PropertyChanged;

    // Property order is the JSON field order of saved models; keep it.
    public string Name { get; }

    public string Unit { get => _unit; set => Assign(ref _unit, value); }

    public double Value { get => _value; set => Assign(ref _value, value); }

    public double Min { get => _min; set => Assign(ref _min, value); }

    public double Max { get => _max; set => Assign(ref _max, value); }

    /// <summary>Grid-search step for the fit's starting value (≤ 0: no grid search).</summary>
    public double Increment { get => _increment; set => Assign(ref _increment, value); }

    public bool Fit { get => _fit; set => Assign(ref _fit, value); }

    /// <summary>Multi-sample analysis: each sample fits its own value instead of sharing one.</summary>
    public bool IsMSA { get => _isMSA; set => Assign(ref _isMSA, value); }

    /// <summary>
    /// Key of the master parameter this one follows (the keys of Optimize.CollectAllParamsForModel, e.g.
    /// "Thickness.Layer1"), or null when independent. A coupled parameter is never a fit variable: the forward model
    /// copies the master's value (through <see cref="CouplingExpression"/>) before every evaluation.
    /// </summary>
    public string CoupledTo
    {
        get => _coupledTo;
        set
        {
            if (_coupledTo == value) return;
            _coupledTo = value;
            if (!string.IsNullOrEmpty(value)) AnyCoupled = true;
            OnPropertyChanged(nameof(CoupledTo));
        }
    }

    /// <summary>Set once any parameter in the process has been coupled. While false no model can hold a coupling, so
    /// Optimize.ApplyCouplings (run before every forward evaluation) can skip walking the model.</summary>
    public static bool AnyCoupled { get; private set; }

    /// <summary>Coupling formula in x (the master's value), e.g. "2*x + 10"; null, empty or "x" means equality.
    /// Evaluated by CouplingMath; an invalid formula falls back to equality.</summary>
    public string CouplingExpression { get => _couplingExpression; set => Assign(ref _couplingExpression, value); }

    /// <summary>
    /// Parameter adjustment: this parameter's own multiplier on the step of a wheel or arrow-key nudge (the slider in its
    /// settings); 1 is the standard step. It is how the value is edited and has no part in the calculation.
    /// </summary>
    public double Adjustment
    {
        get => _adjustment;
        set => Assign(ref _adjustment, value > 0 && double.IsFinite(value) ? value : 1.0);
    }

    /// <summary>A saved model holds the adjustment only where it is not the standard step (Json.NET asks this).</summary>
    public bool ShouldSerializeAdjustment() => _adjustment != 1.0;

    public void SetValueSilently(double v) => _value = v;

    public void OnPropertyChanged(string n) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n));

    public Parameter DeepClone() => Copy();

    public Parameter Clone() => Copy();

    private Parameter Copy() => new(Name, Value, Fit, Min, Max, Increment, Unit)
    {
        IsMSA = IsMSA,
        CoupledTo = CoupledTo,
        CouplingExpression = CouplingExpression,
        Adjustment = Adjustment,
    };

    // Notify only on a real change (a NaN never compares equal, so assigning NaN always notifies).
    private void Assign(ref double field, double v, [CallerMemberName] string name = null)
    {
        if (field == v) return;
        field = v;
        OnPropertyChanged(name);
    }

    private void Assign(ref bool field, bool v, [CallerMemberName] string name = null)
    {
        if (field == v) return;
        field = v;
        OnPropertyChanged(name);
    }

    private void Assign(ref string field, string v, [CallerMemberName] string name = null)
    {
        if (field == v) return;
        field = v;
        OnPropertyChanged(name);
    }
}
