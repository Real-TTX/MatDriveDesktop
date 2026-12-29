using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using MatDesktop;
using MatDriveDesktop.Controls;
using MatDriveDesktop.Core.Business;
using MatDriveDesktop.Core.Infrastructure;
using MatDriveDesktop.Core.Models;

namespace MatDriveDesktop.Setup;

/// <summary>The steps of the setup, in their order (each only where it applies).</summary>
public enum SyncSetupStep
{
    /// <summary>"So erscheint MatDrive auf diesem Computer": in Explorer / Finder, a plain folder, or only in the app.</summary>
    Integration,

    /// <summary>Where the MatDrive folder lives.</summary>
    Folder,

    /// <summary>Everything, or only the folders ticked in the tree.</summary>
    Selection,

    /// <summary>Windows: "Dateien bei Bedarf" or "Alle Dateien herunterladen".</summary>
    Files,

    /// <summary>macOS with the File Provider: Finder decides (instead of the three above).</summary>
    Finder,

    /// <summary>What happens, how much is downloaded and whether it fits; "Synchronisierung starten".</summary>
    Summary,
}

/// <summary>
/// "Einrichtung": the first-start setup after the sign-in (and after signing in to another account), before anything is synced – in the look of MatDesktop's setup
/// window (header with logo and word mark, one step at a time, the footer with the version and the buttons: the primary action first, then Zurück, then Später).
/// So erscheint MatDrive (Im Explorer / Finder, Normaler Ordner, Nur in der App: IntegrationService.Options – the steps below follow the choice) →
/// Ordner (default ~/MatDrive, "Ändern …"; a folder that is not empty is merged, system folders, a drive, another cloud's folder are refused: FolderRules) →
/// Was synchronisieren (Alles / Nur ausgewählte Ordner with the <see cref="FolderTree"/> and its switch "Neue Ordner automatisch synchronisieren") → Windows: Dateien bei Bedarf / Alle Dateien herunterladen → Zusammenfassung
/// (folder, selection, what is downloaded against the free space) → "Synchronisierung starten" (<see cref="SetupService.Complete"/>, then the sync starts). With the
/// macOS File Provider only an explanation and the summary, "Nur in der App" only the summary. Closing it ("Später") leaves the account signed in and the setup open (SyncState.SetupRequired).
/// </summary>
public sealed class SyncSetupWindow : MatWindow
{
    private readonly List<SyncSetupStep> _steps = [];
    private readonly Dictionary<SyncSetupStep, Control> _pages = [];
    private readonly Panel _body = new();
    private readonly TextBlock _stepText = new();
    private readonly InfoBar _policyNote = new() { Margin = new Thickness(0, 0, 0, 14) };
    private readonly CancellationTokenSource _cancel = new();
    private readonly bool _locked = AccessPolicy.IsConfigurationLocked;
    private SetupPlan _plan = SetupService.DefaultPlan();
    private FolderCheck? _folderCheck;
    private FolderSizes? _sizes;
    private bool _sizesFailed;
    private bool _treeLoaded;
    private int _index;
    private bool _starting;

    // So erscheint MatDrive
    private readonly Dictionary<IntegrationMode, RadioButton> _integrationChoices = [];

    // Ordner
    private readonly TextBox _folderBox = new() { IsReadOnly = true };
    private readonly MatFormField _folderField;
    private readonly InfoBar _mergeNote = new() { Margin = new Thickness(0, 10, 0, 0) };
    private readonly InfoBar _onDemandNote = new() { Margin = new Thickness(0, 10, 0, 0) };

    // Was synchronisieren
    private readonly RadioButton _everything;
    private readonly RadioButton _some;
    private readonly FolderTree _tree = new() { Margin = new Thickness(28, 6, 0, 0) };
    private readonly InfoBar _selectionError = new() { Margin = new Thickness(0, 10, 0, 0) };

    // Dateien
    private readonly RadioButton _onDemand;
    private readonly RadioButton _allLocal;
    private readonly InfoBar _filesNote = new() { Margin = new Thickness(0, 10, 0, 0) };

