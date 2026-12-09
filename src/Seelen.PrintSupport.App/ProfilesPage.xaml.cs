using System.Collections.ObjectModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Seelen.PrintSupport.Core.Profiles;
using Seelen.PrintSupport.Core.Settings;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace Seelen.PrintSupport.App;

internal sealed partial class ProfilesPage : Page
{
    private readonly IProfileStore _profileStore = new FileProfileStore();
    private readonly ISettingsStore _settingsStore = new LocalSettingsStore();
    private readonly ObservableCollection<Choice> _languageChoices = LanguageOptions.Build();
    private readonly Action _close;
    private readonly Func<nint> _getHwnd;
    private readonly ObservableCollection<PrintProfile> _profiles = [];
    private readonly List<Choice> _pdfALevels;
    private readonly List<Choice> _colorModels;
    private readonly List<Choice> _encryptionLevels;
    private EffectiveSettings _effective;
    private string _activeProfileId = PrintProfile.DefaultId;
    private PrintProfile? _current;
    private bool _loading;
    private bool _dirty;
    private bool _dialogOpen;

    public ProfilesPage(Action close, Func<nint> getHwnd)
    {
        _close = close;
        _getHwnd = getHwnd;
        InitializeComponent();

        _effective = _settingsStore.LoadEffective();
        _pdfALevels = PdfALevels.All.Select(l => new Choice(l.ToString(), PdfALevels.Label(l))).ToList();
        _colorModels =
        [
            new Choice(PdfColorModel.Rgb.ToString(), "RGB"),
            new Choice(PdfColorModel.Cmyk.ToString(), "CMYK"),
            new Choice(PdfColorModel.Gray.ToString(), Res.Get("ProfPdfColorGray")),
        ];
        _encryptionLevels =
        [
            new Choice(PdfEncryptionLevel.Aes128.ToString(), "AES-128"),
            new Choice(PdfEncryptionLevel.Aes256.ToString(), "AES-256"),
        ];
        PdfALevelCombo.ItemsSource = _pdfALevels;
        PdfColorModelCombo.ItemsSource = _colorModels;
        SecLevelCombo.ItemsSource = _encryptionLevels;
        DocLangCombo.ItemsSource = _languageChoices;

        foreach (var combo in new[] { DocTitleTokenCombo, DocAuthorTokenCombo, SaveFileTokenCombo, SaveFolderTokenCombo, AutoSaveTokenCombo })
            combo.ItemsSource = TemplateEngine.AvailableTokens;

        LoadProfiles();
        Loaded += (_, _) => ProfileCombo.Focus(FocusState.Programmatic);
    }

    public UIElement DragRegion => TitleBarRegion;

    public bool IsDirty => _dirty;

