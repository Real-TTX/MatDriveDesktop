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
        Title = "MatDrive – Einrichtung";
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
        var change = PageLayout.Button("folder-open", "Ändern …");
        change.Click += async (_, _) => await PickFolderAsync();
        change.IsEnabled = !_locked;
        var folderRow = new DockPanel();
        DockPanel.SetDock(change, Dock.Right);
        change.Margin = new Thickness(8, 0, 0, 0);
        folderRow.Children.Add(change);
        folderRow.Children.Add(_folderBox);
        _folderField = FormFields.Field("MatDrive-Ordner", folderRow, nameof(AccountSettings.Folder),
            "Ein eigener Ordner – kein Laufwerk, kein Ordner des Systems und keiner, den schon ein anderes Cloud-Programm abgleicht.");
        AutomationProperties.SetName(_folderBox, "MatDrive-Ordner");

        // Was synchronisieren
        _everything = Choice("selection", "Alles in MatDrive", "Jeder Ordner deines Drives liegt auf diesem Computer – auch Ordner, die später dazukommen.", true);
        _some = Choice("selection", "Nur ausgewählte Ordner",
            "Nur die Ordner mit Haken liegen hier, der Rest bleibt auf dem Server (im Browser weiter da).", false);
        _everything.IsCheckedChanged += (_, _) => ApplySelectionChoice();
        _some.IsCheckedChanged += (_, _) => ApplySelectionChoice();
        _tree.SelectionChanged += (_, _) => _selectionError.Hide();

        // Dateien
        _onDemand = Choice("files", "Dateien bei Bedarf", LocalModeText.OnDemandDescription, _plan.FilesOnDemand);
        _allLocal = Choice("files", "Alle Dateien herunterladen", LocalModeText.AllLocalDescription, !_plan.FilesOnDemand);

        foreach (var step in Enum.GetValues<SyncSetupStep>())
        {
            var page = Page(step);
            page.IsVisible = false;
            _pages[step] = page;
            _body.Children.Add(page);
        }

        if (_locked)
        {
            _policyNote.Show("Von deiner Organisation festgelegt: Ordner und Auswahl lassen sich hier nicht ändern (Richtlinie LockConfiguration).", InfoSeverity.Warning);
        }
        else
        {
            _policyNote.Hide();
        }

        var header = MatDialogChrome.Header(Ui.Logo, AppInfo.ProductName, "Einrichtung", _stepText, WordMark());
        PrimaryButton = new Button { IsDefault = true }.Themed("MatButton.Primary");
        BackButton = new Button { Content = "Zurück" };
        LaterButton = new Button { Content = "Später", IsCancel = true };
        ToolTip.SetTip(LaterButton, "MatDrive bleibt angemeldet; die Einrichtung geht über die Übersicht oder das Symbol im Infobereich weiter.");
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
            _stepText.Text = $"Schritt {_index + 1} von {_steps.Count}";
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
                    _selectionError.Show($"Ohne die Ordner des Servers lässt sich nichts auswählen: {problem}", InfoSeverity.Error);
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

        _stepText.Text = $"Schritt {_index + 1} von {_steps.Count}";
        PrimaryButton.Content = step != SyncSetupStep.Summary ? "Weiter" : _plan.Integration == IntegrationMode.AppOnly ? "MatDrive starten" : "Synchronisierung starten";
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
            _tree.Clear("Ohne Anmeldung lassen sich die Ordner des Servers nicht laden.");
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
            _summaryFolder.Text = "Kein Ordner – du öffnest Dateien in MatDrive";
            _summarySelection.Text = "Nichts wird abgeglichen";
        }
        else if (mode == DownloadMode.Finder)
        {
            _summaryFolder.Text = $"Im Finder unter „Orte“ ({FileProviderMode.PredictedFolder(AccountService.Current.UserName)})";
            _summarySelection.Text = "Alles in MatDrive – im Finder entscheidest du, was auf diesem Mac liegt";
        }
        else
        {
            _summaryFolder.Text = _folderCheck is { IsEmpty: false } check ? $"{_plan.Folder}\n(nicht leer: der Inhalt wird zusammengeführt, {Texts.Count(check.EntryCount, "Element", "Elemente")})" : _plan.Folder;
            _summarySelection.Text = SelectionText();
        }

        _summaryFiles.Text = mode switch
        {
            DownloadMode.None => $"Eine Datei kommt beim Öffnen in den Zwischenspeicher (höchstens {Ui.FormatSize(SettingsService.Get().AppCacheLimitMegabytes * (1L << 20))}); was du speicherst, geht gleich hoch",
            DownloadMode.Placeholders => "Dateien bei Bedarf – nur Platzhalter, eine Datei kommt beim Öffnen",
            DownloadMode.Finder => "Der Finder lädt eine Datei, wenn du sie öffnest",
            _ when _plan.Integration == IntegrationMode.Integrated && OperatingSystem.IsWindows() && _folderCheck?.OnDemandNote is null => "Alle Dateien herunterladen",
            _ => "Jede Datei liegt im Ordner",
        };

        var free = mode is DownloadMode.Finder or DownloadMode.None ? null : FolderRules.FreeBytes(_plan.Folder);
        var estimate = SetupService.Estimate(_plan, _sizes, mode, free);
        var drive = FolderRules.DriveName(_plan.Folder);
        var freeText = estimate.FreeBytes is { } bytes ? $"{Ui.FormatSize(bytes)} frei auf {drive}" : null;
        _summarySpace.Text = (estimate.Mode, estimate.SelectedBytes) switch
        {
            (DownloadMode.None, { } total) => $"Dein Drive: {Ui.FormatSize(total)} – heruntergeladen wird nur, was du öffnest",
            (DownloadMode.None, null) => "Heruntergeladen wird nur, was du öffnest",
            (DownloadMode.Finder, { } selected) => $"Dein Drive: {Ui.FormatSize(selected)} – heruntergeladen wird nur, was du öffnest",
            (DownloadMode.Finder, null) => "Heruntergeladen wird nur, was du öffnest",
            (DownloadMode.Placeholders, { } selected) => Join($"Ausgewählt: {Ui.FormatSize(selected)}, heruntergeladen wird nur, was du öffnest", freeText),
            (DownloadMode.Placeholders, null) => Join("Heruntergeladen wird nur, was du öffnest", freeText),
            (_, { } selected) => Join($"Herunterzuladen: {Ui.FormatSize(selected)}", freeText),
            _ => Join(_sizesFailed ? "Wie viel heruntergeladen wird, ist nicht bekannt" : "Wie viel heruntergeladen wird, wird berechnet …", freeText),
        };

        if (!estimate.Fits)
        {
            _spaceNote.Show($"Das passt nicht: {Ui.FormatSize(estimate.DownloadBytes ?? 0)} sollen heruntergeladen werden, auf {drive} sind nur {Ui.FormatSize(estimate.FreeBytes ?? 0)} frei. " +
                            (SetupService.OffersFilesOnDemandFor(_plan.Integration) && _folderCheck?.OnDemandNote is null
                                ? "Wähle weniger Ordner oder „Dateien bei Bedarf“."
                                : "Wähle weniger Ordner, einen Ordner auf einem anderen Laufwerk oder „Nur in der App“."), InfoSeverity.Warning);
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
            return "Alles in MatDrive";
        }

        var roots = _tree.Selection.SelectedRoots();
        var later = selection.SyncsNewFolders ? "neue Ordner kommen dazu" : "neue Ordner daneben nicht";
        if (roots.Count == 0)
        {
            return $"Nur die Dateien direkt in MatDrive (kein Ordner; {later})";
        }

        var names = roots.Count <= 3 ? ": " + string.Join(", ", roots.Select(_tree.Selection.PathOf)) : "";
        return $"Nur ausgewählte Ordner – {Texts.Count(roots.Count, "Ordner", "Ordner")}{names} ({later})";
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

        var picked = await storage.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "MatDrive-Ordner wählen", AllowMultiple = false });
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
                AddTitle("So erscheint MatDrive auf diesem Computer");
                AddText("Wie möchtest du an deine Dateien kommen? Später änderbar in Einstellungen › Einbindung.");
                foreach (var choice in _integrationChoices.Values)
                {
                    page.Children.Add(choice);
                }

                break;
            case SyncSetupStep.Folder:
                AddTitle("Wo soll dein MatDrive liegen?");
                AddText("MatDrive hält diesen Ordner gleich mit deinem Drive. Was du hier speicherst, ist auf all deinen Geräten und im Browser – und umgekehrt.");
                page.Children.Add(_folderField);
                page.Children.Add(_mergeNote);
                page.Children.Add(_onDemandNote);
                break;
            case SyncSetupStep.Selection:
                AddTitle("Was soll auf diesem Computer liegen?");
                page.Children.Add(_everything);
                page.Children.Add(_some);
                page.Children.Add(_tree);
                page.Children.Add(_selectionError);
                break;
            case SyncSetupStep.Files:
                AddTitle("Dateien bei Bedarf oder alle Dateien?");
                AddText("Beides zeigt jede Datei im Explorer. Der Unterschied ist, wann sie auf diesem Computer Platz braucht. Später änderbar in Einstellungen › Einbindung.");
                page.Children.Add(_onDemand);
                page.Children.Add(_allLocal);
                page.Children.Add(_filesNote);
                break;
            case SyncSetupStep.Finder:
                AddTitle("MatDrive im Finder");
                AddText(FileProviderMode.FinderDescription);
                AddText("Ordner und Auswahl entscheidet hier der Finder: MatDrive erscheint unter „Orte“, jede Datei ist zu sehen und kommt beim Öffnen. Rechtsklick › " +
                     "„Herunterladen“ hält eine Datei oder einen Ordner auf diesem Mac, „Download entfernen“ gibt den Platz wieder frei.");
                break;
            case SyncSetupStep.Summary:
                AddTitle("Alles bereit");
                AddText("So wird MatDrive abgleichen. Alles lässt sich später unter Auswahl und Einstellungen ändern.");
                page.Children.Add(new Border
                {
                    Padding = new Thickness(16, 4),
                    Child = new StackPanel
                    {
                        Children =
                        {
                            SummaryRow("monitor", "So erscheint es", _summaryIntegration),
                            SummaryRow("folder", "Ordner", _summaryFolder),
                            SummaryRow("list-checks", "Auswahl", _summarySelection),
                            SummaryRow("cloud", "Dateien", _summaryFiles),
                            SummaryRow("hard-drive", "Speicherplatz", _summarySpace, last: true),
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
