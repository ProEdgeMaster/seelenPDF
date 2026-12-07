using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Seelen.PrintSupport.Core.Ipp;
using Seelen.PrintSupport.Core.Profiles;
using Seelen.PrintSupport.Core.Schema;
using Seelen.PrintSupport.Core.Settings;

namespace Seelen.PrintSupport.App;

public sealed record Choice(string Key, string Label);
public sealed record SupplyItem(string Label, double Percent, string Display);

public sealed partial class InstalledPrinterItem(string printerName) : ObservableObject
{
    public string PrinterName { get; } = printerName;
    public string ProfileAutomationName => Res.Get("PrinterProfileAutomation", PrinterName);
    public string RemoveAutomationName => Res.Get("PrinterRemoveAutomation", PrinterName);
    [ObservableProperty] public partial PrintProfile? SelectedProfile { get; set; }
}

public sealed partial class SettingsViewModel : ObservableObject, IDisposable
{
    private readonly ISettingsSession _session;
    private readonly IIppAttributeService _ipp;
    private readonly ISettingsStore _store;
    private readonly IProfileStore _profileStore;
    private readonly CancellationTokenSource _cts = new();
    private EffectiveSettings _effective = new(new SeelenSettings(), new Dictionary<string, SettingSource>());
    private bool _loadingProfiles;
    private string? _initialSides;
    private string? _initialQuality;
    private Snapshot _baseline;

    /// <summary>Everything the user can edit, to know whether there is anything unsaved.</summary>
    private sealed record Snapshot(bool AutoRoute, bool Watermark, string WatermarkText,
                                   string? Sides, string? Quality, string? ProfileId);

    public SettingsViewModel(ISettingsSession session, IIppAttributeService ipp, ISettingsStore store, IProfileStore? profileStore = null)
    {
        _session = session;
        _ipp = ipp;
        _store = store;
        _profileStore = profileStore ?? new FileProfileStore();
        PrinterName = session.PrinterName;
        DocumentTitle = session.DocumentTitle;
        StateText = Res.Get("StateReading");
        _baseline = Capture();
    }

    public event EventHandler? CloseRequested;

    /// <summary>Asked before throwing edits away. Set by the page (it owns the dialog). Returns true to discard.</summary>
    public Func<Task<bool>>? ConfirmDiscard { get; set; }

    public ObservableCollection<SupplyItem> Supplies { get; } = [];
    public ObservableCollection<Choice> SidesChoices { get; } = [];
    public ObservableCollection<Choice> QualityChoices { get; } = [];
    public ObservableCollection<string> LoadedMedia { get; } = [];
    public ObservableCollection<PrintProfile> Profiles { get; } = [];

