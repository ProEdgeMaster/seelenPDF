using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Seelen.PrintSupport.Core.Diagnostics;
using Seelen.PrintSupport.Core.Profiles;
using Seelen.PrintSupport.Core.Settings;

namespace Seelen.PrintSupport.App;

public sealed partial class AppOptionsViewModel : ObservableObject, IDisposable
{
    private readonly ISettingsStore _store;
    private readonly IProfileStore _profileStore;
    private readonly CancellationTokenSource _cts = new();
    private string _initialUiLanguage = "";
    private Snapshot _baseline;

    private sealed record Snapshot(
        string AppTheme,
        string UiLanguage,
        bool AlwaysOnTop,
        string LogLevel,
        int LogMaxSizeMb,
        int LogMaxArchives,
        bool SyslogEnabled,
        string SyslogHost,
        string SyslogPortText,
        bool SyslogUseTls);

    public AppOptionsViewModel(ISettingsStore? store = null, IProfileStore? profileStore = null)
    {
        _store = store ?? new LocalSettingsStore();
        _profileStore = profileStore ?? new FileProfileStore();

        AppThemeChoices =
        [
            new Choice("System", Res.Get("ThemeSystem")),
            new Choice("Light", Res.Get("ThemeLight")),
            new Choice("Dark", Res.Get("ThemeDark")),
        ];
        UiLanguageChoices =
        [
            new Choice("", Res.Get("UiLangSystem")),
            new Choice("pt-PT", "Português (Portugal)"),
            new Choice("en-US", "English (United States)"),
        ];
        LogLevelChoices =
        [
            new Choice(nameof(LogLevel.Debug), "Debug"),
            new Choice(nameof(LogLevel.Info), "Info"),
            new Choice(nameof(LogLevel.Warn), "Warn"),
            new Choice(nameof(LogLevel.Error), "Error"),
            new Choice(nameof(LogLevel.Audit), "Audit"),
        ];
        LogMaxSizeMbChoices =
        [
            new Choice("1", "1 MB"),
            new Choice("2", "2 MB"),
            new Choice("5", "5 MB"),
            new Choice("10", "10 MB"),
            new Choice("20", "20 MB"),
        ];
        LogMaxArchivesChoices =
        [
            new Choice("3", "3"),
            new Choice("5", "5"),
            new Choice("10", "10"),
            new Choice("20", "20"),
        ];

        SelectedAppTheme = AppThemeChoices[0];
        SelectedUiLanguage = UiLanguageChoices[0];
        SelectedLogLevel = LogLevelChoices[1];
        SelectedLogMaxSizeMb = LogMaxSizeMbChoices[1];
        SelectedLogMaxArchives = LogMaxArchivesChoices[1];
        _baseline = Capture();
    }

    public event EventHandler? CloseRequested;
    public Func<Task<bool>>? ConfirmDiscard { get; set; }

    public ObservableCollection<Choice> AppThemeChoices { get; }
    public ObservableCollection<Choice> UiLanguageChoices { get; }
    public ObservableCollection<Choice> LogLevelChoices { get; }
    public ObservableCollection<Choice> LogMaxSizeMbChoices { get; }
    public ObservableCollection<Choice> LogMaxArchivesChoices { get; }
    public ObservableCollection<PrintProfile> Profiles { get; } = [];
    public ObservableCollection<InstalledPrinterItem> InstalledPrinters { get; } = [];

    [ObservableProperty] public partial bool IsBusy { get; set; }
    [ObservableProperty] public partial bool HasManagedSettings { get; set; }
    [ObservableProperty] public partial bool CanEditLogLevel { get; set; } = true;
    [ObservableProperty] public partial bool CanEditSyslogEnabled { get; set; } = true;
    [ObservableProperty] public partial bool CanEditSyslogHost { get; set; } = true;
    [ObservableProperty] public partial bool CanEditSyslogPort { get; set; } = true;
    [ObservableProperty] public partial bool CanEditSyslogUseTls { get; set; } = true;

