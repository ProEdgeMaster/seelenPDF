using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Seelen.PrintSupport.Core.Ipp;
using Seelen.PrintSupport.Core.Schema;
using Seelen.PrintSupport.Core.Settings;

namespace Seelen.PrintSupport.App;

public sealed record Choice(string Key, string Label);
public sealed record SupplyItem(string Label, double Percent, string Display);

public sealed partial class SettingsViewModel : ObservableObject, IDisposable
{
    private readonly ISettingsSession _session;
    private readonly IIppAttributeService _ipp;
    private readonly ISettingsStore _store;
    private readonly CancellationTokenSource _cts = new();
    private string? _initialSides;
    private string? _initialQuality;

    public SettingsViewModel(ISettingsSession session, IIppAttributeService ipp, ISettingsStore store)
    {
        _session = session;
        _ipp = ipp;
        _store = store;
        PrinterName = session.PrinterName;
        DocumentTitle = session.DocumentTitle;
    }

    public event EventHandler? CloseRequested;

    public ObservableCollection<SupplyItem> Supplies { get; } = [];
    public ObservableCollection<Choice> SidesChoices { get; } = [];
    public ObservableCollection<Choice> QualityChoices { get; } = [];
    public ObservableCollection<string> LoadedMedia { get; } = [];

    [ObservableProperty] public partial string PrinterName { get; set; }
    [ObservableProperty] public partial string? DocumentTitle { get; set; }
    [ObservableProperty] public partial string StateText { get; set; } = "Reading printer…";
    [ObservableProperty] public partial bool IsBusy { get; set; }
    [ObservableProperty] public partial bool HasTelemetry { get; set; }

