using System.Collections.ObjectModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Seelen.PrintSupport.Core.Profiles;
using Seelen.PrintSupport.Core.Settings;
using Windows.System;

namespace Seelen.PrintSupport.App;

/// <summary>What the user confirmed for this one document. Language is "" for automatic.</summary>
internal sealed record DocumentDetails(
    string Title,
    string Subject,
    string Author,
    string Language,
    bool PdfA = false,
    bool CanEditPdfA = true,
    string? ProfileId = null,
    IReadOnlyList<PrintProfile>? Profiles = null,
    bool CanChangeProfile = true,
    string? RawPrintJobTitle = null,
    bool CanEditLanguage = true);

/// <summary>Asks for the document details before "Save as". Null = the user cancelled.</summary>
internal interface IDetailsPrompter
{
    ValueTask<DocumentDetails?> PromptDetailsAsync(DocumentDetails suggested, CancellationToken ct);
}

/// <summary>
/// Document details, shown after printing and before "Save as". Fields start with the print-preferences values, so the
/// usual answer is just Enter. Visual style, spacing and structure are shared with <see cref="SettingsPage"/>.
/// </summary>
internal sealed partial class DocumentDetailsPage : Page
{
    private readonly ObservableCollection<Choice> _choices = LanguageOptions.Build();
    private readonly Action<DocumentDetails?> _done;
    private readonly string _rawJobTitle;
    private bool _loading;

    public DocumentDetailsPage(DocumentDetails start, Action<DocumentDetails?> done)
    {
        _done = done;
        _rawJobTitle = start.RawPrintJobTitle ?? start.Title;
        InitializeComponent();

        _loading = true;
        TitleBox.Text = start.Title;
        SubjectBox.Text = start.Subject;
        AuthorBox.Text = start.Author;
        LanguageCombo.ItemsSource = _choices;
        var (selected, custom) = LanguageOptions.Select(_choices, start.Language);
        LanguageCombo.SelectedItem = selected;
        LanguageBox.Text = custom;
        PdfACheck.IsChecked = start.PdfA;
        PdfACheck.IsEnabled = start.CanEditPdfA;
        LanguageCombo.IsEnabled = start.CanEditLanguage;
        LanguageBox.IsEnabled = start.CanEditLanguage;
        if (start.Profiles is { Count: > 0 } profiles)
        {
            ProfileCombo.ItemsSource = profiles;
            ProfileCombo.SelectedItem = profiles.FirstOrDefault(p => p.Id == start.ProfileId) ?? profiles[0];
            ProfileCombo.IsEnabled = start.CanChangeProfile;
            ProfileCombo.Visibility = Visibility.Visible;
        }
        _loading = false;

        // Esc cancels, Enter accepts, except while the language list is open (Enter picks an item there).
        PreviewKeyDown += (_, e) =>
        {
            if (LanguageCombo.IsDropDownOpen) return;
            if (e.Key == VirtualKey.Enter && e.OriginalSource is not Button) { Accept(); e.Handled = true; }
        };
        Loaded += (_, _) => { TitleBox.Focus(FocusState.Programmatic); TitleBox.SelectAll(); };
    }

    public UIElement DragRegion => TitleBarRegion;

    private bool IsOther => (LanguageCombo.SelectedItem as Choice)?.Key == LanguageOptions.Other;

    private void OnProfileChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || ProfileCombo.SelectedItem is not PrintProfile p) return;
        var ctx = new TemplateContext(_rawJobTitle, _rawJobTitle, Environment.UserName);
        var resolvedTitle = TemplateEngine.ResolveText(p.Document.TitleTemplate, ctx);
        TitleBox.Text = DocumentMetadata.CleanTitle(resolvedTitle.Length > 0 ? resolvedTitle : _rawJobTitle);
        AuthorBox.Text = TemplateEngine.ResolveText(p.Document.AuthorTemplate, ctx);
        SubjectBox.Text = p.Document.Subject;
        if (PdfACheck.IsEnabled) PdfACheck.IsChecked = p.Pdf.PdfA;
        var (selected, custom) = LanguageOptions.Select(_choices, p.Document.Language);
        LanguageCombo.SelectedItem = selected;
        LanguageBox.Text = custom;
    }

    private void OnLanguageChanged(object sender, SelectionChangedEventArgs e)
    {
        LanguageBox.Visibility = IsOther ? Visibility.Visible : Visibility.Collapsed;
        ErrorBar.IsOpen = false;
    }

    private void OnCancel(object sender, RoutedEventArgs e) => _done(null);
    private void OnContinue(object sender, RoutedEventArgs e) => Accept();

    private void Accept()
    {
        var key = (LanguageCombo.SelectedItem as Choice)?.Key ?? "";
        var language = IsOther ? LanguageBox.Text.Trim() : key;
        if (IsOther && !DocumentMetadata.IsValidLanguage(language))
        {
            ErrorBar.Message = Res.Get("DetailsErrLanguage"); // announced by the live region; focus goes to the field to fix
            ErrorBar.IsOpen = true;
            LanguageBox.Focus(FocusState.Programmatic);
            return;
        }
        _done(new DocumentDetails(
            DocumentMetadata.Clean(TitleBox.Text, DocumentMetadata.MaxTitle),
            DocumentMetadata.Clean(SubjectBox.Text, DocumentMetadata.MaxSubject),
            DocumentMetadata.Clean(AuthorBox.Text, DocumentMetadata.MaxAuthor),
            language,
            PdfACheck.IsChecked == true,
            ProfileId: (ProfileCombo.SelectedItem as PrintProfile)?.Id));
    }
}