    public async Task<bool> ConfirmDiscardAsync()
    {
        if (!_dirty) return true;
        if (_dialogOpen || XamlRoot is null) return false;
        _dialogOpen = true;
        try
        {
            var dlg = new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = Res.Get("DiscardTitle"),
                Content = Res.Get("DiscardBody"),
                PrimaryButtonText = Res.Get("DiscardYes"),
                CloseButtonText = Res.Get("DiscardNo"),
                DefaultButton = ContentDialogButton.Close,
            };
            return await dlg.ShowAsync() == ContentDialogResult.Primary;
        }
        finally
        {
            _dialogOpen = false;
        }
    }

    private void LoadProfiles()
    {
        _loading = true;
        try
        {
            var set = _profileStore.Load();
            _activeProfileId = _effective.IsLocked(SettingKeys.DefaultProfileId)
                ? _effective.Values.DefaultProfileId
                : set.ActiveProfileId;

            _profiles.Clear();
            foreach (var p in set.Profiles) _profiles.Add(p);

            ProfileCombo.ItemsSource = _profiles;
            var selected = _profiles.FirstOrDefault(p => p.Id == _activeProfileId) ?? _profiles[0];
            ProfileCombo.SelectedItem = selected;
            BindProfile(selected);
            _dirty = false;
        }
        finally
        {
            _loading = false;
        }
    }

    private void BindProfile(PrintProfile raw)
    {
        _loading = true;
        try
        {
            _current = raw;
            var p = FileProfileStore.ApplyPolicies(raw, _effective);

            ManagedBanner.IsOpen = _effective.HasPolicies;
            ManagedBanner.Visibility = _effective.HasPolicies ? Visibility.Visible : Visibility.Collapsed;

            // Document & Archival
            DocApplyMetadataCheck.IsChecked = p.Document.ApplyMetadata;
            DocApplyMetadataCheck.IsEnabled = !_effective.IsLocked(SettingKeys.ApplyMetadata);
            DocTitleTemplateBox.Text = p.Document.TitleTemplate;
            DocAuthorTemplateBox.Text = p.Document.AuthorTemplate;
            DocAuthorTemplateBox.IsEnabled = !_effective.IsLocked(SettingKeys.DocAuthor);
            DocSubjectBox.Text = p.Document.Subject;
            DocSubjectBox.IsEnabled = !_effective.IsLocked(SettingKeys.DocSubject);
            DocKeywordsBox.Text = p.Document.Keywords;
            DocKeywordsBox.IsEnabled = !_effective.IsLocked(SettingKeys.DocKeywords);
            var (langSelected, customLang) = LanguageOptions.Select(_languageChoices, p.Document.Language);
            DocLangCombo.SelectedItem = langSelected;
            DocLangCustomBox.Text = customLang;
            DocLangCombo.IsEnabled = !_effective.IsLocked(SettingKeys.DocLanguage);
            DocLangCustomBox.IsEnabled = !_effective.IsLocked(SettingKeys.DocLanguage);
            DocLangCustomBox.Visibility = IsOtherLanguage ? Visibility.Visible : Visibility.Collapsed;

            var arch = p.EffectiveArchival;
            ArchivalClassificationBox.Text = arch.ClassificationCode;
            ArchivalOrgUnitBox.Text = arch.OrganizationalUnit;
            ArchivalProcessBox.Text = arch.ProcessNumber;
            ArchivalDocTypeBox.Text = arch.DocumentType;

            // Save
            SaveShowProgressCheck.IsChecked = p.Save.ShowProgress;
            SaveOpenViewerCheck.IsChecked = p.Save.OpenViewerAfterSave;
            SaveSkipDetailsCheck.IsChecked = p.Save.SkipDetailsWindow;
            SaveFileTemplateBox.Text = p.Save.FileNameTemplate;
            SaveUseDefaultFolderCheck.IsChecked = p.Save.UseDefaultFolder;
            SaveDefaultFolderBox.Text = p.Save.DefaultFolderTemplate;

            // AutoSave & OAIS
            AutoSaveEnabledCheck.IsChecked = p.AutoSave.Enabled;
            AutoSaveEnabledCheck.IsEnabled = !_effective.IsLocked(SettingKeys.SilentExport);
            AutoSaveUniqueCheck.IsChecked = p.AutoSave.UniqueFilenamesOnly;
            AutoSaveFolderBox.Text = p.AutoSave.TargetFolderTemplate;
            AutoSaveFolderBox.IsEnabled = !_effective.IsLocked(SettingKeys.WorkspaceFolder);
            AutoSaveBrowseBtn.IsEnabled = !_effective.IsLocked(SettingKeys.WorkspaceFolder);
            AutoSaveSidecarCheck.IsChecked = arch.EmitOaisSidecar;
            AutoSaveSidecarCheck.IsEnabled = !_effective.IsLocked(SettingKeys.EmitOaisSidecar);
            HotFolderEnabledCheck.IsChecked = p.AutoSave.HotFolderEnabled;
            HotFolderPathBox.Text = p.AutoSave.HotFolderPath;

            // PDF General
            PdfACheck.IsChecked = p.Pdf.PdfA;
            PdfACheck.IsEnabled = !_effective.IsLocked(SettingKeys.PdfA);
            PdfALevelCombo.SelectedItem = _pdfALevels.FirstOrDefault(c => c.Key == p.Pdf.PdfALevel.ToString()) ?? _pdfALevels[0];
            PdfALevelCombo.IsEnabled = !_effective.IsLocked(SettingKeys.PdfALevel);
            PdfColorModelCombo.SelectedItem = _colorModels.FirstOrDefault(c => c.Key == p.Pdf.ColorModel.ToString()) ?? _colorModels[0];
            PdfNormalizeA4Check.IsChecked = p.Pdf.NormalizeToA4;

            // PDF Security
            var sec = p.EffectiveSecurity;
            SecEncryptCheck.IsChecked = !p.Pdf.PdfA && sec.Encrypt;
            SecRequireOpenPwdCheck.IsChecked = sec.RequireOpenPassword;
            SecUserPasswordBox.Password = DpapiProtector.Unprotect(sec.ProtectedUserPassword) ?? "";
            SecOwnerPasswordBox.Password = DpapiProtector.Unprotect(sec.ProtectedOwnerPassword) ?? "";
            SecLevelCombo.SelectedItem = _encryptionLevels.FirstOrDefault(c => c.Key == sec.EncryptionLevel.ToString()) ?? _encryptionLevels[1];
            SecAllowCopyCheck.IsChecked = sec.AllowCopy;
            SecAllowPrintCheck.IsChecked = sec.AllowPrint;
            SecRestrictLowQualityCheck.IsChecked = sec.RestrictLowQualityPrint;
            SecAllowScreenReadersCheck.IsChecked = sec.AllowScreenReaders;
            SecAllowEditCheck.IsChecked = sec.AllowEditDocument;
            SecAllowCommentsCheck.IsChecked = sec.AllowComments;
            SecAllowFormsCheck.IsChecked = sec.AllowForms;
            SecAllowAssemblyCheck.IsChecked = sec.AllowAssembly;

            // OCR
            var ocr = p.EffectiveOcr;
            OcrEnabledCheck.IsChecked = ocr.Enabled;
            OcrEnabledCheck.IsEnabled = !_effective.IsLocked(SettingKeys.OcrEnabled);
            OcrSkipTextCheck.IsChecked = ocr.SkipPagesWithText;
            OcrAccurateAlignmentCheck.IsChecked = ocr.AccurateTextAlignment;
            OcrLangBox.Text = ocr.Language;

            bool canChangeProfile = !_effective.IsLocked(SettingKeys.DefaultProfileId)
                                    && !(_effective.IsLocked(SettingKeys.LockProfileSelection) && _effective.Values.LockProfileSelection);
            ProfileCombo.IsEnabled = canChangeProfile;
            RenameProfileBtn.IsEnabled = !raw.IsBuiltIn;
            DeleteProfileBtn.IsEnabled = !raw.IsBuiltIn && _profiles.Count > 1;
            ErrorBar.IsOpen = false;

            UpdateSaveFolderEnabled();
            UpdateAutoSaveEnabled();
            UpdateHotFolderEnabled();
            UpdateSecurityEnabled();
            UpdateOcrEnabled();
            UpdatePreviews();
        }
        finally
        {
            _loading = false;
        }
    }

    private bool IsOtherLanguage => (DocLangCombo.SelectedItem as Choice)?.Key == LanguageOptions.Other;

    private string CurrentLanguage
    {
        get
        {
            var key = (DocLangCombo.SelectedItem as Choice)?.Key ?? "";
            return key == LanguageOptions.Other ? DocLangCustomBox.Text.Trim() : key;
        }
    }

    private void CommitCurrentToCollection()
    {
        if (_current is null) return;
        var idx = _profiles.IndexOf(_current);
        if (idx < 0) return;

        var lvl = Enum.TryParse<PdfALevel>((PdfALevelCombo.SelectedItem as Choice)?.Key, out var parsed)
            ? parsed
            : PdfALevel.PdfA2b;
        var colorModel = Enum.TryParse<PdfColorModel>((PdfColorModelCombo.SelectedItem as Choice)?.Key, out var parsedColor)
            ? parsedColor
            : PdfColorModel.Rgb;
        var secLvl = Enum.TryParse<PdfEncryptionLevel>((SecLevelCombo.SelectedItem as Choice)?.Key, out var parsedSec)
            ? parsedSec
            : PdfEncryptionLevel.Aes256;
        bool pdfA = PdfACheck.IsChecked == true;

        var updated = _current with
        {
            Document = new DocumentProfileOptions(
                DocTitleTemplateBox.Text,
                DocAuthorTemplateBox.Text,
                DocSubjectBox.Text.Trim(),
                DocKeywordsBox.Text.Trim(),
                DocumentMetadata.NormalizeLanguage(CurrentLanguage),
                DocApplyMetadataCheck.IsChecked == true),
            Save = new SaveProfileOptions(
                "PDF",
                SaveShowProgressCheck.IsChecked == true,
                SaveOpenViewerCheck.IsChecked == true,
                SaveSkipDetailsCheck.IsChecked == true,
                SaveFileTemplateBox.Text,
                SaveUseDefaultFolderCheck.IsChecked == true,
                SaveDefaultFolderBox.Text),
            AutoSave = new AutoSaveProfileOptions(
                AutoSaveEnabledCheck.IsChecked == true,
                AutoSaveUniqueCheck.IsChecked == true,
                AutoSaveFolderBox.Text,
                HotFolderEnabledCheck.IsChecked == true,
                HotFolderPathBox.Text.Trim()),
            Pdf = new PdfGeneralOptions(pdfA, lvl, colorModel, PdfNormalizeA4Check.IsChecked == true),
            Security = new PdfSecurityOptions(
                Encrypt: !pdfA && SecEncryptCheck.IsChecked == true,
                EncryptionLevel: secLvl,
                RequireOpenPassword: SecRequireOpenPwdCheck.IsChecked == true,
                ProtectedUserPassword: DpapiProtector.Protect(SecUserPasswordBox.Password),
                ProtectedOwnerPassword: DpapiProtector.Protect(SecOwnerPasswordBox.Password),
                AllowCopy: SecAllowCopyCheck.IsChecked == true,
                AllowPrint: SecAllowPrintCheck.IsChecked == true,
                RestrictLowQualityPrint: SecRestrictLowQualityCheck.IsChecked == true,
                AllowScreenReaders: SecAllowScreenReadersCheck.IsChecked == true,
                AllowEditDocument: SecAllowEditCheck.IsChecked == true,
                AllowComments: SecAllowCommentsCheck.IsChecked == true,
                AllowForms: SecAllowFormsCheck.IsChecked == true,
                AllowAssembly: SecAllowAssemblyCheck.IsChecked == true),
            Ocr = new OcrProfileOptions(
                Enabled: OcrEnabledCheck.IsChecked == true,
                Language: DocumentMetadata.NormalizeLanguage(OcrLangBox.Text),
                SkipPagesWithText: OcrSkipTextCheck.IsChecked == true,
                AccurateTextAlignment: OcrAccurateAlignmentCheck.IsChecked == true),
            Archival = new ArchivalProfileOptions(
                ClassificationCode: ArchivalClassificationBox.Text.Trim(),
                OrganizationalUnit: ArchivalOrgUnitBox.Text.Trim(),
                ProcessNumber: ArchivalProcessBox.Text.Trim(),
                DocumentType: ArchivalDocTypeBox.Text.Trim(),
                EmitOaisSidecar: AutoSaveSidecarCheck.IsChecked == true),
        };
        _profiles[idx] = updated;
        _current = updated;
    }

    private void OnProfileSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || ProfileCombo.SelectedItem is not PrintProfile next) return;
        CommitCurrentToCollection();
        _activeProfileId = next.Id;
        _dirty = true;
        BindProfile(next);
    }

    private async void OnNewProfile(object sender, RoutedEventArgs e)
    {
        CommitCurrentToCollection();
        var name = await PromptNameAsync(Res.Get("ProfileNewTitle"), Res.Get("ProfileNewDefault"));
        if (string.IsNullOrWhiteSpace(name)) return;

        var baseProfile = _current ?? PrintProfile.CreateDefault();
        var created = baseProfile with
        {
            Id = "prof-" + Guid.NewGuid().ToString("N")[..8],
            Name = name.Trim(),
            IsBuiltIn = false,
        };
        _profiles.Add(created);
        _activeProfileId = created.Id;
        _dirty = true;
        ProfileCombo.SelectedItem = created;
        BindProfile(created);
    }

    private async void OnRenameProfile(object sender, RoutedEventArgs e)
    {
        if (_current is null || _current.IsBuiltIn) return;
        CommitCurrentToCollection();
        var name = await PromptNameAsync(Res.Get("ProfileRenameTitle"), _current.Name);
        if (string.IsNullOrWhiteSpace(name)) return;

        var idx = _profiles.IndexOf(_current);
        if (idx >= 0)
        {
            var renamed = _current with { Name = name.Trim() };
            _profiles[idx] = renamed;
            _current = renamed;
            _dirty = true;
            ProfileCombo.SelectedItem = renamed;
        }
    }

    private async void OnDeleteProfile(object sender, RoutedEventArgs e)
    {
        if (_current is null || _current.IsBuiltIn || _profiles.Count <= 1 || _dialogOpen) return;
        _dialogOpen = true;
        bool confirmed;
        try
        {
            var dlg = new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = Res.Get("ProfileDeleteTitle"),
                Content = string.Format(Res.Get("ProfileDeleteBody"), _current.Name),
                PrimaryButtonText = Res.Get("ProfileDeleteConfirm"),
                CloseButtonText = Res.Get("CancelButton.Content"),
                DefaultButton = ContentDialogButton.Close,
            };
            confirmed = await dlg.ShowAsync() == ContentDialogResult.Primary;
        }
        finally
        {
            _dialogOpen = false;
        }
        if (!confirmed) return;

        var toRemove = _current;
        _current = null;
        _profiles.Remove(toRemove);
        var next = _profiles[0];
        _activeProfileId = next.Id;
        _dirty = true;
        ProfileCombo.SelectedItem = next;
        BindProfile(next);
    }

    private async Task<string?> PromptNameAsync(string title, string initial)
    {
        var box = new TextBox { Text = initial, MaxLength = 64 };
        box.SelectAll();
        var dlg = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = title,
            Content = box,
            PrimaryButtonText = Res.Get("ApplyButton.Content"),
            CloseButtonText = Res.Get("CancelButton.Content"),
            DefaultButton = ContentDialogButton.Primary,
        };
        var res = await dlg.ShowAsync();
        return res == ContentDialogResult.Primary ? box.Text : null;
    }

    private void OnNavSelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (args.SelectedItemContainer is not NavigationViewItem item) return;
        SelectSection(item.Tag as string);
    }

    private void SelectSection(string? tag)
    {
        PanelDocument.Visibility = tag == "document" ? Visibility.Visible : Visibility.Collapsed;
        PanelSave.Visibility = tag == "save" ? Visibility.Visible : Visibility.Collapsed;
        PanelAutoSave.Visibility = tag == "autosave" ? Visibility.Visible : Visibility.Collapsed;
        PanelPdf.Visibility = tag == "pdf" ? Visibility.Visible : Visibility.Collapsed;
        PanelOcr.Visibility = tag == "ocr" ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnFieldModified(object sender, RoutedEventArgs e)
    {
        if (!_loading) { _dirty = true; ErrorBar.IsOpen = false; }
    }

    private void OnFieldTextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_loading) { _dirty = true; ErrorBar.IsOpen = false; }
    }

    private void OnFieldSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_loading) { _dirty = true; ErrorBar.IsOpen = false; }
    }

    private void OnPasswordChanged(object sender, RoutedEventArgs e)
    {
        if (!_loading) { _dirty = true; ErrorBar.IsOpen = false; }
    }

    private void OnLanguageChanged(object sender, SelectionChangedEventArgs e)
    {
        DocLangCustomBox.Visibility = IsOtherLanguage ? Visibility.Visible : Visibility.Collapsed;
        if (!_loading) { _dirty = true; ErrorBar.IsOpen = false; }
    }

    private void OnPdfAChanged(object sender, RoutedEventArgs e)
    {
        if (!_loading) { _dirty = true; ErrorBar.IsOpen = false; }
        if (PdfACheck.IsChecked == true) SecEncryptCheck.IsChecked = false;
        UpdateSecurityEnabled();
    }

    private void OnSecurityToggle(object sender, RoutedEventArgs e)
    {
        if (!_loading) { _dirty = true; ErrorBar.IsOpen = false; }
        UpdateSecurityEnabled();
    }

    private void OnOcrToggle(object sender, RoutedEventArgs e)
    {
        if (!_loading) { _dirty = true; ErrorBar.IsOpen = false; }
        UpdateOcrEnabled();
    }

    private void OnSaveFolderToggle(object sender, RoutedEventArgs e)
    {
        UpdateSaveFolderEnabled();
        if (!_loading) { _dirty = true; ErrorBar.IsOpen = false; }
    }

    private void OnAutoSaveToggle(object sender, RoutedEventArgs e)
    {
        UpdateAutoSaveEnabled();
        if (!_loading) { _dirty = true; ErrorBar.IsOpen = false; }
    }

    private void OnHotFolderToggle(object sender, RoutedEventArgs e)
    {
        UpdateHotFolderEnabled();
        if (!_loading) { _dirty = true; ErrorBar.IsOpen = false; }
    }

    private void UpdateSaveFolderEnabled()
    {
        bool on = SaveUseDefaultFolderCheck.IsChecked == true;
        SaveDefaultFolderBox.IsEnabled = on;
        SaveBrowseFolderBtn.IsEnabled = on;
        SaveFolderTokenCombo.IsEnabled = on;
    }

    private void UpdateAutoSaveEnabled()
    {
        bool on = AutoSaveEnabledCheck.IsChecked == true;
        AutoSaveUniqueCheck.IsEnabled = on;
        bool folderUnlocked = !_effective.IsLocked(SettingKeys.WorkspaceFolder);
        AutoSaveFolderBox.IsEnabled = on && folderUnlocked;
        AutoSaveBrowseBtn.IsEnabled = on && folderUnlocked;
        AutoSaveTokenCombo.IsEnabled = on && folderUnlocked;
    }

    private void UpdateHotFolderEnabled()
    {
        bool on = HotFolderEnabledCheck.IsChecked == true;
        HotFolderPathBox.IsEnabled = on;
        HotFolderBrowseBtn.IsEnabled = on;
    }

    private void UpdateSecurityEnabled()
    {
        bool pdfA = PdfACheck.IsChecked == true;
        PdfASecurityConflictBar.IsOpen = pdfA;
        PdfASecurityConflictBar.Visibility = pdfA ? Visibility.Visible : Visibility.Collapsed;
        SecEncryptCheck.IsEnabled = !pdfA;

        bool enc = !pdfA && SecEncryptCheck.IsChecked == true;
        SecRequireOpenPwdCheck.IsEnabled = enc;
        SecUserPasswordBox.IsEnabled = enc && SecRequireOpenPwdCheck.IsChecked == true;
        SecOwnerPasswordBox.IsEnabled = enc;
        SecLevelCombo.IsEnabled = enc;
        SecAllowCopyCheck.IsEnabled = enc;
        SecAllowPrintCheck.IsEnabled = enc;
        SecRestrictLowQualityCheck.IsEnabled = enc;
        SecAllowScreenReadersCheck.IsEnabled = enc;
        SecAllowEditCheck.IsEnabled = enc;
        SecAllowCommentsCheck.IsEnabled = enc;
        SecAllowFormsCheck.IsEnabled = enc;
        SecAllowAssemblyCheck.IsEnabled = enc;
    }

    private void UpdateOcrEnabled()
    {
        bool on = OcrEnabledCheck.IsChecked == true;
        OcrSkipTextCheck.IsEnabled = on;
        OcrAccurateAlignmentCheck.IsEnabled = on;
        OcrLangBox.IsEnabled = on;
    }

    private void OnTemplateChanged(object sender, TextChangedEventArgs e)
    {
        if (_loading) return;
        _dirty = true;
        ErrorBar.IsOpen = false;
        UpdatePreviews();
    }

    private void UpdatePreviews()
    {
        var sampleTitle = Res.Get("SamplePrintJobTitle");
        var ctx = new TemplateContext(sampleTitle, sampleTitle, Environment.UserName);
        DocTitlePreviewBox.Text = TemplateEngine.ResolveText(DocTitleTemplateBox.Text, ctx);
        DocAuthorPreviewBox.Text = TemplateEngine.ResolveText(DocAuthorTemplateBox.Text, ctx);
        var resolvedTitle = DocTitlePreviewBox.Text;
        var fileCtx = ctx with { Title = string.IsNullOrWhiteSpace(resolvedTitle) ? sampleTitle : resolvedTitle };
        SaveFilePreviewBox.Text = TemplateEngine.ResolveFileName(SaveFileTemplateBox.Text, fileCtx) + ".pdf";
        SaveFolderPreviewBox.Text = TemplateEngine.ResolveFolder(SaveDefaultFolderBox.Text, fileCtx) ?? "";
        AutoSavePreviewBox.Text = TemplateEngine.ResolveFolder(AutoSaveFolderBox.Text, fileCtx) ?? "";
    }

    private void OnInsertTitleToken(object sender, SelectionChangedEventArgs e) => InsertToken(DocTitleTokenCombo, DocTitleTemplateBox);
    private void OnInsertAuthorToken(object sender, SelectionChangedEventArgs e) => InsertToken(DocAuthorTokenCombo, DocAuthorTemplateBox);
    private void OnInsertSaveFileToken(object sender, SelectionChangedEventArgs e) => InsertToken(SaveFileTokenCombo, SaveFileTemplateBox);
    private void OnInsertSaveFolderToken(object sender, SelectionChangedEventArgs e) => InsertToken(SaveFolderTokenCombo, SaveDefaultFolderBox);
    private void OnInsertAutoSaveToken(object sender, SelectionChangedEventArgs e) => InsertToken(AutoSaveTokenCombo, AutoSaveFolderBox);

    private static void InsertToken(ComboBox combo, TextBox target)
    {
        if (combo.SelectedItem is not string token) return;
        target.Text += token;
        combo.SelectedIndex = -1;
    }

    private async void OnBrowseSaveFolder(object sender, RoutedEventArgs e)
    {
        var path = await PickFolderAsync();
        if (path is not null) SaveDefaultFolderBox.Text = path;
    }

    private async void OnBrowseAutoSaveFolder(object sender, RoutedEventArgs e)
    {
        var path = await PickFolderAsync();
        if (path is not null) AutoSaveFolderBox.Text = path;
    }

    private async void OnBrowseHotFolder(object sender, RoutedEventArgs e)
    {
        var path = await PickFolderAsync();
        if (path is not null) HotFolderPathBox.Text = path;
    }

    private async Task<string?> PickFolderAsync()
    {
        var picker = new FolderPicker { SuggestedStartLocation = PickerLocationId.DocumentsLibrary };
        picker.FileTypeFilter.Add("*");
        InitializeWithWindow.Initialize(picker, _getHwnd());
        var folder = await picker.PickSingleFolderAsync();
        return folder?.Path;
    }

    private bool Validate()
    {
        if (DocApplyMetadataCheck.IsChecked == true && IsOtherLanguage && !DocumentMetadata.IsValidLanguage(DocLangCustomBox.Text.Trim()))
        {
            ErrorBar.Message = Res.Get("DetailsErrLanguage");
            ErrorBar.IsOpen = true;
            SelectSection("document");
            DocLangCustomBox.Focus(FocusState.Programmatic);
            return false;
        }

        if (AutoSaveEnabledCheck.IsChecked == true)
        {
            var folderText = AutoSaveFolderBox.Text;
            if (string.IsNullOrWhiteSpace(folderText))
            {
                ErrorBar.Message = Res.Get("ProfErrAutoSaveFolder");
                ErrorBar.IsOpen = true;
                SelectSection("autosave");
                AutoSaveFolderBox.Focus(FocusState.Programmatic);
                return false;
            }
            if (TemplateEngine.ResolveFolder(folderText, new TemplateContext("Sample")) is null)
            {
                ErrorBar.Message = Res.Get("ProfErrInvalidFolder");
                ErrorBar.IsOpen = true;
                SelectSection("autosave");
                AutoSaveFolderBox.Focus(FocusState.Programmatic);
                return false;
            }
        }

        if (HotFolderEnabledCheck.IsChecked == true)
        {
            var hotText = HotFolderPathBox.Text;
            if (string.IsNullOrWhiteSpace(hotText) || TemplateEngine.ResolveFolder(hotText, new TemplateContext("Sample")) is null)
            {
                ErrorBar.Message = Res.Get("ProfErrHotFolderInvalid");
                ErrorBar.IsOpen = true;
                SelectSection("autosave");
                HotFolderPathBox.Focus(FocusState.Programmatic);
                return false;
            }
            var outTemplate = string.IsNullOrWhiteSpace(AutoSaveFolderBox.Text)
                ? Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)
                : AutoSaveFolderBox.Text;
            if (TemplateEngine.IsHotFolderOutputConflict(hotText, outTemplate))
            {
                ErrorBar.Message = Res.Get("ProfErrHotFolderLoop");
                ErrorBar.IsOpen = true;
                SelectSection("autosave");
                HotFolderPathBox.Focus(FocusState.Programmatic);
                return false;
            }
        }

        return true;
    }

    private void OnSaveAndClose(object sender, RoutedEventArgs e)
    {
        if (!Validate()) return;
        CommitCurrentToCollection();
        _profileStore.Save(new PrintProfileSet(_activeProfileId, _profiles.ToList()));
        _dirty = false;
        _close();
    }

    private async void OnCancel(object sender, RoutedEventArgs e)
    {
        if (await ConfirmDiscardAsync())
        {
            _dirty = false;
            _close();
        }
    }
}
