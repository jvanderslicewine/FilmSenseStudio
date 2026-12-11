using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using FilmSenseStudio.Model;

namespace FilmSenseStudio.ViewModels;

// The "Wavelength shift" model option (Options, Instrument corrections): at the data wavelengths whose chips are on,
// the model is computed at wavelength + shift (ModelObject.WavelengthShiftNm, Optimize.ModelWavelengths). Like the
// angle offset it has no model flag: it is on while it is in use (non-zero or fitted) or was switched on here.
public sealed partial class LayerStackViewModel
{
    /// <summary>The shift (nm) added to the chosen data wavelengths in the forward model.</summary>
    public double WavelengthShift
    {
        get => _session.Model?.WavelengthShiftNm?.Value ?? 0.0;
        set
        {
            if (!double.IsFinite(value)) { OnPropertyChanged(); return; }   // a cleared box: the last value comes back
            if (_session.Model?.WavelengthShiftNm is { } p && p.Value != value)
            {
                p.Value = value;
                OnPropertyChanged();
                ScheduleGenerate();
            }
        }
    }

    /// <summary>When enabled, the fit solves the wavelength shift.</summary>
    public bool FitWavelengthShift
    {
        get => _session.Model?.WavelengthShiftNm?.Fit ?? false;
        set { if (_session.Model?.WavelengthShiftNm is { } p && p.Fit != value) { p.Fit = value; OnPropertyChanged(); } }
    }

    /// <summary>
    /// Multi-sample designation for the wavelength shift: when on, each sample fits its own shift; when off, one
    /// shift is shared across all samples. The wavelengths it applies to are the same for every sample.
    /// </summary>
    public bool WavelengthShiftIsMSA
    {
        get => _session.Model?.WavelengthShiftNm?.IsMSA ?? false;
        set
        {
            if (_session.Model?.WavelengthShiftNm is { } p && p.IsMSA != value)
            {
                p.IsMSA = value;
                OnPropertyChanged();
                ScheduleGenerate();   // GenerateAsync syncs the MSA designation to sibling samples
            }
        }
    }

    // Shown-state for the wavelength-shift option (no model flag: "off" = shift 0, not fitted, at every wavelength).
    private bool _wavelengthShiftShown;

    /// <summary>
    /// Wavelength-shift option in the Options menu. On whenever the shift is in use (non-zero or fitted) or the user
    /// switched it on; switching it off zeroes the shift, stops fitting it and gives every wavelength back to it, so
    /// an "off" option never silently moves a wavelength.
    /// </summary>
    public bool WavelengthShiftEnabled
    {
        get => _wavelengthShiftShown || WavelengthShift != 0.0 || FitWavelengthShift;
        set
        {
            _wavelengthShiftShown = value;
            if (!value)
            {
                FitWavelengthShift = false;
                WavelengthShift = 0.0;
                if (_session.Model is { WavelengthShiftWavelengths.Count: > 0 } model)
                {
                    model.WavelengthShiftWavelengths = new List<double>();
                    ShowWavelengthShiftChoices();
                    ScheduleGenerate();
                }
            }

            OnPropertyChanged();
        }
    }

    /// <summary>
    /// One chip per wavelength of the active data: on = that wavelength gets the shift. None without data, and none
    /// for data with more wavelengths than the choice is offered for (a spectrum: the shift is at every wavelength).
    /// </summary>
    public ObservableCollection<WavelengthShiftChoice> WavelengthShiftChoices { get; } = new();

    public bool HasWavelengthShiftChoices => WavelengthShiftChoices.Count > 0;

    /// <summary>A new model starts with the option as the model has it: one switched on for the last model, and not
    /// in use, goes.</summary>
    private void ResetWavelengthShiftShown()
    {
        _wavelengthShiftShown = false;
        OnPropertyChanged(nameof(WavelengthShiftEnabled));
    }

    /// <summary>Re-reads the shift and its chips from the active model and data (another sample, a new model, a fit,
    /// undo).</summary>
    private void RefreshWavelengthShift()
    {
        OnPropertyChanged(nameof(WavelengthShift));
        OnPropertyChanged(nameof(FitWavelengthShift));
        OnPropertyChanged(nameof(WavelengthShiftIsMSA));
        ShowWavelengthShiftChoices();
    }

    private void ShowWavelengthShiftChoices()
    {
        var model = _session.Model;
        double[] wavelengths = model != null && _session.MeasuredData?.Wavelengths is { } inData
                                             && inData.Length <= ModelObject.WavelengthShiftMaxChoices
            ? inData
            : Array.Empty<double>();

        // the same wavelengths keep their chips (a clicked chip keeps the focus); other data get new ones
        if (!wavelengths.SequenceEqual(WavelengthShiftChoices.Select(c => c.WavelengthNm)))
        {
            WavelengthShiftChoices.Clear();
            foreach (double w in wavelengths) WavelengthShiftChoices.Add(new WavelengthShiftChoice(w, WavelengthShiftChoiceClicked));
            OnPropertyChanged(nameof(HasWavelengthShiftChoices));
        }

        if (model == null) return;
        foreach (var c in WavelengthShiftChoices) c.Show(model.WavelengthShiftAppliesTo(c.WavelengthNm, wavelengths.Length));
    }

    /// <summary>A chip was clicked: the chips that are on become the model's chosen wavelengths. Every chip on is stored
    /// as no choice (all wavelengths), and the last chip stays on: a shift at no wavelength is the option switched off.</summary>
    private void WavelengthShiftChoiceClicked(WavelengthShiftChoice choice)
    {
        if (_session.Model is not { } model) return;
        var chosen = WavelengthShiftChoices.Where(c => c.IsOn).Select(c => c.WavelengthNm).ToList();
        if (chosen.Count == 0)
        {
            _dispatcher.TryEnqueue(() => choice.Show(true));   // the chip flips back
            return;
        }

        model.WavelengthShiftWavelengths = chosen.Count == WavelengthShiftChoices.Count ? new List<double>() : chosen;
        ScheduleGenerate();
    }
}

/// <summary>A data wavelength in the wavelength-shift option: a chip, on when the wavelength gets the shift.</summary>
public sealed class WavelengthShiftChoice : ObservableObject
{
    private readonly Action<WavelengthShiftChoice> _clicked;
    private bool _isOn;

    internal WavelengthShiftChoice(double wavelengthNm, Action<WavelengthShiftChoice> clicked)
    {
        WavelengthNm = wavelengthNm;
        _clicked = clicked;
    }

    /// <summary>The wavelength as the data name it (nm).</summary>
    public double WavelengthNm { get; }

    /// <summary>The chip's text: the wavelength in whole nm.</summary>
    public string Label => Math.Round(WavelengthNm).ToString("0", CultureInfo.InvariantCulture);

    /// <summary>The chip's state; set by a click, which the option then stores in the model.</summary>
    public bool IsOn
    {
        get => _isOn;
        set
        {
            if (_isOn == value) return;
            _isOn = value;
            OnPropertyChanged();
            _clicked(this);
        }
    }

    /// <summary>Shows the model's state (not a click: nothing is stored).</summary>
    internal void Show(bool isOn)
    {
        if (_isOn == isOn) return;
        _isOn = isOn;
        OnPropertyChanged(nameof(IsOn));
    }
}
