using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FilmSenseStudio.Services;
using Microsoft.UI.Xaml;

namespace FilmSenseStudio.ViewModels;

/// <summary>
/// Backs the Options page: appearance, decimal places, and display units. Writes through to
/// <see cref="ThemeService"/> and <see cref="UnitSettings"/> (the canonical-units conversion layer).
/// </summary>
public sealed partial class OptionsViewModel : ObservableObject
{
    [ObservableProperty]
    private int _themeIndex;

    // The theme FS Studio started with (the first visit's: only this page changes it).
    private static ElementTheme? _startupTheme;

    public OptionsViewModel()
    {
        _startupTheme ??= ThemeService.CurrentTheme;
        _themeIndex = ThemeService.CurrentTheme switch
        {
            ElementTheme.Light => 0,
            ElementTheme.Dark => 1,
            _ => 2,
        };
    }

    partial void OnThemeIndexChanged(int value)
    {
        ThemeService.SetTheme(value switch
        {
            0 => ElementTheme.Light,
            1 => ElementTheme.Dark,
            _ => ElementTheme.Default,
        });
        OnPropertyChanged(nameof(OfferRestart));
    }

    /// <summary>The theme changed since FS Studio started: text colored in code keeps the old theme's colors until a
    /// restart, so the card offers one (Windows).</summary>
    public bool OfferRestart =>
#if HAS_UNO
        false;
#else
        ThemeService.CurrentTheme != _startupTheme;
#endif

    /// <summary>The hints that pop up when the pointer rests on a control (<see cref="HintService"/>).</summary>
    public bool ShowHints
    {
        get => HintService.ShowHints;
        set { HintService.ShowHints = value; OnPropertyChanged(); }
    }

    public int Decimals
    {
        get => UnitSettings.Current.Decimals;
        set { UnitSettings.Current.Decimals = value; OnPropertyChanged(); }
    }

    public int ErrorSigFigs
    {
        get => UnitSettings.Current.ErrorSigFigs;
        set { UnitSettings.Current.ErrorSigFigs = value; OnPropertyChanged(); }
    }

    public int ThicknessIndex
    {
        get => (int)UnitSettings.Current.Thickness;
        set { UnitSettings.Current.Thickness = (ThicknessUnit)value; OnPropertyChanged(); }
    }

    public int SubstrateThicknessIndex
    {
        get => (int)UnitSettings.Current.SubstrateThickness;
        set { UnitSettings.Current.SubstrateThickness = (SubstrateThicknessUnit)value; OnPropertyChanged(); }
    }

    public int WavelengthIndex
    {
        get => (int)UnitSettings.Current.Wavelength;
        set { UnitSettings.Current.Wavelength = (WavelengthUnit)value; OnPropertyChanged(); }
    }

    public int OpticalIndex
    {
        get => (int)UnitSettings.Current.Optical;
        set { UnitSettings.Current.Optical = (OpticalPropertyMode)value; OnPropertyChanged(); }
    }

    public int LengthIndex
    {
        get => (int)UnitSettings.Current.Length;
        set { UnitSettings.Current.Length = (LengthUnit)value; OnPropertyChanged(); }
    }

    public int TimeIndex
    {
        get => (int)UnitSettings.Current.Time;
        set { UnitSettings.Current.Time = (TimeUnit)value; OnPropertyChanged(); }
    }

    // ---- Instrument ------------------------------------------------------

    public bool UseSimulation
    {
        get => InstrumentSettings.Current.UseSimulation;
        set
        {
            _ = SwitchSimulationAsync(value);   // saves it first (unless refused)
            OnPropertyChanged();
        }
    }

    /// <summary>Saved, then switched: it disconnects the instrument, so it is refused while a run goes on.</summary>
    private async Task SwitchSimulationAsync(bool on)
    {
        try { await App.SwitchSimulationAsync(on); }
        catch (System.Exception ex) { AppLog.Error("Switching the simulation failed", ex); }
        await Task.Yield();   // after the toggle's own update, so a refused switch shows the saved choice again
        OnPropertyChanged(nameof(UseSimulation));
    }

