using System;
using FilmSenseStudio.Services;
using FilmSenseStudio.Setup;
using Microsoft.UI.Xaml.Controls;

namespace FilmSenseStudio.Views;

public sealed partial class SetupWizardPage : Page
{
    private readonly SetupWizardViewModel _vm = new();

    public SetupWizardPage()
    {
        InitializeComponent();
        DataContext = _vm;
        _vm.WizardCompleted += (_, _) => OnWizardCompleted();

        // async void event handlers must never let an exception escape: an unhandled exception on
        // the dispatcher trips the XAML-generated UnhandledException break (App.g.i.cs).
        Loaded += async (_, _) =>
        {
            try { await _vm.InitializeAsync(); }
            catch (Exception ex) { AppLog.Error("Setup wizard InitializeAsync failed", ex); }
        };
        Unloaded += async (_, _) =>
        {
            try { await _vm.CleanupAsync(); }
            catch (Exception ex) { AppLog.Error("Setup wizard CleanupAsync failed", ex); }
        };
    }

    private void OnWizardCompleted()
    {
        if (Frame is not null)
            Frame.Navigate(typeof(DashboardPage));
    }
}