    // Zusammenfassung
    private readonly TextBlock _summaryIntegration = SummaryValue();
    private readonly TextBlock _summaryFolder = SummaryValue();
    private readonly TextBlock _summarySelection = SummaryValue();
    private readonly TextBlock _summaryFiles = SummaryValue();
    private readonly TextBlock _summarySpace = SummaryValue();
    private readonly InfoBar _spaceNote = new() { Margin = new Thickness(0, 12, 0, 0) };
    private readonly InfoBar _startError = new() { Margin = new Thickness(0, 12, 0, 0) };

    /// <param name="integration">A choice to start with (Einstellungen › Einbindung: from "Nur in der App" back to a folder); null = the one of the settings.</param>
    public SyncSetupWindow(IntegrationMode? integration = null)
    {
        Title = T("MatDrive – Einrichtung", "MatDrive – Setup");
        Width = 680;
        Height = 680;
        MinWidth = 600;
        MinHeight = 560;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        if (integration is { } preset)
        {
            _plan = _plan with { Integration = preset };
        }

        // So erscheint MatDrive
        foreach (var option in IntegrationService.Options())
        {
            var radio = Choice("integration", option.Title, option.Description, option.Mode == _plan.Integration);
            radio.IsEnabled = !_locked;
            radio.IsVisible = option.IsOffered || option.Mode == _plan.Integration;
            radio.IsCheckedChanged += (_, _) =>
            {
                if (radio.IsChecked == true)
                {
                    _plan = _plan with { Integration = option.Mode };
                    RebuildSteps();
                }
            };
            _integrationChoices[option.Mode] = radio;
        }

        RebuildSteps();

        // Ordner
        var change = PageLayout.Button("folder-open", T("Ändern …", "Change …"));
        change.Click += async (_, _) => await PickFolderAsync();
        change.IsEnabled = !_locked;
        var folderRow = new DockPanel();
        DockPanel.SetDock(change, Dock.Right);
        change.Margin = new Thickness(8, 0, 0, 0);
        folderRow.Children.Add(change);
        folderRow.Children.Add(_folderBox);
        _folderField = FormFields.Field(T("MatDrive-Ordner", "MatDrive folder"), folderRow, nameof(AccountSettings.Folder),
            T("Ein eigener Ordner – kein Laufwerk, kein Ordner des Systems und keiner, den schon ein anderes Cloud-Programm abgleicht.",
                "A folder of its own – not a drive, not a folder of the system and not one that another cloud program already syncs."));
        AutomationProperties.SetName(_folderBox, T("MatDrive-Ordner", "MatDrive folder"));

        // Was synchronisieren
        _everything = Choice("selection", T("Alles in MatDrive", "Everything in MatDrive"),
            T("Jeder Ordner deines Drives liegt auf diesem Computer – auch Ordner, die später dazukommen.", "Every folder of your drive is on this computer – also folders added later."), true);
        _some = Choice("selection", T("Nur ausgewählte Ordner", "Only selected folders"),
            T("Nur die Ordner mit Haken liegen hier, der Rest bleibt auf dem Server (im Browser weiter da).",
                "Only the ticked folders are here, the rest stays on the server (still there in the browser)."), false);
        _everything.IsCheckedChanged += (_, _) => ApplySelectionChoice();
        _some.IsCheckedChanged += (_, _) => ApplySelectionChoice();
        _tree.SelectionChanged += (_, _) => _selectionError.Hide();

        // Dateien
        _onDemand = Choice("files", T("Dateien bei Bedarf", "Files on demand"), LocalModeText.OnDemandDescription, _plan.FilesOnDemand);
        _allLocal = Choice("files", T("Alle Dateien herunterladen", "Download all files"), LocalModeText.AllLocalDescription, !_plan.FilesOnDemand);

        foreach (var step in Enum.GetValues<SyncSetupStep>())
        {
            var page = Page(step);
            page.IsVisible = false;
            _pages[step] = page;
            _body.Children.Add(page);
        }

        if (_locked)
        {
            _policyNote.Show(T("Von deiner Organisation festgelegt: Ordner und Auswahl lassen sich hier nicht ändern (Richtlinie LockConfiguration).",
                "Set by your organization: the folder and the selection cannot be changed here (policy LockConfiguration)."), InfoSeverity.Warning);
        }
        else
        {
            _policyNote.Hide();
        }

        var header = MatDialogChrome.Header(Ui.Logo, AppInfo.ProductName, T("Einrichtung", "Setup"), _stepText, WordMark());
        PrimaryButton = new Button { IsDefault = true }.Themed("MatButton.Primary");
        BackButton = new Button { Content = T("Zurück", "Back") };
        LaterButton = new Button { Content = T("Später", "Later"), IsCancel = true };
        ToolTip.SetTip(LaterButton, T("MatDrive bleibt angemeldet; die Einrichtung geht über die Übersicht oder das Symbol im Infobereich weiter.",
            "MatDrive stays signed in; the setup continues from Overview or the icon in the notification area."));
        PrimaryButton.Click += async (_, _) => await NextAsync();
        BackButton.Click += (_, _) => Show(_index - 1);
        LaterButton.Click += (_, _) => Close();
        var footer = MatDialogChrome.Footer(MatDialogChrome.VersionText(AppInfo.Version, AppInfo.Channel), PrimaryButton, BackButton, LaterButton);
        Content = MatDialogChrome.Compose(header, new Border { Padding = new Thickness(28, 22, 28, 20), Child = new StackPanel { Children = { _policyNote, _body } } }, footer);

        SetFolder(_plan.Folder);
        _ = LoadSizesAsync();
        Show(0);
    }

