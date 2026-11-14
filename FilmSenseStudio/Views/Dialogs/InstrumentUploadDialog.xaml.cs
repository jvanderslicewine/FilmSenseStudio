#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FilmSenseStudio.Services;
using FilmSenseStudio.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace FilmSenseStudio.Views.Dialogs;

/// <summary>
/// Sends files to the instrument as its web page's Upload Files and Update Software buttons do (FS-API v2 cmds
/// 160–164, firmware 9.07): the files in pieces, then the instrument's own upload handler. When the files call for
/// it the instrument restarts (fs-1) or reboots (an update, Trans.txt, WvlCal.txt…); FS Studio waits, connects
/// again, and shows the firmware it now runs.
/// </summary>
public sealed partial class InstrumentUploadDialog : ContentDialog
{
    private readonly MeasurementViewModel _meas;
    private readonly IFsApiService _api;
    private readonly FsUploadMode _mode;
    private readonly IReadOnlyList<(string Name, byte[] Data)> _files;
    private readonly CancellationTokenSource _cts = new();
    private bool _started, _applied;

    public InstrumentUploadDialog(MeasurementViewModel meas, IFsApiService api, FsUploadMode mode, IReadOnlyList<(string Name, byte[] Data)> files)
    {
        InitializeComponent();
        _meas = meas;
        _api = api;
        _mode = mode;
        // fs-1 last: the instrument restarts the moment it has replaced its program, so files after it would be lost.
        _files = files.OrderBy(f => f.Name == "fs-1").ToList();

        bool update = mode == FsUploadMode.UpdateSoftware;
        Title = update ? "Update Software" : "Upload Files";
        PrimaryButtonText = update ? "Update" : "Upload";
        IntroText.Text = update
            ? "The instrument checks the update package, installs it and reboots, which takes about a minute. FS Studio then connects again."
            : "Each file goes where the instrument's own Upload Files puts it. fs-1 replaces the instrument's program, which then " +
              "restarts; Trans.txt, WvlCal.txt, Settings.txt and the like make it reboot. FS Studio then connects again.";
        FilesText.Text = string.Join("\n", _files.Select(f => $"{f.Name}   ({Size(f.Data.Length)})"));
        PrimaryButtonClick += OnPrimaryClick;
        Closing += (_, _) => _cts.Cancel();   // sending stops between pieces; once applied, the instrument carries on alone
    }

    private void OnPrimaryClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        args.Cancel = true;   // stays open to show the progress
        if (_started) return;
        _started = true;
        IsPrimaryButtonEnabled = false;
        _ = RunAsync();
    }

    private async Task RunAsync()
    {
        var ct = _cts.Token;
        Progress.Visibility = Visibility.Visible;
        try
        {
            await _meas.StopAlignmentIfActiveAsync();
            StatusText.Text = "Sending…";
            var progress = new Progress<double>(f =>
            {
                Progress.Value = f;
                StatusText.Text = $"Sending… {f:P0}";
            });
            var status = await _api.UploadToInstrumentAsync(_files, _mode, progress, ct);
            if (status != FsApiStatus.Ok)
            {
                Finish(Refused(status), error: true);
                return;
            }
            _applied = true;
            AppLog.Info($"Instrument upload ({_mode}): {string.Join(", ", _files.Select(f => f.Name))} sent and applied.");
            CloseButtonText = "Close";
            Progress.IsIndeterminate = true;
            await FollowAsync(ct);
        }
        catch (OperationCanceledException)
        {
            if (!_applied) AppLog.Info("Instrument upload cancelled before it was applied.");
        }
        catch (Exception ex)
        {
            AppLog.Error("Instrument upload failed", ex);
            Finish($"The upload failed: {ex.Message}", error: true);
        }
    }

    /// <summary>The instrument processes the files on its own: follow it until it is done, or has restarted and is back.</summary>
    private async Task FollowAsync(CancellationToken ct)
    {
        var giveUp = DateTime.UtcNow + TimeSpan.FromMinutes(5);
        while (_meas.IsConnected)
        {
            await Task.Delay(500, ct);
            var s = await _api.GetUploadStateAsync();   // null once the connection has dropped (the instrument restarting)
            if (s is null) continue;
            if (s.Done)
            {
                // As on its web page, a file the instrument doesn't recognize (by name or first line) is left out silently.
                Finish("Done: the instrument has processed the file" + (_files.Count == 1 ? "" : "s") + " and needed no restart.", error: false);
                return;
            }
            if (s.ChecksumError)
            {
                Finish("The update package failed the instrument's checksum check, so nothing was installed. Build or copy the package again.", error: true);
                return;
            }
            if (s.Restarting) break;
            StatusText.Text = s.State == 1 ? "The instrument is checking and installing the update…" : "The instrument is processing the files…";
            if (DateTime.UtcNow > giveUp)
            {
                Finish("The instrument hasn't finished after 5 minutes. Check it on its web page.", error: true);
                return;
            }
        }

        // It restarts: its connection drops (asking for the state notices that), then FS Studio connects again.
        StatusText.Text = "The instrument is restarting…";
        var dropBy = DateTime.UtcNow + TimeSpan.FromSeconds(60);
        while (_meas.IsConnected && DateTime.UtcNow < dropBy)
        {
            await Task.Delay(1000, ct);
            await _api.GetUploadStateAsync();
        }
        await Task.Delay(5000, ct);
        var backBy = DateTime.UtcNow + TimeSpan.FromMinutes(4);
        while (!_meas.IsConnected && DateTime.UtcNow < backBy)
        {
            StatusText.Text = "The instrument is restarting… connecting again";
            if (!_meas.IsReconnecting) await _meas.ConnectAutoAsync();   // never alongside its own reconnect attempts
            if (!_meas.IsConnected) await Task.Delay(5000, ct);
        }
        if (!_meas.IsConnected)
        {
            Finish("The instrument hasn't come back after 4 minutes. Check it, then press Connect.", error: true);
            return;
        }
        var version = await _api.GetVersionAsync();
        Finish($"Done: the instrument is back{(version is null ? "" : $", running firmware {version.SoftwareVersion}")}.", error: false);
    }

    private void Finish(string text, bool error)
    {
        Progress.Visibility = Visibility.Collapsed;
        StatusText.Text = text;
        StatusText.Foreground = (Brush)Application.Current.Resources[error ? "SystemFillColorCriticalBrush" : "SystemFillColorSuccessBrush"];
        CloseButtonText = "Close";
    }

    private string Refused(FsApiStatus status) => status switch
    {
        FsApiStatus.Busy => "The instrument is busy: it is measuring or calibrating, or its web page's upload dialog is open. Try again when it is idle.",
        FsApiStatus.BadArgument => _mode == FsUploadMode.UpdateSoftware
            ? "The instrument refused the package: it must be one FS-1_update file, and it must arrive intact."
            : "The instrument refused a file: its name (no ' or / in it, not starting with a dot), its size (up to 200 MB), or it didn't arrive intact.",
        FsApiStatus.NotSupported or FsApiStatus.NotAvailable or FsApiStatus.UnknownCommand =>
            "This instrument's firmware can't take uploads from FS Studio (it needs 9.07). Upload it once with the instrument's web page (Settings ▸ Upload Files).",
        FsApiStatus.HardwareFault => "The instrument couldn't store the file.",
        FsApiStatus.CommFailure => "The connection to the instrument was lost.",
        _ => $"The instrument refused the upload ({status}).",
    };

    private static string Size(long bytes) => bytes >= 1 << 20 ? $"{bytes / 1048576.0:0.0} MB" : $"{Math.Max(1, bytes / 1024)} KB";
}
