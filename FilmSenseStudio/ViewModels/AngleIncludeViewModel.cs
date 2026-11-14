using System;
using CommunityToolkit.Mvvm.ComponentModel;

namespace FilmSenseStudio.ViewModels;

/// <summary>One measured angle of incidence with a checkbox controlling whether it is included in the fit.</summary>
public sealed class AngleIncludeViewModel : ObservableObject
{
    private readonly Action _onChanged;
    private bool _included;

    public AngleIncludeViewModel(double angle, bool included, Action onChanged)
    {
        Angle = angle;
        _included = included;
        _onChanged = onChanged;
    }

    public double Angle { get; }

    public string Label => $"{Angle:0.##}°";

    public bool Included
    {
        get => _included;
        set
        {
            if (_included == value) return;
            _included = value;
            OnPropertyChanged();
            _onChanged?.Invoke();
        }
    }
}
