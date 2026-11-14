using System;
using System.IO;
using Windows.Storage;

namespace FilmSenseStudio.Services;

/// <summary>Persisted first-time setup wizard preferences.</summary>
public sealed class SetupSettings
{
    public static SetupSettings Current { get; } = new();

    private const string KeyHasCompleted = "Setup.HasCompletedSetup";
    private const string KeyShowOnStartup = "Setup.ShowWizardOnStartup";
    private const string KeyQcFolder = "Setup.QcReportsFolder";

    // Computed (not a cached static field) so it never depends on static-initialization order:
    // `Current = new()` runs the instance field initializers below, which reference this. A cached
    // field declared after `Current` would still be null at that point -> Path.Combine(null,...).
    public static string DefaultQcReportsFolder
    {
        get
        {
            string common = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
            if (string.IsNullOrEmpty(common))
                common = Path.GetTempPath();
            return Path.Combine(common, "Film Sense", "QC Reports");
        }
    }

    private bool _hasCompletedSetup;
    private bool _showWizardOnStartup = true;
    private string _qcReportsFolder = DefaultQcReportsFolder;

    private SetupSettings() => Load();

    public event EventHandler? Changed;

    public bool HasCompletedSetup
    {
        get => _hasCompletedSetup;
        set => SetValue(ref _hasCompletedSetup, value, KeyHasCompleted);
    }

    public bool ShowWizardOnStartup
    {
        get => _showWizardOnStartup;
        set => SetValue(ref _showWizardOnStartup, value, KeyShowOnStartup);
    }

    public string QcReportsFolder
    {
        get => string.IsNullOrWhiteSpace(_qcReportsFolder) ? DefaultQcReportsFolder : _qcReportsFolder;
        set => SetValue(ref _qcReportsFolder, string.IsNullOrWhiteSpace(value) ? DefaultQcReportsFolder : value.Trim(), KeyQcFolder);
    }

    private void SetValue<T>(ref T field, T value, string key)
    {
        if (Equals(field, value)) return;
        field = value;
        TryPersist(key, value);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private void Load()
    {
        try
        {
            var v = ApplicationData.Current.LocalSettings.Values;
            if (v.TryGetValue(KeyHasCompleted, out var c) && c is bool cv) _hasCompletedSetup = cv;
            if (v.TryGetValue(KeyShowOnStartup, out var s) && s is bool sv) _showWizardOnStartup = sv;
            if (v.TryGetValue(KeyQcFolder, out var q) && q is string qs && !string.IsNullOrWhiteSpace(qs))
                _qcReportsFolder = qs;
        }
        catch
        {
            // Unpackaged / no storage: use defaults.
        }
    }

    private static void TryPersist(string key, object? value)
    {
        if (value is null) return;
        try
        {
            ApplicationData.Current.LocalSettings.Values[key] = value;
        }
        catch
        {
            // Ignore persistence failures.
        }
    }
}