    /// <summary>Simulation can be switched now (nothing runs on the instrument: switching disconnects it).</summary>
    public bool CanSwitchSimulation => App.CanSwitchSimulation;

    /// <summary>Re-reads what a run ending (or the status bar's toggle) can change while the page shows.</summary>
    public void RefreshSimulation()
    {
        OnPropertyChanged(nameof(CanSwitchSimulation));
        OnPropertyChanged(nameof(UseSimulation));
    }

    /// <summary>The simulated instrument has the source waveplate rotator (from its next connect).</summary>
    public bool SimulateSourceWaveplate
    {
        get => InstrumentSettings.Current.SimulateSourceWaveplate;
        set
        {
            InstrumentSettings.Current.SimulateSourceWaveplate = value;
            OnPropertyChanged();
        }
    }

    /// <summary>The measurement history's recycle bin: restore deleted measurements, or remove them for good. The
    /// app-lifetime history's (a view model per visit stayed subscribed to every history change for good).</summary>
    public MeasurementLogViewModel RecycleBin => AppServices.MeasurementViewModel.Log;

    /// <summary>Map mode's stage coordinates: 0 = X, Y (default), 1 = R, θ.</summary>
    public int StageCoordinatesIndex
    {
        get => MapSettings.Current.PolarCoordinates ? 1 : 0;
        set
        {
            if (value < 0) return;
            MapSettings.Current.PolarCoordinates = value == 1;
            OnPropertyChanged();
        }
    }

    /// <summary>Ask for a file name for each measurement right after it is captured.</summary>
    public bool NameAtMeasurement
    {
        get => InstrumentSettings.Current.NameAtMeasurement;
        set { InstrumentSettings.Current.NameAtMeasurement = value; OnPropertyChanged(); }
    }

    /// <summary>Days a deleted measurement stays in the measurement history's recycle bin.</summary>
    public double RecycleBinDays
    {
        get => InstrumentSettings.Current.RecycleBinDays;
        set
        {
            if (!double.IsFinite(value)) return;
            InstrumentSettings.Current.RecycleBinDays = (int)Math.Round(value);
            OnPropertyChanged();
        }
    }

    public bool AutoConnect
    {
        get => InstrumentSettings.Current.AutoConnect;
        set { InstrumentSettings.Current.AutoConnect = value; OnPropertyChanged(); }
    }

    public string InstrumentAddress
    {
        get => InstrumentSettings.Current.Address;
        set { InstrumentSettings.Current.Address = value; OnPropertyChanged(); }
    }

    /// <summary>The Measurement panel's acquisition time, in seconds: set here, it changes there (the panel clamps it and
    /// shows it in the s, ms or µs that reads best). A cleared box changes nothing.</summary>
    public double DefaultAcquisitionTime
    {
        get => AppServices.MeasurementViewModel.AcquisitionTimeSeconds;
        set
        {
            if (!double.IsFinite(value) || value <= 0) return;
            var measurement = AppServices.MeasurementViewModel;
            measurement.MeasTimeUnitIndex = 0;   // seconds, then the value
            measurement.MeasTimeValue = value;
            OnPropertyChanged();
        }
    }

    public string DefaultModel
    {
        get => InstrumentSettings.Current.DefaultModel;
        set { InstrumentSettings.Current.DefaultModel = value; OnPropertyChanged(); }
    }

    // ---- Setup wizard ----------------------------------------------------

    public bool ShowSetupWizardOnStartup
    {
        get => SetupSettings.Current.ShowWizardOnStartup;
        set { SetupSettings.Current.ShowWizardOnStartup = value; OnPropertyChanged(); }
    }

    public string QcReportsFolder
    {
        get => SetupSettings.Current.QcReportsFolder;
        set { SetupSettings.Current.QcReportsFolder = value; OnPropertyChanged(); }
    }

