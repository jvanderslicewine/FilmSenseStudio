using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using IOPath = System.IO.Path;

namespace FilmSenseStudio.Views.Dialogs;

/// <summary>
/// Asks how to save a layer's material: parameterized (full dispersion model) or tabulated (n,k on a
/// grid). For tabulated, the grid is either every loaded dataset wavelength or a custom range + step.
/// </summary>
public sealed partial class SaveLayerDialog : ContentDialog
{
    public SaveLayerDialog(double datasetMinNm, double datasetMaxNm, string? suggestedName = null,
        bool sourceIsTabulated = false)
    {
        InitializeComponent();

        // A tabulated material has no dispersion model to save, so "Parameterized" is not a valid target —
        // gray it out and force Tabulated. (A parameterized source can still be saved either way.)
        if (sourceIsTabulated)
        {
            ParameterizedRadio.IsEnabled = false;
            ToolTipService.SetToolTip(ParameterizedRadio,
                "This layer is already tabulated (n, k table) — there is no dispersion model to save.");
            FormatRadios.SelectedIndex = 1;   // Tabulated
            FormatHint.Text = "This layer is tabulated (n, k table), so it can only be saved tabulated.";
        }
        else
        {
            FormatRadios.SelectedIndex = 0;   // Parameterized
        }

        if (!(datasetMinNm > 0)) datasetMinNm = 200.0;
        if (!(datasetMaxNm > datasetMinNm)) datasetMaxNm = 1000.0;
        MinBox.Value = Math.Round(datasetMinNm, 2);
        MaxBox.Value = Math.Round(datasetMaxNm, 2);
        StepBox.Value = 1.0;
        if (!string.IsNullOrWhiteSpace(suggestedName))
            LayerNameBox.Text = suggestedName;
            // Focus the name box on open so typing (user or tutorial input injection) lands in it.
            Loaded += (_, _) => LayerNameBox.Focus(FocusState.Programmatic);

        // MinNm/MaxNm/StepNm are read AFTER the dialog closes; commit any typed-but-uncommitted
        // NumberBox text on Save so a value typed without Enter/tab is not silently ignored.
        PrimaryButtonClick += (_, _) => NumberBoxCommit.CommitAll(this);

        _folder = Services.LastFolder.Path
            ?? Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        LayerNameBox.TextChanged += (_, _) =>
        {
            IsPrimaryButtonEnabled = !string.IsNullOrWhiteSpace(LayerNameBox.Text);
            UpdatePathText();
        };
        IsPrimaryButtonEnabled = !string.IsNullOrWhiteSpace(LayerNameBox.Text);
        UpdatePathText();
    }

    private string _folder;
    private string _extension = ".nk";

    /// <summary>The full destination path shown in the dialog (folder + sanitized name + type).</summary>
    public string ResultPath => IOPath.Combine(_folder, FileNameStem + _extension);

    private string FileNameStem
    {
        get
        {
            string name = LayerName;
            if (string.IsNullOrWhiteSpace(name)) return "layer";
            foreach (var c in IOPath.GetInvalidFileNameChars())
                name = name.Replace(c, '_');
            return name;
        }
    }

    private void UpdatePathText()
    {
        if (PathText != null)
            PathText.Text = ResultPath;
    }

    /// <summary>Clicking the path opens the standard save dialog to change folder / name / type;
    /// the choice flows back into the shown path (and the name box).</summary>
    private void PathButton_Click(object sender, RoutedEventArgs e)
    {
        IntPtr hwnd = App.MainWindow is null
            ? IntPtr.Zero
            : WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow);

        var types = IsTabulated
            ? new[] { ("FS Studio Layer (tabulated n,k)", ".nk"), ("Tabulated n,k (text)", ".txt") }
            : new[] { ("FS Studio Layer (parameterized)", ".nk"), ("Material (JSON)", ".json") };

        string? picked = Tutorial.NativeOpenFileDialog.PickSaveFile(
            hwnd, _folder, "Save Layer", FileNameStem, types);
        if (picked is null) return;

        _folder = IOPath.GetDirectoryName(picked) ?? _folder;
        string ext = IOPath.GetExtension(picked);
        if (!string.IsNullOrEmpty(ext)) _extension = ext;
        string stem = IOPath.GetFileNameWithoutExtension(picked);
        if (!string.IsNullOrWhiteSpace(stem))
            LayerNameBox.Text = stem;   // also enables Save when the name box was still blank
        UpdatePathText();
    }

    /// <summary>Optional display / suggested file name entered in the dialog.</summary>
    public string LayerName
    {
        get => LayerNameBox.Text?.Trim() ?? string.Empty;
        set => LayerNameBox.Text = value ?? string.Empty;
    }

    /// <summary>True = tabulated (n,k table); false = parameterized (dispersion model).</summary>
    public bool IsTabulated => FormatRadios.SelectedIndex == 1;

    /// <summary>True = custom range/step; false = all dataset wavelengths.</summary>
    public bool UseCustomRange => WavelengthRadios.SelectedIndex == 1;

    public double MinNm => MinBox.Value;
    public double MaxNm => MaxBox.Value;
    public double StepNm => StepBox.Value;

    private void FormatRadios_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (TabulatedPanel != null)
            TabulatedPanel.Visibility = IsTabulated ? Visibility.Visible : Visibility.Collapsed;

        // A type-specific alternate extension does not survive a format switch; .nk fits both.
        if (IsTabulated && _extension.Equals(".json", StringComparison.OrdinalIgnoreCase))
            _extension = ".nk";
        else if (!IsTabulated && _extension.Equals(".txt", StringComparison.OrdinalIgnoreCase))
            _extension = ".nk";
        UpdatePathText();
    }

    private void WavelengthRadios_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (CustomRangePanel != null)
            CustomRangePanel.Visibility = UseCustomRange ? Visibility.Visible : Visibility.Collapsed;
    }
}