    [ObservableProperty] public partial Choice? SelectedAppTheme { get; set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowUiLanguageRestartHint))]
    public partial Choice? SelectedUiLanguage { get; set; }
    public bool ShowUiLanguageRestartHint => (SelectedUiLanguage?.Key ?? "") != _initialUiLanguage;

    [ObservableProperty] public partial bool AlwaysOnTop { get; set; } = true;
    [ObservableProperty] public partial Choice? SelectedLogLevel { get; set; }
    [ObservableProperty] public partial Choice? SelectedLogMaxSizeMb { get; set; }
    [ObservableProperty] public partial Choice? SelectedLogMaxArchives { get; set; }

    [ObservableProperty] public partial bool SyslogEnabled { get; set; }
    [ObservableProperty] public partial string SyslogHost { get; set; } = "";
    [ObservableProperty] public partial string SyslogPortText { get; set; } = "6514";
    [ObservableProperty] public partial bool SyslogUseTls { get; set; } = true;
    [ObservableProperty] public partial string SyslogTestStatus { get; set; } = "";

    [ObservableProperty] public partial string VirtualPrinterStatus { get; set; } = "";
    [ObservableProperty] public partial string NewPrinterName { get; set; } = "";
    [ObservableProperty] public partial PrintProfile? NewPrinterProfile { get; set; }

    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasError))]
    public partial string? ErrorMessage { get; set; }
    public bool HasError => !string.IsNullOrEmpty(ErrorMessage);

    public bool IsDirty => Capture() != _baseline;

    private Snapshot Capture() => new(
        SelectedAppTheme?.Key ?? "System",
        SelectedUiLanguage?.Key ?? "",
        AlwaysOnTop,
        SelectedLogLevel?.Key ?? nameof(LogLevel.Info),
        int.TryParse(SelectedLogMaxSizeMb?.Key, out var mb) ? mb : 2,
        int.TryParse(SelectedLogMaxArchives?.Key, out var arch) ? arch : 5,
        SyslogEnabled,
        SyslogHost.Trim(),
        SyslogPortText.Trim(),
        SyslogUseTls);

    public void Load()
    {
        var effective = _store.LoadEffective();
        var d = effective.Values;
        HasManagedSettings = effective.HasPolicies;
        CanEditLogLevel = !effective.IsLocked(SettingKeys.LogLevel);
        CanEditSyslogEnabled = !effective.IsLocked(SettingKeys.SyslogEnabled);
        CanEditSyslogHost = !effective.IsLocked(SettingKeys.SyslogHost);
        CanEditSyslogPort = !effective.IsLocked(SettingKeys.SyslogPort);
        CanEditSyslogUseTls = !effective.IsLocked(SettingKeys.SyslogUseTls);

        SelectedAppTheme = AppThemeChoices.FirstOrDefault(c => c.Key == d.AppTheme) ?? AppThemeChoices[0];
        _initialUiLanguage = d.UiLanguage;
        SelectedUiLanguage = UiLanguageChoices.FirstOrDefault(c => c.Key == d.UiLanguage) ?? UiLanguageChoices[0];
        OnPropertyChanged(nameof(ShowUiLanguageRestartHint));
        AlwaysOnTop = d.AlwaysOnTop;
        SelectedLogLevel = LogLevelChoices.FirstOrDefault(c => c.Key == d.LogLevel.ToString()) ?? LogLevelChoices[1];
        SelectedLogMaxSizeMb = LogMaxSizeMbChoices.FirstOrDefault(c => c.Key == d.LogMaxSizeMb.ToString(CultureInfo.InvariantCulture)) ?? LogMaxSizeMbChoices[1];
        SelectedLogMaxArchives = LogMaxArchivesChoices.FirstOrDefault(c => c.Key == d.LogMaxArchives.ToString(CultureInfo.InvariantCulture)) ?? LogMaxArchivesChoices[1];

        SyslogEnabled = d.SyslogEnabled;
        SyslogHost = d.SyslogHost;
        SyslogPortText = d.SyslogPort.ToString(CultureInfo.InvariantCulture);
        SyslogUseTls = d.SyslogUseTls;
        SyslogTestStatus = "";

        RefreshVirtualPrinters();
        _baseline = Capture();
    }

    public void RefreshVirtualPrinters()
    {
        var set = _profileStore.Load();
        Profiles.Clear();
        foreach (var p in set.Profiles) Profiles.Add(p);

        var map = set.PrinterProfiles;
        InstalledPrinters.Clear();
        foreach (var name in VirtualPrinterInstaller.ListInstalledPrinters())
        {
            var item = new InstalledPrinterItem(name);
            var mappedId = map is not null && map.TryGetValue(name, out var id) ? id : set.ActiveProfileId;
            item.SelectedProfile = Profiles.FirstOrDefault(p => string.Equals(p.Id, mappedId, StringComparison.OrdinalIgnoreCase))
                                   ?? Profiles.FirstOrDefault();
            InstalledPrinters.Add(item);
        }
        NewPrinterProfile ??= Profiles.FirstOrDefault();
        VirtualPrinterStatus = InstalledPrinters.Count > 0
            ? Res.Get("VpInstalled")
            : Res.Get("VpNotInstalled");
    }

    [RelayCommand]
    private async Task InstallVirtualPrinterAsync()
    {
        IsBusy = true;
        try
        {
            var r = await VirtualPrinterInstaller.InstallAsync(_cts.Token);
            RefreshVirtualPrinters();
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
            RefreshVirtualPrinters();
            VirtualPrinterStatus = r.Message;
        }
        finally { IsBusy = false; }
    }

    [RelayCommand]
    private async Task AddVirtualPrinterAsync()
    {
        var name = NewPrinterName.Trim();
        if (name.Length == 0)
        {
            ErrorMessage = Res.Get("ErrPrinterNameEmpty");
            return;
        }
        ErrorMessage = null;
        IsBusy = true;
        try
        {
            var r = await VirtualPrinterInstaller.InstallNamedAsync(name, _cts.Token);
            if (r.Success)
            {
                var set = _profileStore.Load();
                var map = set.PrinterProfiles is null
                    ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    : new Dictionary<string, string>(set.PrinterProfiles, StringComparer.OrdinalIgnoreCase);
                if (NewPrinterProfile is not null)
                    map[name] = NewPrinterProfile.Id;
                _profileStore.Save(set with { PrinterProfiles = map });
                NewPrinterName = "";
            }
            RefreshVirtualPrinters();
            VirtualPrinterStatus = r.Message;
        }
        finally { IsBusy = false; }
    }

    [RelayCommand]
    private async Task RemoveNamedVirtualPrinterAsync(InstalledPrinterItem? item)
    {
        if (item is null) return;
        IsBusy = true;
        try
        {
            var r = await VirtualPrinterInstaller.RemoveNamedAsync(item.PrinterName, _cts.Token);
            if (r.Success)
            {
                var set = _profileStore.Load();
                if (set.PrinterProfiles is not null && set.PrinterProfiles.Remove(item.PrinterName))
                    _profileStore.Save(set);
            }
            RefreshVirtualPrinters();
            VirtualPrinterStatus = r.Message;
        }
        finally { IsBusy = false; }
    }

    private string? ValidateSyslog(out int parsedPort)
    {
        parsedPort = 6514;
        if (!SyslogEnabled) return null;
        if (string.IsNullOrWhiteSpace(SyslogHost)) return Res.Get("ErrSyslogHostEmpty");
        if (!int.TryParse(SyslogPortText.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out parsedPort)
            || parsedPort is < 1 or > 65535)
            return Res.Get("ErrSyslogPortInvalid");
        return null;
    }

    [RelayCommand]
    private async Task TestSyslogAsync()
    {
        var err = ValidateSyslog(out var port);
        if (err is not null)
        {
            ErrorMessage = err;
            return;
        }
        ErrorMessage = null;
        IsBusy = true;
        SyslogTestStatus = Res.Get("SyslogTesting");
        try
        {
            var payload = $"{{\"event\":\"SYSLOG_TEST\",\"host\":\"{Environment.MachineName}\"}}";
            var msg = SyslogClient.FormatRfc5424(LogLevel.Audit, "SYSLOG_TEST", payload);
            var ok = await SyslogClient.SendAsync(SyslogHost.Trim(), port, SyslogUseTls, msg);
            SyslogTestStatus = ok ? Res.Get("SyslogTestOk") : Res.Get("SyslogTestFail");
        }
        finally { IsBusy = false; }
    }

    [RelayCommand]
    private void Reset()
    {
        var d = new SeelenSettings();
        ErrorMessage = null;
        SelectedAppTheme = AppThemeChoices[0];
        SelectedUiLanguage = UiLanguageChoices[0];
        AlwaysOnTop = d.AlwaysOnTop;
        if (CanEditLogLevel) SelectedLogLevel = LogLevelChoices.FirstOrDefault(c => c.Key == d.LogLevel.ToString()) ?? LogLevelChoices[1];
        SelectedLogMaxSizeMb = LogMaxSizeMbChoices.FirstOrDefault(c => c.Key == d.LogMaxSizeMb.ToString(CultureInfo.InvariantCulture)) ?? LogMaxSizeMbChoices[1];
        SelectedLogMaxArchives = LogMaxArchivesChoices.FirstOrDefault(c => c.Key == d.LogMaxArchives.ToString(CultureInfo.InvariantCulture)) ?? LogMaxArchivesChoices[1];
        if (CanEditSyslogEnabled) SyslogEnabled = d.SyslogEnabled;
        if (CanEditSyslogHost) SyslogHost = d.SyslogHost;
        if (CanEditSyslogPort) SyslogPortText = d.SyslogPort.ToString(CultureInfo.InvariantCulture);
        if (CanEditSyslogUseTls) SyslogUseTls = d.SyslogUseTls;
        SyslogTestStatus = "";
    }

    [RelayCommand]
    private void Apply()
    {
        ErrorMessage = ValidateSyslog(out var parsedPort);
        if (ErrorMessage is not null) return;

        var current = _store.Load();
        var savedSettings = current with
        {
            AppTheme = SelectedAppTheme?.Key ?? "System",
            UiLanguage = SelectedUiLanguage?.Key ?? "",
            AlwaysOnTop = AlwaysOnTop,
            LogLevel = Enum.TryParse<LogLevel>(SelectedLogLevel?.Key, out var ll) ? ll : current.LogLevel,
            LogMaxSizeMb = int.TryParse(SelectedLogMaxSizeMb?.Key, out var mb) ? mb : current.LogMaxSizeMb,
            LogMaxArchives = int.TryParse(SelectedLogMaxArchives?.Key, out var arch) ? arch : current.LogMaxArchives,
            SyslogEnabled = SyslogEnabled,
            SyslogHost = SyslogHost.Trim(),
            SyslogPort = SyslogEnabled ? parsedPort : current.SyslogPort,
            SyslogUseTls = SyslogUseTls,
        };
        _store.Save(savedSettings);
        AppPreferencesRuntime.RefreshOpenWindows(savedSettings);

        if (InstalledPrinters.Count > 0)
        {
            var set = _profileStore.Load();
            var map = set.PrinterProfiles is null
                ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, string>(set.PrinterProfiles, StringComparer.OrdinalIgnoreCase);
            foreach (var item in InstalledPrinters)
            {
                if (item.SelectedProfile is not null)
                    map[item.PrinterName] = item.SelectedProfile.Id;
            }
            _profileStore.Save(set with { PrinterProfiles = map });
        }

        _baseline = Capture();
        CloseRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private async Task CancelAsync()
    {
        if (IsDirty && ConfirmDiscard is not null && !await ConfirmDiscard()) return;
        _baseline = Capture();
        CloseRequested?.Invoke(this, EventArgs.Empty);
    }

    public void Dispose()
    {
        _cts.Cancel();
        _cts.Dispose();
    }
}