    // ---- Factory Setup ---------------------------------------------------

    /// <summary>Shows the technician-only Factory Setup screen in the navigation rail.</summary>
    public bool FactorySetupModeEnabled
    {
        get => FactorySetupSettings.Current.ModeEnabled;
        set
        {
            FactorySetupSettings.Current.ModeEnabled = value;
            OnPropertyChanged();
        }
    }

    /// <summary>Open Factory Setup when the app launches (only meaningful while the mode is on).</summary>
    public bool OpenFactorySetupOnStartup
    {
        get => FactorySetupSettings.Current.OpenOnStartup;
        set { FactorySetupSettings.Current.OpenOnStartup = value; OnPropertyChanged(); }
    }

    // ---- Analysis --------------------------------------------------------

    public bool AutoFit
    {
        get => AnalysisSettings.Current.AutoFit;
        set { AnalysisSettings.Current.AutoFit = value; OnPropertyChanged(); }
    }

    /// <summary>The AI fit's default glass substrate, as shown on the page (set here or from the AI's prompt).</summary>
    public string AiGlassText => AiGlassDefault.Load()?.Label ?? "None (the AI asks each time)";

    public bool HasAiGlass => AiGlassDefault.Load() != null;

    public void RefreshAiGlass()
    {
        OnPropertyChanged(nameof(AiGlassText));
        OnPropertyChanged(nameof(HasAiGlass));
    }

    /// <summary>Offer to rename old/non-compliant file extensions to the FS Studio formats on open
    /// (.fs data, .nk layer, .mod model, .proj project).</summary>
    public bool OfferFormatUpgrade
    {
        get => AnalysisSettings.Current.OfferFormatUpgrade;
        set { AnalysisSettings.Current.OfferFormatUpgrade = value; OnPropertyChanged(); }
    }

    public bool LiveNarrationEnabled
    {
        get => AiSettings.Current.LiveNarrationEnabled;
        set { AiSettings.Current.LiveNarrationEnabled = value; OnPropertyChanged(); }
    }

    /// <summary>Default thickness approach for NEWLY opened data (0 Automatic by data kind,
    /// 1 Standard, 2 Stealing). Saved models/projects keep the approach they were saved with.</summary>
    public int RoughnessApproachIndex
    {
        get => AnalysisSettings.Current.RoughnessStealingUserDefault switch
        {
            "Standard" => 1,
            "Stealing" => 2,
            _ => 0,
        };
        set
        {
            AnalysisSettings.Current.RoughnessStealingUserDefault = value switch
            {
                1 => "Standard",
                2 => "Stealing",
                _ => string.Empty,
            };
            OnPropertyChanged();
        }
    }

    /// <summary>LED-lineshape quadrature density: 0 = high accuracy, 1 = average, 2 = sparse, 3 = Auto (FS-1's adaptive LED
    /// integration, the default).</summary>
    public int LedQuadratureIndex
    {
        get => (int)AnalysisSettings.Current.LedQuadrature;
        set
        {
            if (value < 0) return;
            AnalysisSettings.Current.LedQuadrature = (Data.LedQuadratureDensity)value;
            OnPropertyChanged();
        }
    }

    // ---- Diagnostics -----------------------------------------------------

    /// <summary>Full path of the single universal diagnostic log.</summary>
    public string LogPath => AppLog.FilePath;

    /// <summary>Opens the folder containing the diagnostic log.</summary>
    [RelayCommand]
    private async Task OpenLogAsync()
    {
        try
        {
            AppLog.Info("Open log requested (Options).");
            var dir = System.IO.Path.GetDirectoryName(AppLog.FilePath);
            if (!string.IsNullOrEmpty(dir))
                await Windows.System.Launcher.LaunchFolderPathAsync(dir);
        }
        catch
        {
            // Ignore launch failures.
        }
    }
}