    [ObservableProperty] public partial bool AutoRoute { get; set; }
    [ObservableProperty] public partial bool PdfA { get; set; }
    [ObservableProperty] public partial bool SilentExport { get; set; }
    [ObservableProperty] public partial bool Watermark { get; set; }
    [ObservableProperty] public partial string WatermarkText { get; set; } = "";
    [ObservableProperty] public partial Choice? SelectedSides { get; set; }
    [ObservableProperty] public partial Choice? SelectedQuality { get; set; }

    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasError))]
    public partial string? ErrorMessage { get; set; }

    public bool HasError => !string.IsNullOrEmpty(ErrorMessage);

    /// <summary>True when opened outside a print dialog: the window then manages the virtual printer itself.</summary>
    public bool ShowVirtualPrinter => _session.IsStandalone;

    [ObservableProperty] public partial string VirtualPrinterStatus { get; set; } = "";

    [RelayCommand]
    private async Task InstallVirtualPrinterAsync()
    {
        IsBusy = true;
        try
        {
            var r = await VirtualPrinterInstaller.InstallAsync(_cts.Token);
            VirtualPrinterStatus = r.Message;
        }
        finally { IsBusy = false; }
    }

    [RelayCommand]
    private async Task RemoveVirtualPrinterAsync()
    {
        IsBusy = true;
        try
        {
            var r = await VirtualPrinterInstaller.RemoveAsync(_cts.Token);
            VirtualPrinterStatus = r.Message;
        }
        finally { IsBusy = false; }
    }

    public async Task LoadAsync()
    {
        IsBusy = true;
        try
        {
            if (ShowVirtualPrinter)
            {
                // Standalone launch. The queue is created automatically only the first time for this user
                // (the package normally does it); a queue that was removed later is not recreated behind their back.
                if (VirtualPrinterInstaller.IsInstalled())
                {
                    VirtualPrinterInstaller.IsProvisioned = true;
                    VirtualPrinterStatus = "Virtual printer \"Seelen Print\" is installed.";
                }
                else if (!VirtualPrinterInstaller.IsProvisioned)
                {
                    var r = await VirtualPrinterInstaller.InstallAsync(_cts.Token);
                    VirtualPrinterStatus = r.Message;
                }
                else
                {
                    VirtualPrinterStatus = "Virtual printer \"Seelen Print\" is not installed. Use \"Install / reinstall\" to add it again.";
                }
            }

            var d = _store.Load();
            var sel = _session.ReadSelection();
            AutoRoute = sel?.AutoRoute ?? d.AutoRoute;
            PdfA = sel?.PdfA ?? d.PdfA;
            SilentExport = sel?.SilentExport ?? d.SilentExport;
            Watermark = sel?.Watermark ?? d.Watermark;
            WatermarkText = sel?.WatermarkText ?? d.WatermarkText;

            if (_session.Printer is null)
            {
                StateText = _session.IsStandalone ? "No printer attached" : "Virtual printer · Ready";
                return;
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            try
            {
                var snapshot = await _ipp.ReadSnapshotAsync(_session.Printer, timeout.Token);
                ApplySnapshot(snapshot);
                HasTelemetry = true;
            }
            catch (Exception ex) when (ex is TimeoutException or OperationCanceledException
                                          or System.Runtime.InteropServices.COMException or InvalidOperationException)
            {
                // Virtual queues have no IPP device behind them: this is the expected path there.
                StateText = _session.IsStandalone ? "Printer telemetry unavailable" : "Virtual printer · Ready";
            }
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void ApplySnapshot(IppSnapshot s)
    {
        StateText = s.State switch
        {
            PrinterStateKind.Idle => "Ready",
            PrinterStateKind.Processing => "Printing",
            PrinterStateKind.Stopped => "Stopped",
            _ => "Unknown",
        };
        var reasons = s.StateReasons.Where(r => r != "none").Take(3).ToList();
        if (reasons.Count > 0) StateText += " · " + string.Join(", ", reasons);

        Supplies.Clear();
        foreach (var sup in s.Supplies)
            Supplies.Add(new SupplyItem(
                string.IsNullOrWhiteSpace(sup.Colorant) ? sup.Description : $"{sup.Description} ({sup.Colorant})",
                sup.LevelPercent ?? 0,
                sup.LevelPercent is { } p ? $"{p}%" : "n/a"));

        LoadedMedia.Clear();
        foreach (var m in s.MediaReady.DistinctBy(m => (m.XHundredthsMm, m.YHundredthsMm, m.Source)))
            LoadedMedia.Add($"{m.XHundredthsMm / 100.0:0.#} × {m.YHundredthsMm / 100.0:0.#} mm" +
                            (m.Source is null ? "" : $" · {m.Source}"));

        SidesChoices.Clear();
        foreach (var k in s.SidesSupported) SidesChoices.Add(new Choice(k, SidesLabel(k)));
        SelectedSides = SidesChoices.FirstOrDefault(c => c.Key == s.SidesDefault);
        _initialSides = SelectedSides?.Key;

        QualityChoices.Clear();
        foreach (var q in s.PrintQualitySupported)
            QualityChoices.Add(new Choice(q.ToString(System.Globalization.CultureInfo.InvariantCulture),
                q switch { 3 => "Draft", 4 => "Normal", 5 => "High", _ => $"Quality {q}" }));
        SelectedQuality = QualityChoices.FirstOrDefault(c => c.Key == s.PrintQualityDefault?.ToString(System.Globalization.CultureInfo.InvariantCulture));
        _initialQuality = SelectedQuality?.Key;
    }

    private static string SidesLabel(string key) => key switch
    {
        "one-sided" => "One-sided",
        "two-sided-long-edge" => "Two-sided (long edge)",
        "two-sided-short-edge" => "Two-sided (short edge)",
        _ => key,
    };

    [RelayCommand]
    private async Task ApplyAsync()
    {
        ErrorMessage = null;
        var selection = new SeelenTicketSelection(AutoRoute, PdfA, SilentExport, Watermark, WatermarkText);
        var rule = SeelenTicketRules.Evaluate(selection);
        if (rule.Status != TicketRuleStatus.Resolved)
        {
            ErrorMessage = rule.Detail;
            return;
        }

        IsBusy = true;
        try
        {
            var applied = await _session.ApplyAsync(selection, _cts.Token);
            if (!applied.Succeeded)
            {
                ErrorMessage = applied.Message ?? "Settings could not be applied.";
                return;
            }

            var current = _store.Load();
            _store.Save(current with
            {
                AutoRoute = AutoRoute, PdfA = PdfA, SilentExport = SilentExport,
                Watermark = Watermark, WatermarkText = WatermarkText.Trim(),
            });

            if (_session.IsUserDefaultsMode && _session.Printer is not null && HasTelemetry)
            {
                int? quality = int.TryParse(SelectedQuality?.Key, out var q) ? q : null;
                var defaults = new IppDefaults(
                    Sides: SelectedSides?.Key != _initialSides ? SelectedSides?.Key : null,
                    PrintQuality: SelectedQuality?.Key != _initialQuality ? quality : null);
                var write = await _ipp.WriteDefaultsAsync(_session.Printer, defaults, _cts.Token);
                if (!write.Succeeded)
                {
                    ErrorMessage = "The printer rejected: " + string.Join("; ", write.Errors);
                    return;
                }
            }
            CloseRequested?.Invoke(this, EventArgs.Empty);
        }
        catch (OperationCanceledException) { }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void Cancel() => CloseRequested?.Invoke(this, EventArgs.Empty);

    public void Dispose()
    {
        _cts.Cancel();
        _cts.Dispose();
    }
}