    /// <summary>Raised when the window closed: <see cref="Completed"/> says whether the sync was started.</summary>
    public event EventHandler? Finished;

    public Button PrimaryButton { get; }

    public Button BackButton { get; }

    public Button LaterButton { get; }

    public IReadOnlyList<SyncSetupStep> Steps => [.. _steps];

    public SyncSetupStep CurrentStep => _steps[_index];

    /// <summary>"Schritt 2 von 4".</summary>
    public string StepText => _stepText.Text ?? "";

    /// <summary>The plan as chosen so far.</summary>
    public SetupPlan Plan => _plan;

    /// <summary>The setup is done and the sync was started.</summary>
    public bool Completed { get; private set; }

    public FolderTree Tree => _tree;

    public MatFormField FolderField => _folderField;

    /// <summary>The choice of "So erscheint MatDrive" for a mode.</summary>
    public RadioButton IntegrationChoice(IntegrationMode mode) => _integrationChoices[mode];

    public string SummaryIntegration => _summaryIntegration.Text ?? "";

    public RadioButton EverythingChoice => _everything;

    public RadioButton SomeChoice => _some;

    public RadioButton OnDemandChoice => _onDemand;

    public RadioButton AllLocalChoice => _allLocal;

    public InfoBar MergeNote => _mergeNote;

    public InfoBar OnDemandNote => _onDemandNote;

    public InfoBar SpaceNote => _spaceNote;

    public InfoBar StartError => _startError;

    public string SummaryFolder => _summaryFolder.Text ?? "";

    public string SummarySelection => _summarySelection.Text ?? "";

    public string SummaryFiles => _summaryFiles.Text ?? "";

    public string SummarySpace => _summarySpace.Text ?? "";

    /// <summary>The sizes are known (or failed to be counted) – tests wait for it.</summary>
    public bool SizesSettled => _sizes is not null || _sizesFailed;

    /// <summary>The folder chosen ("Ändern …" or a test): checked at once, the notes and the error at the field follow.</summary>
    public bool SetFolder(string folder)
    {
        _folderBox.Text = folder;
        try
        {
            _folderCheck = FolderRules.Check(folder, _plan.FilesOnDemand);
            _plan = _plan with { Folder = _folderCheck.FullPath };
            _folderBox.Text = _folderCheck.FullPath;
            _folderField.Error = null;
            ShowNote(_mergeNote, _folderCheck.MergeNote, InfoSeverity.Info);
            ShowNote(_onDemandNote, SetupService.OffersFilesOnDemandFor(_plan.Integration) ? _folderCheck.OnDemandNote : null, InfoSeverity.Warning);
            return true;
        }
        catch (BusinessException exception)
        {
            _folderCheck = null;
            _folderField.Error = exception.Message;
            _mergeNote.Hide();
            _onDemandNote.Hide();
            return false;
        }
    }