    [ObservableProperty] public partial PrintProfile? SelectedProfile { get; set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsProfileLocked))]
    public partial bool CanChangeProfile { get; set; } = true;
    public bool IsProfileLocked => !CanChangeProfile;
    [ObservableProperty] public partial string ProfileSummary { get; set; } = "";

    [ObservableProperty] public partial string PrinterName { get; set; }

    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasDocumentTitle))]
    public partial string? DocumentTitle { get; set; }

    public bool HasDocumentTitle => !string.IsNullOrWhiteSpace(DocumentTitle);

    [ObservableProperty] public partial string StateText { get; set; }
    [ObservableProperty] public partial bool IsBusy { get; set; }
    [ObservableProperty] public partial bool HasTelemetry { get; set; }

    /// <summary>Sections only appear when the printer really offers something to choose.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasPrintOptions))] public partial bool HasSides { get; set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasPrintOptions))] public partial bool HasQuality { get; set; }
    public bool HasPrintOptions => HasSides || HasQuality;

    [ObservableProperty] public partial bool AutoRoute { get; set; }

    [ObservableProperty] public partial bool HasManagedSettings { get; set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsAutoRouteLocked))]
    public partial bool CanEditAutoRoute { get; set; } = true;
    public bool IsAutoRouteLocked => !CanEditAutoRoute;

    [ObservableProperty] public partial bool Watermark { get; set; }
    [ObservableProperty] public partial string WatermarkText { get; set; } = "";
    [ObservableProperty] public partial Choice? SelectedSides { get; set; }
    [ObservableProperty] public partial Choice? SelectedQuality { get; set; }

    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasError))]
    public partial string? ErrorMessage { get; set; }

    public bool HasError => !string.IsNullOrEmpty(ErrorMessage);

    public bool IsDirty => Capture() != _baseline;

    private Snapshot Capture() => new(AutoRoute, Watermark, WatermarkText.Trim(),
        SelectedSides?.Key, SelectedQuality?.Key, SelectedProfile?.Id);

    public async Task LoadAsync()
    {
        IsBusy = true;
        try
        {
            if (_session.IsStandalone && !VirtualPrinterInstaller.IsInstalled() && !VirtualPrinterInstaller.IsProvisioned)
            {
                await VirtualPrinterInstaller.InstallAsync(_cts.Token);
            }

            var effective = _store.LoadEffective();
            _effective = effective;
            var d = effective.Values;
            HasManagedSettings = effective.HasPolicies;
            CanEditAutoRoute = !effective.IsLocked(SettingKeys.AutoRoute);
            CanChangeProfile = !effective.IsLocked(SettingKeys.DefaultProfileId)
                               && !(effective.IsLocked(SettingKeys.LockProfileSelection) && d.LockProfileSelection);

            var sel = _session.ReadSelection();
            AutoRoute = CanEditAutoRoute ? (sel?.AutoRoute ?? d.AutoRoute) : d.AutoRoute;
            Watermark = sel?.Watermark ?? d.Watermark;
            WatermarkText = sel?.WatermarkText ?? d.WatermarkText;
            LoadProfilesIntoView(sel);

            if (_session.Printer is null)
            {
                // No IPP device behind a virtual queue: say what the virtual printer's real state is.
                StateText = _session.IsStandalone ? VirtualPrinterState() : Res.Get("StateVirtualReady");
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
                StateText = Res.Get(_session.IsStandalone ? "StateTelemetryUnavailable" : "StateVirtualReady");
            }
        }
        finally
        {
            PopulateDeclaredLayout(_store.Load());
            _baseline = Capture();
            IsBusy = false;
        }
    }

    private static string VirtualPrinterState() =>
        Res.Get(VirtualPrinterInstaller.IsInstalled() ? "StateVirtualReady" : "StateVirtualMissing");

    // Sides/resolution declared by the virtual printer's PDC. A virtual queue has no IPP device to ask, so when the
    // printer reported nothing, offer what the PDC declares. Initial choice: the ticket, then saved settings, then 300 dpi.
    private bool _declaredSides, _declaredQuality;

    private void PopulateDeclaredLayout(SeelenSettings saved)
    {
        var layout = _session.ReadLayout();

        if (SidesChoices.Count == 0)
        {
            foreach (var key in PrintLayoutOptions.SidesKeys) SidesChoices.Add(new Choice(key, SidesLabel(key)));
            var want = layout?.Sides ?? saved.Sides;
            SelectedSides = SidesChoices.FirstOrDefault(c => c.Key == want) ?? SidesChoices[0];
            _initialSides = SelectedSides.Key;
            _declaredSides = true;
        }
        if (QualityChoices.Count == 0)
        {
            foreach (var dpi in PrintLayoutOptions.ResolutionsDpi)
                QualityChoices.Add(new Choice(dpi.ToString(System.Globalization.CultureInfo.InvariantCulture), ResolutionLabel(dpi)));
            var want = (layout?.ResolutionDpi ?? saved.ResolutionDpi).ToString(System.Globalization.CultureInfo.InvariantCulture);
            SelectedQuality = QualityChoices.FirstOrDefault(c => c.Key == want)
                ?? QualityChoices.FirstOrDefault(c => c.Key == "300")
                ?? QualityChoices[0];
            _initialQuality = SelectedQuality.Key;
            _declaredQuality = true;
        }
        HasSides = SidesChoices.Count > 0;
        HasQuality = QualityChoices.Count > 0;
    }

    private static string ResolutionLabel(int dpi) => dpi switch
    {
        150 => Res.Get("Res150"),
        300 => Res.Get("Res300"),
        600 => Res.Get("Res600"),
        _ => $"{dpi} dpi",
    };

    private void ApplySnapshot(IppSnapshot s)
    {
        StateText = Res.Get(s.State switch
        {
            PrinterStateKind.Idle => "StateReady",
            PrinterStateKind.Processing => "StatePrinting",
            PrinterStateKind.Stopped => "StateStopped",
            _ => "StateUnknown",
        });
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
                q switch { 3 => Res.Get("QualityDraft"), 4 => Res.Get("QualityNormal"), 5 => Res.Get("QualityHigh"), _ => Res.Get("QualityOther", q) }));
        SelectedQuality = QualityChoices.FirstOrDefault(c => c.Key == s.PrintQualityDefault?.ToString(System.Globalization.CultureInfo.InvariantCulture));
        _initialQuality = SelectedQuality?.Key;

        HasSides = SidesChoices.Count > 0;
        HasQuality = QualityChoices.Count > 0;
        if (s.State is not (PrinterStateKind.Idle or PrinterStateKind.Processing or PrinterStateKind.Stopped) && reasons.Count == 0)
            StateText = Res.Get("StateTelemetryUnavailable");
    }

    private static string SidesLabel(string key) => key switch
    {
        "one-sided" => Res.Get("SidesOne"),
        "two-sided-long-edge" => Res.Get("SidesLong"),
        "two-sided-short-edge" => Res.Get("SidesShort"),
        _ => key,
    };

    /// <summary>First problem with the current choices, written for the user (what is wrong and how to fix it).</summary>
    private string? Validate()
    {
        if (Watermark && string.IsNullOrWhiteSpace(WatermarkText)) return Res.Get("ErrWatermarkEmpty");
        return null;
    }

    [RelayCommand]
    private void Reset()
    {
        var d = new SeelenSettings();
        ErrorMessage = null;
        AutoRoute = d.AutoRoute;
        Watermark = d.Watermark;
        WatermarkText = d.WatermarkText;
        if (_declaredSides) SelectedSides = SidesChoices.FirstOrDefault(c => c.Key == d.Sides);
        if (_declaredQuality)
            SelectedQuality = QualityChoices.FirstOrDefault(c => c.Key == d.ResolutionDpi.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    [RelayCommand]
    private async Task ApplyAsync()
    {
        ErrorMessage = Validate();
        if (ErrorMessage is not null) return;

        var activeProfile = SelectedProfile is not null
            ? FileProfileStore.ApplyPolicies(SelectedProfile, _effective)
            : _profileStore.ResolveActive(_effective);
        var selection = new SeelenTicketSelection(
            AutoRoute,
            activeProfile.Pdf.PdfA && (AutoRoute || activeProfile.AutoSave.Enabled),
            activeProfile.AutoSave.Enabled,
            Watermark,
            WatermarkText);
        var layout = new PrintLayout(
            _declaredQuality && int.TryParse(SelectedQuality?.Key, out var dpi) ? dpi : null,
            _declaredSides ? SelectedSides?.Key : null,
            Grayscale: activeProfile.Pdf.ColorModel == PdfColorModel.Gray);
        var rule = SeelenTicketRules.Evaluate(selection);
        if (rule.Status != TicketRuleStatus.Resolved)
        {
            ErrorMessage = rule.Detail; // safety net; Validate() already covers the cases the user can reach
            return;
        }

        IsBusy = true;
        try
        {
            var applied = await _session.ApplyAsync(selection, layout, _cts.Token);
            if (!applied.Succeeded)
            {
                ErrorMessage = applied.Message ?? Res.Get("ErrApply");
                return;
            }

            var current = _store.Load();
            _store.Save(current with
            {
                AutoRoute = AutoRoute,
                Watermark = Watermark,
                WatermarkText = WatermarkText.Trim(),
                ResolutionDpi = layout.ResolutionDpi ?? current.ResolutionDpi,
                Sides = layout.Sides ?? current.Sides,
            });

            if (SelectedProfile is not null)
            {
                var set = _profileStore.Load();
                _profileStore.Save(new PrintProfileSet(SelectedProfile.Id, set.Profiles, set.PrinterProfiles));
            }

            // Only values that came from a real IPP printer are sent back to it (the declared ones are PDC options).
            if (_session.IsUserDefaultsMode && _session.Printer is not null && HasTelemetry)
            {
                int? quality = int.TryParse(SelectedQuality?.Key, out var q) ? q : null;
                var defaults = new IppDefaults(
                    Sides: !_declaredSides && SelectedSides?.Key != _initialSides ? SelectedSides?.Key : null,
                    PrintQuality: !_declaredQuality && SelectedQuality?.Key != _initialQuality ? quality : null);
                var write = await _ipp.WriteDefaultsAsync(_session.Printer, defaults, _cts.Token);
                if (!write.Succeeded)
                {
                    ErrorMessage = Res.Get("ErrPrinterRejected", string.Join("; ", write.Errors));
                    return;
                }
            }
            _baseline = Capture();
            CloseRequested?.Invoke(this, EventArgs.Empty);
        }
        catch (OperationCanceledException) { }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task CancelAsync()
    {
        if (!await ConfirmDiscardIfDirtyAsync()) return;
        CloseRequested?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>True when it is fine to close: nothing unsaved, or the user agreed to discard (the edits are then undone).</summary>
    public async Task<bool> ConfirmDiscardIfDirtyAsync()
    {
        if (!IsDirty) return true;
        if (ConfirmDiscard is not null && !await ConfirmDiscard()) return false;
        RestoreBaseline();
        return true;
    }

    private void RestoreBaseline()
    {
        var b = _baseline;
        ErrorMessage = null;
        AutoRoute = b.AutoRoute;
        Watermark = b.Watermark;
        WatermarkText = b.WatermarkText;
        SelectedSides = SidesChoices.FirstOrDefault(c => c.Key == b.Sides);
        SelectedQuality = QualityChoices.FirstOrDefault(c => c.Key == b.Quality);
        if (!string.IsNullOrEmpty(b.ProfileId))
            SelectedProfile = Profiles.FirstOrDefault(p => p.Id == b.ProfileId) ?? SelectedProfile;
    }

    public void ReloadProfiles()
    {
        LoadProfilesIntoView(_session.ReadSelection());
        _baseline = Capture();
    }

    private void LoadProfilesIntoView(SeelenTicketSelection? sel)
    {
        _loadingProfiles = true;
        try
        {
            var set = _profileStore.Load();
            var active = _profileStore.ResolveActive(_effective);
            Profiles.Clear();
            foreach (var p in set.Profiles) Profiles.Add(p);

            SelectedProfile = Profiles.FirstOrDefault(p => p.Id == active.Id) ?? Profiles[0];
            ApplyProfileToFields(active);
        }
        finally
        {
            _loadingProfiles = false;
        }
    }

    partial void OnSelectedProfileChanged(PrintProfile? value)
    {
        if (_loadingProfiles || value is null) return;
        ApplyProfileToFields(FileProfileStore.ApplyPolicies(value, _effective));
    }

    private void ApplyProfileToFields(PrintProfile p)
    {
        var parts = new List<string>
        {
            p.Pdf.PdfA ? PdfALevels.Label(p.Pdf.PdfALevel) : "PDF"
        };
        if (p.EffectiveOcr.Enabled) parts.Add("OCR");
        if (p.AutoSave.Enabled) parts.Add(Res.Get("NavAutoSave.Content"));
        if (!p.Pdf.PdfA && p.EffectiveSecurity.Encrypt) parts.Add(p.EffectiveSecurity.EncryptionLevel == PdfEncryptionLevel.Aes128 ? "AES-128" : "AES-256");
        if (p.EffectiveArchival.EmitOaisSidecar) parts.Add("OAIS");
        ProfileSummary = string.Join(" · ", parts);
    }

    public void Dispose()
    {
        _cts.Cancel();
        _cts.Dispose();
    }
}