    /// <summary>Goes to a step (the snapshots and tests): the steps before it are taken as they are.</summary>
    public void GoTo(SyncSetupStep step)
    {
        var index = _steps.IndexOf(step);
        if (index < 0)
        {
            throw new InvalidOperationException($"{step} is not a step of this setup.");
        }

        for (var i = _index; i < index; i++)
        {
            if (!Leave(_steps[i]))
            {
                return;
            }
        }

        Show(index);
    }

    /// <summary>The primary button: the next step, or on the summary "Synchronisierung starten".</summary>
    public async Task NextAsync()
    {
        if (CurrentStep == SyncSetupStep.Summary)
        {
            await StartAsync();
            return;
        }

        if (Leave(CurrentStep))
        {
            Show(_index + 1);
        }
    }

    /// <summary>Saves the plan (<see cref="SetupService.Complete"/>), starts the sync and closes the window; an error stays on the summary.</summary>
    public async Task StartAsync()
    {
        if (_starting)
        {
            return;
        }

        _starting = true;
        PrimaryButton.IsEnabled = BackButton.IsEnabled = false;
        _startError.Hide();
        try
        {
            SetupService.Complete(_plan);
            Completed = true;
            await SyncService.RestartAsync();
            Close();
        }
        catch (BusinessException exception)
        {
            _startError.Show(exception.Message, InfoSeverity.Error);
        }
        finally
        {
            _starting = false;
            PrimaryButton.IsEnabled = BackButton.IsEnabled = true;
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        _cancel.Cancel();
        _tree.Clear();
        base.OnClosed(e);
        if (!Completed)
        {
            Log.Info("Setup closed before it was done: the sync waits");
        }

        Finished?.Invoke(this, EventArgs.Empty);
    }

    // ---- the steps ----

    /// <summary>
    /// The steps of the choice made: "So erscheint MatDrive" always; a folder and the selection unless "Nur in der App" or the File Provider; Windows' files on demand
    /// only "Im Explorer"; the File Provider's explanation; the summary.
    /// </summary>
    private void RebuildSteps()
    {
        var current = _steps.Count > 0 ? CurrentStep : SyncSetupStep.Integration;
        _steps.Clear();
        _steps.Add(SyncSetupStep.Integration);
        if (SetupService.UsesFileProviderFor(_plan.Integration))
        {
            _steps.Add(SyncSetupStep.Finder);
        }
        else if (_plan.Integration != IntegrationMode.AppOnly)
        {
            _steps.AddRange([SyncSetupStep.Folder, SyncSetupStep.Selection]);
            if (SetupService.OffersFilesOnDemandFor(_plan.Integration))
            {
                _steps.Add(SyncSetupStep.Files);
            }
        }

        _steps.Add(SyncSetupStep.Summary);
        _index = Math.Max(0, _steps.IndexOf(current));
        if (_pages.Count > 0)
        {
            _stepText.Text = F("Schritt {0} von {1}", "Step {0} of {1}", _index + 1, _steps.Count);
        }
    }

    /// <summary>Takes what a step chose into the plan; false (with the error shown) when it cannot be left forward.</summary>
    private bool Leave(SyncSetupStep step)
    {
        switch (step)
        {
            case SyncSetupStep.Integration:
                RebuildSteps();
                return true;
            case SyncSetupStep.Folder:
                return _locked || SetFolder(_folderBox.Text ?? "");
            case SyncSetupStep.Selection:
                if (_some.IsChecked != true)
                {
                    _plan = _plan with { Selection = SyncSelection.Everything };
                    return true;
                }

                if (_tree.HasError && _tree.StatusText is { } problem)
                {
                    _selectionError.Show(F("Ohne die Ordner des Servers lässt sich nichts auswählen: {0}", "Without the server’s folders nothing can be selected: {0}", problem), InfoSeverity.Error);
                    return false;
                }

                if (!_tree.ModeChanging.IsCompleted)
                {
                    return false; // the switch is still loading the folders it needs
                }

                _plan = _plan with { Selection = _tree.Value };
                return true;
            case SyncSetupStep.Files:
                _plan = _plan with { FilesOnDemand = _onDemand.IsChecked == true };
                return true;
            default:
                return true;
        }
    }

    private void Show(int index)
    {
        _index = Math.Clamp(index, 0, _steps.Count - 1);
        var step = CurrentStep;
        foreach (var (kind, page) in _pages)
        {
            page.IsVisible = kind == step;
        }

        _stepText.Text = F("Schritt {0} von {1}", "Step {0} of {1}", _index + 1, _steps.Count);
        PrimaryButton.Content = step != SyncSetupStep.Summary
            ? T("Weiter", "Next")
            : _plan.Integration == IntegrationMode.AppOnly ? T("MatDrive starten", "Start MatDrive") : T("Synchronisierung starten", "Start syncing");
        BackButton.IsVisible = _index > 0;
        switch (step)
        {
            case SyncSetupStep.Selection:
                EnsureTree();
                break;
            case SyncSetupStep.Files:
                ShowFilesStep();
                break;
            case SyncSetupStep.Summary:
                ShowSummary();
                break;
        }
    }

    private void EnsureTree()
    {
        if (_treeLoaded)
        {
            return;
        }

        _treeLoaded = true;
        _tree.IsLocked = _locked;
        if (!_plan.Selection.IsEverything)
        {
            _some.IsChecked = true;
        }

        if (SyncService.FolderSource() is { } source)
        {
            _ = _tree.LoadAsync(source, _plan.Selection);
        }
        else
        {
            _tree.Clear(T("Ohne Anmeldung lassen sich die Ordner des Servers nicht laden.", "Without a sign-in the server’s folders cannot be loaded."));
        }

        _tree.Sizes = _sizes;
        ApplySelectionChoice();
    }

    private void ApplySelectionChoice()
    {
        _tree.IsEnabled = _some.IsChecked == true && !_locked;
        _tree.NewFoldersRow.IsVisible = _some.IsChecked == true; // "Alles" brings new folders anyway
        _tree.Opacity = _some.IsChecked == true ? 1 : 0.55;
        _selectionError.Hide();
    }

    private void ShowFilesStep()
    {
        var note = _folderCheck?.OnDemandNote;
        if (note is not null)
        {
            _filesNote.Show(note, InfoSeverity.Warning);
            _allLocal.IsChecked = true;
        }
        else
        {
            _filesNote.Hide();
        }

        _onDemand.IsEnabled = note is null && !_locked;
        _allLocal.IsEnabled = !_locked;
    }

    private void ShowSummary()
    {
        _startError.Hide();
        var mode = SetupService.ModeOf(_plan, _folderCheck);
        _summaryIntegration.Text = IntegrationService.NameOf(_plan.Integration);
        if (mode == DownloadMode.None)
        {
            _summaryFolder.Text = T("Kein Ordner – du öffnest Dateien in MatDrive", "No folder – you open files in MatDrive");
            _summarySelection.Text = T("Nichts wird abgeglichen", "Nothing is synced");
        }
        else if (mode == DownloadMode.Finder)
        {
            _summaryFolder.Text = F("Im Finder unter „Orte“ ({0})", "In Finder under “Locations” ({0})", FileProviderMode.PredictedFolder(AccountService.Current.UserName));
            _summarySelection.Text = T("Alles in MatDrive – im Finder entscheidest du, was auf diesem Mac liegt", "Everything in MatDrive – in Finder you decide what is on this Mac");
        }
        else
        {
            _summaryFolder.Text = _folderCheck is { IsEmpty: false } check
                ? F("{0}\n(nicht leer: der Inhalt wird zusammengeführt, {1})", "{0}\n(not empty: the contents are merged, {1})",
                    _plan.Folder, Texts.Count(check.EntryCount, "Element", "Elemente", "item", "items"))
                : _plan.Folder;
            _summarySelection.Text = SelectionText();
        }

        _summaryFiles.Text = mode switch
        {
            DownloadMode.None => F("Eine Datei kommt beim Öffnen in den Zwischenspeicher (höchstens {0}); was du speicherst, geht gleich hoch",
                "A file goes into the cache when you open it (at most {0}); what you save is uploaded at once", Ui.FormatSize(SettingsService.Get().AppCacheLimitMegabytes * (1L << 20))),
            DownloadMode.Placeholders => T("Dateien bei Bedarf – nur Platzhalter, eine Datei kommt beim Öffnen", "Files on demand – only placeholders, a file comes when you open it"),
            DownloadMode.Finder => T("Der Finder lädt eine Datei, wenn du sie öffnest", "Finder downloads a file when you open it"),
            _ when _plan.Integration == IntegrationMode.Integrated && OperatingSystem.IsWindows() && _folderCheck?.OnDemandNote is null => T("Alle Dateien herunterladen", "Download all files"),
            _ => T("Jede Datei liegt im Ordner", "Every file is in the folder"),
        };

        var free = mode is DownloadMode.Finder or DownloadMode.None ? null : FolderRules.FreeBytes(_plan.Folder);
        var estimate = SetupService.Estimate(_plan, _sizes, mode, free);
        var drive = FolderRules.DriveName(_plan.Folder);
        var freeText = estimate.FreeBytes is { } bytes ? F("{0} frei auf {1}", "{0} free on {1}", Ui.FormatSize(bytes), drive) : null;
        _summarySpace.Text = (estimate.Mode, estimate.SelectedBytes) switch
        {
            (DownloadMode.None, { } total) => F("Dein Drive: {0} – heruntergeladen wird nur, was du öffnest", "Your drive: {0} – only what you open is downloaded", Ui.FormatSize(total)),
            (DownloadMode.None, null) => T("Heruntergeladen wird nur, was du öffnest", "Only what you open is downloaded"),
            (DownloadMode.Finder, { } selected) => F("Dein Drive: {0} – heruntergeladen wird nur, was du öffnest", "Your drive: {0} – only what you open is downloaded", Ui.FormatSize(selected)),
            (DownloadMode.Finder, null) => T("Heruntergeladen wird nur, was du öffnest", "Only what you open is downloaded"),
            (DownloadMode.Placeholders, { } selected) => Join(F("Ausgewählt: {0}, heruntergeladen wird nur, was du öffnest", "Selected: {0}, only what you open is downloaded", Ui.FormatSize(selected)), freeText),
            (DownloadMode.Placeholders, null) => Join(T("Heruntergeladen wird nur, was du öffnest", "Only what you open is downloaded"), freeText),
            (_, { } selected) => Join(F("Herunterzuladen: {0}", "To download: {0}", Ui.FormatSize(selected)), freeText),
            _ => Join(_sizesFailed
                ? T("Wie viel heruntergeladen wird, ist nicht bekannt", "How much is downloaded is not known")
                : T("Wie viel heruntergeladen wird, wird berechnet …", "Working out how much is downloaded …"), freeText),
        };

        if (!estimate.Fits)
        {
            _spaceNote.Show(F("Das passt nicht: {0} sollen heruntergeladen werden, auf {1} sind nur {2} frei. ", "That does not fit: {0} are to be downloaded, only {2} are free on {1}. ",
                                Ui.FormatSize(estimate.DownloadBytes ?? 0), drive, Ui.FormatSize(estimate.FreeBytes ?? 0)) +
                            (SetupService.OffersFilesOnDemandFor(_plan.Integration) && _folderCheck?.OnDemandNote is null
                                ? T("Wähle weniger Ordner oder „Dateien bei Bedarf“.", "Choose fewer folders or “Files on demand”.")
                                : T("Wähle weniger Ordner, einen Ordner auf einem anderen Laufwerk oder „Nur in der App“.",
                                    "Choose fewer folders, a folder on another drive or “Only in the app”.")), InfoSeverity.Warning);
        }
        else
        {
            _spaceNote.Hide();
        }
    }

    private string SelectionText()
    {
        var selection = _plan.Selection;
        if (selection.IsEverything)
        {
            return T("Alles in MatDrive", "Everything in MatDrive");
        }

        var roots = _tree.Selection.SelectedRoots();
        var later = selection.SyncsNewFolders ? T("neue Ordner kommen dazu", "new folders are added") : T("neue Ordner daneben nicht", "new folders beside them are not");
        if (roots.Count == 0)
        {
            return F("Nur die Dateien direkt in MatDrive (kein Ordner; {0})", "Only the files directly in MatDrive (no folder; {0})", later);
        }

        var names = roots.Count <= 3 ? ": " + string.Join(", ", roots.Select(_tree.Selection.PathOf)) : "";
        return F("Nur ausgewählte Ordner – {0}{1} ({2})", "Only selected folders – {0}{1} ({2})", Texts.Count(roots.Count, "Ordner", "Ordner", "folder", "folders"), names, later);
    }

    private async Task LoadSizesAsync()
    {
        try
        {
            _sizes = await SyncService.FolderSizesAsync(_cancel.Token);
            _sizesFailed = _sizes is null;
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException
                                              or Core.Drive.DriveApiException or InvalidOperationException)
        {
            Log.Info($"The sizes of the drive could not be counted: {exception.Message}");
            _sizesFailed = true;
        }

        _tree.Sizes = _sizes;
        if (_steps.Count > 0 && CurrentStep == SyncSetupStep.Summary)
        {
            ShowSummary();
        }
    }

    private async Task PickFolderAsync()
    {
        if (StorageProvider is not { CanPickFolder: true } storage)
        {
            return;
        }

        var picked = await storage.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = T("MatDrive-Ordner wählen", "Choose the MatDrive folder"), AllowMultiple = false });
        if (picked.Count > 0 && picked[0].TryGetLocalPath() is { } path)
        {
            SetFolder(path);
        }
    }

    // ---- the pages ----

    private Control Page(SyncSetupStep step)
    {
        var page = new StackPanel();
        void AddTitle(string text) => page.Children.Add(new TextBlock { Text = text, Margin = new Thickness(0, 0, 0, 10) }.Themed("MatText.SectionTitle"));
        void AddText(string text) => page.Children.Add(new TextBlock
        {
            Text = text,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 16),
            LineHeight = MatTokens.Type.FsMd * MatTokens.Type.Lh,
        });

        switch (step)
        {
            case SyncSetupStep.Integration:
                AddTitle(T("So erscheint MatDrive auf diesem Computer", "How MatDrive appears on this computer"));
                AddText(T("Wie möchtest du an deine Dateien kommen? Später änderbar in Einstellungen › Einbindung.",
                    "How do you want to get to your files? You can change it later in Settings › Integration."));
                foreach (var choice in _integrationChoices.Values)
                {
                    page.Children.Add(choice);
                }

                break;
            case SyncSetupStep.Folder:
                AddTitle(T("Wo soll dein MatDrive liegen?", "Where should your MatDrive be?"));
                AddText(T("MatDrive hält diesen Ordner gleich mit deinem Drive. Was du hier speicherst, ist auf all deinen Geräten und im Browser – und umgekehrt.",
                    "MatDrive keeps this folder the same as your drive. What you save here is on all your devices and in the browser – and the other way round."));
                page.Children.Add(_folderField);
                page.Children.Add(_mergeNote);
                page.Children.Add(_onDemandNote);
                break;
            case SyncSetupStep.Selection:
                AddTitle(T("Was soll auf diesem Computer liegen?", "What should be on this computer?"));
                page.Children.Add(_everything);
                page.Children.Add(_some);
                page.Children.Add(_tree);
                page.Children.Add(_selectionError);
                break;
            case SyncSetupStep.Files:
                AddTitle(T("Dateien bei Bedarf oder alle Dateien?", "Files on demand or all files?"));
                AddText(T("Beides zeigt jede Datei im Explorer. Der Unterschied ist, wann sie auf diesem Computer Platz braucht. Später änderbar in Einstellungen › Einbindung.",
                    "Both show every file in Explorer. The difference is when it takes up space on this computer. You can change it later in Settings › Integration."));
                page.Children.Add(_onDemand);
                page.Children.Add(_allLocal);
                page.Children.Add(_filesNote);
                break;
            case SyncSetupStep.Finder:
                AddTitle(T("MatDrive im Finder", "MatDrive in Finder"));
                AddText(FileProviderMode.FinderDescription);
                AddText(T("Ordner und Auswahl entscheidet hier der Finder: MatDrive erscheint unter „Orte“, jede Datei ist zu sehen und kommt beim Öffnen. Rechtsklick › " +
                     "„Herunterladen“ hält eine Datei oder einen Ordner auf diesem Mac, „Download entfernen“ gibt den Platz wieder frei.",
                    "Here Finder decides the folder and the selection: MatDrive appears under “Locations”, every file can be seen and comes when you open it. Right-click › " +
                    "“Download Now” keeps a file or a folder on this Mac, “Remove Download” frees the space again."));
                break;
            case SyncSetupStep.Summary:
                AddTitle(T("Alles bereit", "All set"));
                AddText(T("So wird MatDrive abgleichen. Alles lässt sich später unter Auswahl und Einstellungen ändern.",
                    "This is how MatDrive will sync. You can change everything later under Selection and Settings."));
                page.Children.Add(new Border
                {
                    Padding = new Thickness(16, 4),
                    Child = new StackPanel
                    {
                        Children =
                        {
                            SummaryRow("monitor", T("So erscheint es", "How it appears"), _summaryIntegration),
                            SummaryRow("folder", T("Ordner", "Folder"), _summaryFolder),
                            SummaryRow("list-checks", T("Auswahl", "Selection"), _summarySelection),
                            SummaryRow("cloud", T("Dateien", "Files"), _summaryFiles),
                            SummaryRow("hard-drive", T("Speicherplatz", "Space"), _summarySpace, last: true),
                        },
                    },
                }.Themed("MatCard"));
                page.Children.Add(_spaceNote);
                page.Children.Add(_startError);
                break;
        }

        return page;
    }

    private static RadioButton Choice(string group, string title, string description, bool isChecked)
    {
        var radio = new RadioButton
        {
            GroupName = group,
            IsChecked = isChecked,
            Margin = new Thickness(0, 0, 0, 10),
            Content = new StackPanel
            {
                Spacing = 2,
                Children =
                {
                    new TextBlock { Text = title, FontWeight = FontWeight.SemiBold },
                    new TextBlock { Text = description, TextWrapping = TextWrapping.Wrap }.Themed("MatText.Muted"),
                },
            },
        };
        AutomationProperties.SetName(radio, title);
        return radio;
    }

    private static TextBlock SummaryValue() => new() { TextWrapping = TextWrapping.Wrap };

    private static Control SummaryRow(string icon, string label, TextBlock value, bool last = false)
    {
        var name = new IconLabel { Icon = icon, Text = label, Width = 150, VerticalAlignment = VerticalAlignment.Top };
        var row = new DockPanel { Margin = new Thickness(0, 10) };
        DockPanel.SetDock(name, Dock.Left);
        row.Children.Add(name);
        row.Children.Add(value);
        return new Border { BorderThickness = new Thickness(0, 0, 0, last ? 0 : 1), Child = row }.Use(Border.BorderBrushProperty, "Mat.Border");
    }

    private static void ShowNote(InfoBar bar, string? text, InfoSeverity severity)
    {
        if (string.IsNullOrEmpty(text))
        {
            bar.Hide();
        }
        else
        {
            bar.Show(text, severity);
        }
    }

    private static string Join(string text, string? more) => more is null ? text : $"{text} · {more}";

    /// <summary>The word mark of the title bar ("Mat" and "Drive" in the accent text) for the header.</summary>
    private static TextBlock WordMark()
    {
        var mark = new TextBlock { FontSize = MatTokens.Type.Fs2xl, FontWeight = FontWeight.SemiBold };
        var accent = new Run("Drive");
        accent.Bind(TextElement.ForegroundProperty, mark.GetResourceObservable("Mat.AccentText"));
        mark.Inlines = [new Run("Mat"), accent];
        return mark;
    }
}
