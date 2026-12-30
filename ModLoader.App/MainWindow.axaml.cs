using System.IO;
using System.Net.Http;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using ModLoader.Core;

namespace ModLoader.App;

public partial class MainWindow : Window
{
    private readonly string[] _tabs = { "Collection", "Modpack", "Google Sheet", "Excel", "List", "Rebuild" };
    private string _activeTab = "Collection";
    private CancellationTokenSource? _cts;
    private bool _busy;
    private List<PreviewItem> _previewItems = new();
    private bool _previewLoaded;
    private string _previewSignature = "";
    private Dictionary<string, bool> _wantSelections = new();
    private Dictionary<string, bool> _getSelections = new();
    private readonly Dictionary<string, CheckBox> _previewBoxes = new();
    private readonly Dictionary<string, CheckBox> _wantBoxes = new();
    private static readonly HttpClient IconHttp = new();
    private static readonly Dictionary<string, Bitmap> IconCache = new();
    private int _previewGeneration;
    private int _sortAvailability;
    private bool _autoRebuildDownloads = true;
    private string _autoRebuildMode = AutoRebuildModes.Any;
    private readonly Dictionary<string, TargetPackEntry> _targetCatalog = new();
    private readonly Dictionary<string, List<PreviewItem>> _addedItemsBySignature = new();

    public MainWindow()
    {
        InitializeComponent();
        DarkTitleBar.Attach(this);
        LoaderCombo.ItemsSource = Loaders.All.Select(Loaders.Display).ToList();
        LoaderCombo.SelectedItem = Loaders.Display(Loaders.Fabric);
        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragOverEvent, OnDragOver);
        AddHandler(DragDrop.DropEvent, OnDrop);
        LoadSettings();
        ShowTab(_activeTab);
        LoadTrackedList();
        RootBox.TextChanged += (_, _) =>
        {
            if (RebuildPanel != null) LoadTrackedList();
        };
        RootBox.LostFocus += (_, _) => LogTrackerAudit(RootBox.Text?.Trim() ?? "", true);
        Opened += async (_, _) => await FillLatestVersionIfEmptyAsync();
        Closing += (_, _) => SaveSettings();
        LogTrackerAudit(RootBox.Text?.Trim() ?? "", true);
    }

    private void OnDragOver(object? sender, DragEventArgs e)
    {
        e.DragEffects = e.DataTransfer.Contains(DataFormat.File) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private async void OnDrop(object? sender, DragEventArgs e)
    {
        var path = e.DataTransfer.TryGetFile()?.TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(path)) return;
        e.Handled = true;

        if (Directory.Exists(path))
        {
            RootBox.Text = path;
            return;
        }
        var ext = System.IO.Path.GetExtension(path).ToLowerInvariant();
        if (ext == ".xlsx")
        {
            ExcelBox.Text = path;
            SelectTab("Excel");
        }
        else if (ext == ".txt")
        {
            ListTextBox.Text = await File.ReadAllTextAsync(path);
            SelectTab("List");
        }
        else if (ext == ".url")
        {
            var url = ReadUrlFile(path);
            if (url == null) return;
            switch (_activeTab)
            {
                case "Modpack": ModpackBox.Text = url; break;
                case "Google Sheet": SheetBox.Text = url; break;
                default: CollectionBox.Text = url; SelectTab("Collection"); break;
            }
        }
        else if (ext == ".jar")
        {
            JarPathBox.Text = path;
            SelectTab("Rebuild");
        }
    }

    private static string? ReadUrlFile(string path)
    {
        try
        {
            var match = System.Text.RegularExpressions.Regex.Match(File.ReadAllText(path), @"https?://\S+");
            return match.Success ? match.Value.Trim() : null;
        }
        catch { return null; }
    }

    private static string? ReadUrlOrPath(string? input)
    {
        if (string.IsNullOrWhiteSpace(input)) return input;
        var s = input.Trim().Trim('"');
        if (File.Exists(s) && System.IO.Path.GetExtension(s).Equals(".url", StringComparison.OrdinalIgnoreCase))
            return ReadUrlFile(s) ?? input;
        return input;
    }

    private async void BrowseRoot_Click(object? sender, RoutedEventArgs e)
    {
        var options = new FolderPickerOpenOptions { Title = "Select Minecraft client root", AllowMultiple = false };
        var folders = await StorageProvider.OpenFolderPickerAsync(options);
        var path = folders.FirstOrDefault()?.TryGetLocalPath();
        if (!string.IsNullOrWhiteSpace(path)) RootBox.Text = path;
    }

    private async void BrowseExcel_Click(object? sender, RoutedEventArgs e)
    {
        var options = new FilePickerOpenOptions
        {
            Title = "Select Excel file",
            AllowMultiple = false,
            FileTypeFilter = new[]
            {
                new FilePickerFileType("Excel workbook") { Patterns = new[] { "*.xlsx" } },
                FilePickerFileTypes.All
            }
        };
        var files = await StorageProvider.OpenFilePickerAsync(options);
        var path = files.FirstOrDefault()?.TryGetLocalPath();
        if (!string.IsNullOrWhiteSpace(path)) ExcelBox.Text = path;
    }

    private void TabList_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (TabList == null || CollectionPanel == null) return;
        var idx = TabList.SelectedIndex;
        if (idx >= 0 && idx < _tabs.Length) ShowTab(_tabs[idx]);
    }

    private void SelectTab(string tab)
    {
        var idx = Array.IndexOf(_tabs, tab);
        if (idx < 0) return;
        TabList.SelectedIndex = idx;
        ShowTab(tab);
    }

    private void ShowTab(string tab)
    {
        _activeTab = tab;
        if (CollectionPanel == null) return;
        CollectionPanel.IsVisible = tab == "Collection";
        ListPanel.IsVisible = tab == "List";
        ModpackPanel.IsVisible = tab == "Modpack";
        ExcelPanel.IsVisible = tab == "Excel";
        SheetPanel.IsVisible = tab == "Google Sheet";
        RebuildPanel.IsVisible = tab == "Rebuild";
        if (tab == "Rebuild")
        {
            if (string.IsNullOrWhiteSpace(PatchedMcBox.Text)) PatchedMcBox.Text = McVersionBox.Text;
            LoadTrackedList();
        }
        var isRebuild = tab == "Rebuild";
        PreviewCard.IsVisible = !isRebuild;
        ActionsCard.IsVisible = !isRebuild;
        LoadListRow.IsVisible = !isRebuild;
    }

    private void LoadSettings()
    {
        var s = AppSettings.Load();
        CollectionBox.Text = s.Collection;
        ListTextBox.Text = s.ListText;
        ModpackBox.Text = s.Modpack;
        ExcelBox.Text = s.ExcelPath;
        SheetBox.Text = s.SheetUrl;
        RootBox.Text = string.IsNullOrWhiteSpace(s.ClientRoot) ? Environment.CurrentDirectory : s.ClientRoot;
        McVersionBox.Text = s.McVersion;
        var savedLoader = Loaders.Normalize(s.Loader);
        LoaderCombo.SelectedItem = Loaders.Display(Loaders.All.Contains(savedLoader) ? savedLoader : Loaders.Fabric);
        if (LoaderCombo.SelectedItem == null) LoaderCombo.SelectedIndex = 0;
        ChkMods.IsChecked = s.DownloadMods;
        ChkResourcepacks.IsChecked = s.DownloadResourcepacks;
        ChkShaders.IsChecked = s.DownloadShaders;
        ChkCleanMods.IsChecked = s.CleanMods;
        ChkCleanResourcepacks.IsChecked = s.CleanResourcepacks;
        ChkCleanShaders.IsChecked = s.CleanShaders;
        ChkDeps.IsChecked = s.WithDeps;
        ChkReleases.IsChecked = s.ReleasesOnly;
        ChkAutoRebuild.IsChecked = s.AutoRebuild;
        _autoRebuildDownloads = s.AutoRebuildDownloads;
        _autoRebuildMode = AutoRebuildModes.Normalize(s.AutoRebuildMode);
        _targetCatalog.Clear();
        foreach (var entry in s.TargetCatalog ?? new List<TargetPackEntry>())
        {
            if (!string.IsNullOrWhiteSpace(entry.Key))
                _targetCatalog[entry.Key] = entry;
        }
        var savedWant = s.WantSelections is { Count: > 0 } ? s.WantSelections : s.ModSelections;
        _wantSelections = new Dictionary<string, bool>(savedWant ?? new());
        _getSelections = new Dictionary<string, bool>(s.GetSelections ?? new());
        JarPathBox.Text = s.JarPath ?? "";
        PatchedMcBox.Text = s.PatchVersion ?? "";
        if (_tabs.Contains(s.ActiveTab)) _activeTab = s.ActiveTab;
        TabList.SelectedIndex = Array.IndexOf(_tabs, _activeTab);
    }

    private void SaveSettings()
    {
        var s = new AppSettings
        {
            Collection = CollectionBox.Text?.Trim() ?? "",
            ListText = ListTextBox.Text ?? "",
            Modpack = ModpackBox.Text?.Trim() ?? "",
            ExcelPath = ExcelBox.Text?.Trim() ?? "",
            SheetUrl = SheetBox.Text?.Trim() ?? "",
            ClientRoot = RootBox.Text?.Trim() ?? "",
            McVersion = McVersionBox.Text?.Trim() ?? "",
            Loader = Loaders.Normalize(LoaderCombo.SelectedItem?.ToString() ?? Loaders.Fabric),
            DownloadMods = ChkMods.IsChecked == true,
            DownloadResourcepacks = ChkResourcepacks.IsChecked == true,
            DownloadShaders = ChkShaders.IsChecked == true,
            CleanMods = ChkCleanMods.IsChecked == true,
            CleanResourcepacks = ChkCleanResourcepacks.IsChecked == true,
            CleanShaders = ChkCleanShaders.IsChecked == true,
            WithDeps = ChkDeps.IsChecked == true,
            ReleasesOnly = ChkReleases.IsChecked == true,
            AutoRebuild = ChkAutoRebuild.IsChecked == true,
            AutoRebuildDownloads = _autoRebuildDownloads,
            AutoRebuildMode = _autoRebuildMode,
            TargetCatalog = _targetCatalog.Values.OrderBy(e => e.Title).ThenBy(e => e.Key).ToList(),
            ActiveTab = _activeTab,
            WantSelections = new Dictionary<string, bool>(_wantSelections),
            GetSelections = new Dictionary<string, bool>(_getSelections),
            JarPath = JarPathBox.Text?.Trim() ?? "",
            PatchVersion = PatchedMcBox.Text?.Trim() ?? ""
        };
        s.Save();
    }

    private async void LatestButton_Click(object? sender, RoutedEventArgs e)
    {
        await FillLatestVersionAsync();
    }

    private async Task FillLatestVersionIfEmptyAsync()
    {
        if (!string.IsNullOrWhiteSpace(McVersionBox.Text)) return;
        await FillLatestVersionAsync();
    }

    private async Task FillLatestVersionAsync()
    {
        try
        {
            using var client = new ModrinthClient();
            var latest = await client.GetLatestMinecraftVersionAsync();
            if (!string.IsNullOrWhiteSpace(latest)) McVersionBox.Text = latest;
        }
        catch (Exception ex)
        {
            AppendLog($"Could not fetch latest Minecraft version: {ex.Message}");
        }
    }

    private void AppendLog(string line)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => AppendLog(line));
            return;
        }
        LogText.Text = (LogText.Text ?? "") + $"[{DateTime.Now:HH:mm:ss}] {line}{Environment.NewLine}";
        LogScroll.ScrollToEnd();
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        DownloadButton.IsEnabled = !busy;
        CancelButton.IsEnabled = busy;
        Progress.IsVisible = busy;
        RootBox.IsEnabled = McVersionBox.IsEnabled = LoaderCombo.IsEnabled = !busy;
        CollectionBox.IsEnabled = ListTextBox.IsEnabled = ModpackBox.IsEnabled = ExcelBox.IsEnabled = SheetBox.IsEnabled = !busy;
        ChkMods.IsEnabled = ChkResourcepacks.IsEnabled = ChkShaders.IsEnabled = !busy;
        ChkCleanMods.IsEnabled = ChkCleanResourcepacks.IsEnabled = ChkCleanShaders.IsEnabled = !busy;
        ChkDeps.IsEnabled = ChkReleases.IsEnabled = ChkAutoRebuild.IsEnabled = !busy;
        TabList.IsEnabled = !busy;
        BrowseRootButton.IsEnabled = BrowseExcelButton.IsEnabled = !busy;
        LoadListButton.IsEnabled = SelectAllButton.IsEnabled = SelectNoneButton.IsEnabled = !busy;
        AddModBox.IsEnabled = AddModButton.IsEnabled = !busy;
        ImportTargetButton.IsEnabled = ExportTargetButton.IsEnabled = !busy;
        SettingsButton.IsEnabled = !busy;
        BrowseJarButton.IsEnabled = PatchJarButton.IsEnabled = RefreshTrackedButton.IsEnabled = !busy;
        JarPathBox.IsEnabled = PatchedMcBox.IsEnabled = !busy;
        StatusText.Text = busy ? "Working..." : "";
    }

    private void SelectAll_Click(object? sender, RoutedEventArgs e)
    {
        SetAllPreviewChecks(true);
    }

    private void SelectNone_Click(object? sender, RoutedEventArgs e)
    {
        SetAllPreviewChecks(false);
    }

    private void SetAllPreviewChecks(bool value)
    {
        foreach (var box in _previewBoxes.Values.Where(b => b.IsEnabled))
            box.IsChecked = value;
        SaveSettings();
        UpdatePreviewStatus();
    }

    private void SortAvailability_Click(object? sender, RoutedEventArgs e)
    {
        _sortAvailability = _sortAvailability == 0 ? 1 : _sortAvailability == 1 ? 2 : 0;
        RebuildPreviewList();
    }

    private void UpdateSortHeader()
    {
        if (SortAvailabilityButton == null) return;
        SortAvailabilityButton.Content = _sortAvailability switch
        {
            1 => "Availability ▼",
            2 => "Availability ▲",
            _ => "Availability"
        };
    }

    private void WantCheck_Changed(object? sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox box || box.Tag is not string key) return;
        var wanted = box.IsChecked == true;
        _wantSelections[key] = wanted;
        if (!_getSelections.ContainsKey(key) && _previewBoxes.TryGetValue(key, out var getBox) && getBox.IsEnabled)
            getBox.IsChecked = wanted;
        SaveSettings();
        UpdatePreviewStatus();
    }

    private void GetCheck_Changed(object? sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox box || box.Tag is not string key || !box.IsEnabled) return;
        _getSelections[key] = box.IsChecked == true;
        SaveSettings();
        UpdatePreviewStatus();
    }

    private bool IsWanted(PreviewItem item) =>
        !_wantSelections.TryGetValue(item.Key, out var saved) || saved;

    private bool IsItemChecked(PreviewItem item) =>
        item.Available && (_getSelections.TryGetValue(item.Key, out var saved) ? saved : IsWanted(item));

    private void UpdatePreviewStatus()
    {
        if (_previewItems.Count == 0)
        {
            PreviewStatusText.Text = _previewLoaded ? "No items" : "";
            return;
        }
        var getCount = _previewItems.Count(IsItemChecked);
        var wantCount = _previewItems.Count(IsWanted);
        var unavailable = _previewItems.Count(i => !i.Available);
        PreviewStatusText.Text = unavailable > 0
            ? $"Get {getCount} / Want {wantCount} of {_previewItems.Count}, {unavailable} unavailable"
            : $"Get {getCount} / Want {wantCount} of {_previewItems.Count}";
    }

    private static string PreviewSignatureOf(DownloadOptions options) =>
        $"{options.SourceKind}|{options.SourceInput}|{options.McVersion}|{options.Loader}";

    private async void LoadList_Click(object? sender, RoutedEventArgs e)
    {
        await LoadPreviewAsync();
    }

    private async Task<bool> LoadPreviewAsync()
    {
        if (_busy) return false;
        var options = BuildOptions(out var error);
        if (options == null)
        {
            AppendLog(error ?? "Invalid options");
            return false;
        }

        _previewItems = new List<PreviewItem>();
        _previewLoaded = false;
        _previewSignature = PreviewSignatureOf(options);
        PreviewList.Children.Clear();
        PreviewStatusText.Text = "Loading...";
        EmptyPreviewText.IsVisible = false;
        LoadListButton.IsEnabled = false;

        try
        {
            if (options.SourceKind == SourceKind.Modpack)
            {
                _previewLoaded = true;
                PreviewStatusText.Text = "No preview for modpack - all pack files will be downloaded";
                EmptyPreviewText.Text = "Modpack source downloads all files listed in the pack";
                EmptyPreviewText.IsVisible = true;
                return true;
            }

            var result = await Task.Run(async () =>
            {
                using var client = new ModrinthClient();
                var downloader = new ModDownloader(client);
                return await downloader.PreviewAsync(options, AppendLog);
            });

            foreach (var warning in result.Warnings) AppendLog($"! {warning}");
            _previewItems = result.Items;
            if (_addedItemsBySignature.TryGetValue(_previewSignature, out var added))
            {
                foreach (var item in added)
                {
                    item.Removable = true;
                    if (_previewItems.Any(i => i.Key == item.Key ||
                        (item.ProjectId != null && i.ProjectId == item.ProjectId))) continue;
                    _previewItems.Add(item);
                }
            }
            _previewLoaded = true;
            RebuildPreviewList();
            EmptyPreviewText.Text = _previewItems.Count == 0
                ? "No items found - check the source or warnings above"
                : "Load a list to choose mods before downloading";
            EmptyPreviewText.IsVisible = _previewItems.Count == 0;
            UpdatePreviewStatus();
            return true;
        }
        catch (Exception ex)
        {
            AppendLog($"Preview error: {ex.Message}");
            PreviewStatusText.Text = "Failed to load list";
            return false;
        }
        finally
        {
            LoadListButton.IsEnabled = !_busy;
        }
    }

    private void RebuildPreviewList()
    {
        PreviewList.Children.Clear();
        _previewBoxes.Clear();
        _wantBoxes.Clear();
        _previewGeneration++;
        var generation = _previewGeneration;

        IEnumerable<PreviewItem> ordered = _previewItems;
        if (_sortAvailability == 1)
            ordered = _previewItems.OrderByDescending(i => i.Available).ThenBy(i => i.Title);
        else if (_sortAvailability == 2)
            ordered = _previewItems.OrderBy(i => i.Available).ThenBy(i => i.Title);

        foreach (var item in ordered)
        {
            var wanted = IsWanted(item);
            var get = IsItemChecked(item);
            var detail = string.IsNullOrWhiteSpace(item.Detail) || item.Detail == item.Title ? "" : $" - {item.Detail}";

            var wantBox = new CheckBox
            {
                IsChecked = wanted,
                Tag = item.Key,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            ToolTip.SetTip(wantBox, "Want in my perfect modpack (saved target)");
            wantBox.IsCheckedChanged += WantCheck_Changed;
            _wantBoxes[item.Key] = wantBox;

            var getBox = new CheckBox
            {
                IsChecked = get,
                IsEnabled = item.Available,
                Tag = item.Key,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            ToolTip.SetTip(getBox, item.Available ? "Download this run" : "Unavailable for current version/loader");
            getBox.IsCheckedChanged += GetCheck_Changed;
            _previewBoxes[item.Key] = getBox;

            var fallbackText = item.Kind switch
            {
                "resourcepack" => "🎨",
                "shader" => "✨",
                "modpack" => "📦",
                _ => "🧩"
            };
            var iconContent = new TextBlock
            {
                Text = fallbackText,
                FontSize = 12,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            var iconBox = new Border
            {
                Width = 22,
                Height = 22,
                CornerRadius = new CornerRadius(5),
                ClipToBounds = true,
                Background = new SolidColorBrush(Color.Parse("#2D3A4A")),
                Child = iconContent,
                VerticalAlignment = VerticalAlignment.Center
            };
            if (!string.IsNullOrWhiteSpace(item.IconUrl))
                _ = LoadIconAsync(iconBox, item.IconUrl, generation);

            var label = new TextBlock
            {
                Text = $"{item.Title} [{item.Kind}]{detail}{(item.Removable ? " [added]" : "")}",
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxLines = 1
            };
            ToolTip.SetTip(label, label.Text);
            var content = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("Auto,*"),
                VerticalAlignment = VerticalAlignment.Center,
                ClipToBounds = true
            };
            Grid.SetColumn(iconBox, 0);
            content.Children.Add(iconBox);
            Grid.SetColumn(label, 1);
            label.Margin = new Avalonia.Thickness(7, 0, 0, 0);
            content.Children.Add(label);

            var availability = new TextBlock
            {
                Text = item.Availability,
                Foreground = new SolidColorBrush(Color.Parse(item.NeedsRebuild ? "#F1C40F" : item.Available ? "#7BC67E" : "#E06C75")),
                FontSize = 11,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Avalonia.Thickness(8, 0, 4, 0),
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxLines = 1
            };
            var availabilityTip = item.NeedsRebuild
                ? $"{item.Availability}\nAuto rebuild {( _autoRebuildDownloads ? "will patch and track this jar on download" : "downloads is off in Settings")}"
                : item.Availability;
            ToolTip.SetTip(availability, availabilityTip);

            var row = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("44,44,*,170,26"),
                Margin = new Avalonia.Thickness(0, 1, 0, 1),
                ClipToBounds = true
            };
            row.Children.Add(wantBox);
            Grid.SetColumn(getBox, 1);
            row.Children.Add(getBox);
            Grid.SetColumn(content, 2);
            row.Children.Add(content);
            Grid.SetColumn(availability, 3);
            row.Children.Add(availability);
            if (item.Removable)
            {
                var removeButton = new Button
                {
                    Content = "✕",
                    Width = 22,
                    Height = 22,
                    MinHeight = 20,
                    Padding = new Avalonia.Thickness(0),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    Background = Brushes.Transparent,
                    BorderThickness = new Avalonia.Thickness(0),
                    FontSize = 10,
                    Tag = item.Key
                };
                ToolTip.SetTip(removeButton, "Remove added mod (source imports cannot be removed)");
                removeButton.Click += RemoveAddedMod_Click;
                Grid.SetColumn(removeButton, 4);
                row.Children.Add(removeButton);
            }
            PreviewList.Children.Add(row);
        }
        UpdateSortHeader();
    }

    private async Task LoadIconAsync(Border iconBox, string url, int generation)
    {
        try
        {
            Bitmap? bitmap;
            lock (IconCache)
            {
                IconCache.TryGetValue(url, out bitmap);
            }
            if (bitmap == null)
            {
                var bytes = await IconHttp.GetByteArrayAsync(url);
                using var stream = new MemoryStream(bytes);
                bitmap = new Bitmap(stream);
                lock (IconCache) IconCache[url] = bitmap;
            }
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (generation != _previewGeneration) return;
                iconBox.Child = new Image
                {
                    Source = bitmap,
                    Width = 22,
                    Height = 22,
                    Stretch = Stretch.UniformToFill
                };
            });
        }
        catch { }
    }

    private static string ModeFromIndex(int index) => index switch
    {
        1 => AutoRebuildModes.Major,
        2 => AutoRebuildModes.Minor,
        _ => AutoRebuildModes.Any
    };

    private static int ModeIndex(string? mode) => AutoRebuildModes.Normalize(mode) switch
    {
        AutoRebuildModes.Major => 1,
        AutoRebuildModes.Minor => 2,
        _ => 0
    };

    private async void Settings_Click(object? sender, RoutedEventArgs e)
    {
        if (_busy) return;
        var autoRebuild = new CheckBox
        {
            Content = "Auto rebuild mods (show rebuild candidates in preview)",
            IsChecked = ChkAutoRebuild.IsChecked == true
        };
        var autoDownloads = new CheckBox
        {
            Content = "Auto rebuild downloads (download + patch jars)",
            IsChecked = _autoRebuildDownloads
        };
        var modeCombo = new ComboBox
        {
            ItemsSource = new[] { "Any compatible build (default)", "Major line only (26.*)", "Minor line only (26.4.*)" },
            SelectedIndex = ModeIndex(_autoRebuildMode),
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        var save = new Button { Content = "Save", Width = 90, Classes = { "accent" }, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Avalonia.Thickness(0, 0, 8, 0) };
        var cancel = new Button { Content = "Cancel", Width = 90, HorizontalAlignment = HorizontalAlignment.Right };
        var dialog = new DarkDialogWindow
        {
            Title = "Settings",
            Width = 480,
            Height = 290,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = new SolidColorBrush(Color.Parse("#252526")),
            Foreground = new SolidColorBrush(Color.Parse("#E6E6E6")),
            FontSize = 12
        };
        save.Click += (_, _) => dialog.Close(true);
        cancel.Click += (_, _) => dialog.Close(false);
        dialog.Content = new StackPanel
        {
            Margin = new Avalonia.Thickness(18),
            Spacing = 10,
            Children =
            {
                new TextBlock { Text = "AUTO REBUILD", Foreground = new SolidColorBrush(Color.Parse("#9A9A9A")), FontSize = 10, FontWeight = FontWeight.SemiBold },
                autoRebuild,
                autoDownloads,
                new TextBlock { Text = "AUTO BUILD MODE", Foreground = new SolidColorBrush(Color.Parse("#9A9A9A")), FontSize = 10, FontWeight = FontWeight.SemiBold, Margin = new Avalonia.Thickness(0, 8, 0, 0) },
                modeCombo,
                new TextBlock
                {
                    Text = "Major matches 26.* for target 26.4.1; minor matches 26.4.*. Any keeps the old fallback to any compatible build.",
                    Foreground = new SolidColorBrush(Color.Parse("#8A8A8A")),
                    FontSize = 10,
                    TextWrapping = TextWrapping.Wrap
                },
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Margin = new Avalonia.Thickness(0, 12, 0, 0),
                    Children = { save, cancel }
                }
            }
        };
        if (await dialog.ShowDialog<bool>(this) != true) return;
        ChkAutoRebuild.IsChecked = autoRebuild.IsChecked == true;
        _autoRebuildDownloads = autoDownloads.IsChecked == true;
        _autoRebuildMode = ModeFromIndex(modeCombo.SelectedIndex);
        SaveSettings();
        AppendLog($"Settings saved: auto rebuild downloads {(_autoRebuildDownloads ? "on" : "off")}, mode {AutoRebuildModes.Display(_autoRebuildMode)}");
        if (_previewLoaded) AppendLog("Reload the list to refresh rebuild availability with the new settings.");
    }

    private async void AddModBox_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        await AddModAsync();
    }

    private async void AddMod_Click(object? sender, RoutedEventArgs e)
    {
        await AddModAsync();
    }

    private async Task AddModAsync()
    {
        if (_busy) return;
        var raw = AddModBox.Text?.Trim() ?? "";
        if (raw.Length == 0) return;
        var options = BuildOptions(out var error);
        if (options == null)
        {
            AppendLog(error ?? "Invalid options");
            return;
        }
        if (!_previewLoaded)
        {
            AppendLog("Load the source list first, then add a mod to it.");
            return;
        }
        var input = raw;
        var match = System.Text.RegularExpressions.Regex.Match(raw, @"modrinth\.com/(?:mod|project)/([^/?#\s]+)");
        if (match.Success) input = match.Groups[1].Value;
        AddModButton.IsEnabled = false;
        try
        {
            var item = await Task.Run(async () =>
            {
                using var client = new ModrinthClient();
                ModProject? project;
                try { project = await client.GetProjectAsync(input); }
                catch (ModrinthNotFoundException)
                {
                    project = await client.FindProjectAsync(input, options.McVersion, options.Loader);
                }
                if (project == null) return null;
                var previewItem = new PreviewItem
                {
                    Key = project.Id,
                    ProjectId = project.Id,
                    Title = project.Title,
                    Slug = project.Slug,
                    Kind = project.ProjectType,
                    IconUrl = project.IconUrl,
                    Detail = "added manually",
                    Removable = true
                };
                var downloader = new ModDownloader(client);
                await downloader.FillAvailabilityAsync(new List<PreviewItem> { previewItem }, options, CancellationToken.None);
                return previewItem;
            });
            if (item == null)
            {
                AppendLog($"Mod not found: {raw}");
                return;
            }
            if (_previewItems.Any(i => i.Key == item.Key ||
                (item.ProjectId != null && i.ProjectId == item.ProjectId)))
            {
                AppendLog($"{item.Title} is already in the list");
                return;
            }
            if (!_addedItemsBySignature.TryGetValue(_previewSignature, out var added))
            {
                added = new List<PreviewItem>();
                _addedItemsBySignature[_previewSignature] = added;
            }
            added.Add(item);
            _previewItems.Add(item);
            AddModBox.Text = "";
            EmptyPreviewText.IsVisible = _previewItems.Count == 0;
            RebuildPreviewList();
            UpdatePreviewStatus();
            AppendLog($"+ Added {item.Title} [{item.Kind}] ({item.Availability})");
        }
        catch (Exception ex)
        {
            AppendLog($"Add mod failed: {ex.Message}");
        }
        finally
        {
            AddModButton.IsEnabled = !_busy;
        }
    }

    private void RemoveAddedMod_Click(object? sender, RoutedEventArgs e)
    {
        if (_busy) return;
        if (sender is not Button { Tag: string key }) return;
        var item = _previewItems.FirstOrDefault(i => i.Key == key);
        if (item == null) return;
        if (!item.Removable)
        {
            AppendLog("Source-imported mods cannot be removed; uncheck Get or edit the source.");
            return;
        }
        _previewItems.Remove(item);
        if (_addedItemsBySignature.TryGetValue(_previewSignature, out var added))
            added.RemoveAll(i => i.Key == key);
        _wantSelections.Remove(key);
        _getSelections.Remove(key);
        RebuildPreviewList();
        UpdatePreviewStatus();
        SaveSettings();
        AppendLog($"- Removed added mod {item.Title}");
    }

    private async void ImportTarget_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Import target modpack",
                AllowMultiple = false,
                FileTypeFilter = new[]
                {
                    new FilePickerFileType("Target modpack") { Patterns = new[] { "*.json", "*.targetpack.json" } },
                    FilePickerFileTypes.All
                }
            });
            var path = files.FirstOrDefault()?.TryGetLocalPath();
            if (string.IsNullOrWhiteSpace(path)) return;
            var pack = TargetPack.Load(path);
            var count = 0;
            foreach (var entry in pack.Mods)
            {
                if (string.IsNullOrWhiteSpace(entry.Key)) continue;
                _wantSelections[entry.Key] = true;
                _targetCatalog[entry.Key] = entry;
                count++;
            }
            SaveSettings();
            if (_previewLoaded) RebuildPreviewList();
            UpdatePreviewStatus();
            AppendLog($"+ Imported {count} tracked mod(s) from {Path.GetFileName(path)} (pack MC {pack.McVersion}, {pack.Loader})");
        }
        catch (Exception ex)
        {
            AppendLog($"Import target pack failed: {ex.Message}");
        }
    }

    private async void ExportTarget_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            var pack = BuildTargetPack();
            var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "Export target modpack",
                SuggestedFileName = "target-modpack.json",
                DefaultExtension = "json",
                FileTypeChoices = new[]
                {
                    new FilePickerFileType("Target modpack") { Patterns = new[] { "*.json" } }
                }
            });
            var path = file?.TryGetLocalPath();
            if (string.IsNullOrWhiteSpace(path)) return;
            pack.Save(path);
            AppendLog($"+ Exported {pack.Mods.Count} tracked mod(s) to {path}");
        }
        catch (Exception ex)
        {
            AppendLog($"Export target pack failed: {ex.Message}");
        }
    }

    private void CatalogPreviewItems()
    {
        foreach (var item in _previewItems)
        {
            _targetCatalog[item.Key] = new TargetPackEntry
            {
                Key = item.Key,
                ProjectId = item.ProjectId,
                Slug = item.Slug,
                Title = item.Title,
                Kind = item.Kind
            };
        }
    }

    private TargetPack BuildTargetPack()
    {
        CatalogPreviewItems();
        var wantedKeys = new HashSet<string>();
        foreach (var pair in _wantSelections)
        {
            if (pair.Value) wantedKeys.Add(pair.Key);
        }
        foreach (var key in _targetCatalog.Keys)
        {
            if (!_wantSelections.TryGetValue(key, out var wanted) || wanted) wantedKeys.Add(key);
        }
        var pack = new TargetPack
        {
            McVersion = McVersionBox.Text?.Trim() ?? "",
            Loader = Loaders.Normalize(LoaderCombo.SelectedItem?.ToString() ?? Loaders.Fabric),
            ExportedUtc = DateTime.UtcNow.ToString("o")
        };
        foreach (var key in wantedKeys.OrderBy(k => k))
        {
            if (_targetCatalog.TryGetValue(key, out var entry)) pack.Mods.Add(entry);
            else pack.Mods.Add(new TargetPackEntry { Key = key });
        }
        return pack;
    }

    private void LogTrackerAudit(string root, bool appendLog)
    {
        if (!appendLog || string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) return;
        JarVersionPatcher.AuditTracker(root, AppendLog);
    }

    private async void BrowseJar_Click(object? sender, RoutedEventArgs e)
    {
        var options = new FilePickerOpenOptions
        {
            Title = "Select mod jar",
            AllowMultiple = false,
            FileTypeFilter = new[]
            {
                new FilePickerFileType("Mod jar") { Patterns = new[] { "*.jar" } },
                FilePickerFileTypes.All
            }
        };
        var files = await StorageProvider.OpenFilePickerAsync(options);
        var path = files.FirstOrDefault()?.TryGetLocalPath();
        if (!string.IsNullOrWhiteSpace(path)) JarPathBox.Text = path;
    }

    private async void PatchJar_Click(object? sender, RoutedEventArgs e)
    {
        var jar = JarPathBox.Text?.Trim().Trim('"') ?? "";
        if (jar.Length == 0 || !File.Exists(jar))
        {
            AppendLog("Select an existing mod jar first.");
            PatchStatusText.Text = "Select a jar";
            return;
        }
        var targetMc = PatchedMcBox.Text?.Trim() ?? "";
        if (targetMc.Length == 0) targetMc = McVersionBox.Text?.Trim() ?? "";
        if (targetMc.Length == 0)
        {
            AppendLog("Enter a target Minecraft version for patching.");
            PatchStatusText.Text = "Enter target MC";
            return;
        }
        var root = RootBox.Text?.Trim() ?? "";
        if (root.Length == 0) root = Environment.CurrentDirectory;

        PatchJarButton.IsEnabled = false;
        PatchStatusText.Text = "Patching...";
        try
        {
            var result = await Task.Run(() => JarVersionPatcher.Patch(jar, root, targetMc));
            AppendLog($"+ Patched {result.Record.File} for MC {targetMc}");
            foreach (var change in result.Changes) AppendLog($"    {change}");
            AppendLog($"    backup: {result.BackupPath}");
            AppendLog($"    tracker: {JarVersionPatcher.TrackerPath(root)}");
            PatchStatusText.Text = $"{result.Record.File} patched for MC {targetMc} (tracked)";
            SaveSettings();
            LoadTrackedList();
        }
        catch (Exception ex)
        {
            AppendLog($"Patch failed: {ex.Message}");
            PatchStatusText.Text = "Patch failed";
        }
        finally
        {
            PatchJarButton.IsEnabled = !_busy;
        }
    }

    private void RefreshTracked_Click(object? sender, RoutedEventArgs e)
    {
        LoadTrackedList();
    }

    private void LoadTrackedList()
    {
        if (TrackedList == null) return;
        TrackedList.Children.Clear();
        var root = RootBox.Text?.Trim() ?? "";
        if (root.Length == 0) return;
        var audit = JarVersionPatcher.AuditTracker(root);
        var records = JarVersionPatcher.LoadTracker(root);
        if (records.Count == 0 && audit.Warnings.Count == 0)
        {
            TrackedList.Children.Add(new TextBlock
            {
                Text = "No patched mods tracked yet",
                Foreground = new SolidColorBrush(Color.Parse("#777777")),
                FontSize = 10
            });
            return;
        }
        foreach (var warning in audit.Warnings)
        {
            TrackedList.Children.Add(new TextBlock
            {
                Text = warning,
                Foreground = new SolidColorBrush(Color.Parse("#F1C40F")),
                FontSize = 10,
                TextWrapping = TextWrapping.Wrap
            });
        }
        foreach (var record in records.OrderBy(r => r.File))
        {
            var exists = File.Exists(record.SourceJar) || File.Exists(Path.Combine(root, "mods", record.File));
            var original = record.OriginalSha1.Length >= 8 ? record.OriginalSha1[..8] : record.OriginalSha1;
            var patched = record.PatchedSha1.Length >= 8 ? record.PatchedSha1[..8] : record.PatchedSha1;
            var text = new TextBlock
            {
                Text = $"{(exists ? "✓" : "✗")} {record.File}  MC {record.TargetMcVersion}  {original}→{patched}{(exists ? "" : "  [missing]")}",
                Foreground = new SolidColorBrush(Color.Parse(exists ? "#C8C8C8" : "#E06C75")),
                FontSize = 10,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            ToolTip.SetTip(text, $"Original: {record.OriginalSha1}\nPatched: {record.PatchedSha1}\nTarget MC: {record.TargetMcVersion}\nChanged: {string.Join(", ", record.ChangedEntries)}\nBackup: {Path.Combine(root, "modified_mods", "originals", record.File)}");
            TrackedList.Children.Add(text);
        }
    }

    private void ApplySelectionToOptions(DownloadOptions options)
    {
        if (!_previewLoaded || _previewItems.Count == 0) return;
        var checkedKeys = _previewItems
            .Where(IsItemChecked)
            .Select(i => i.Key)
            .ToHashSet();
        var projectItems = _previewItems.Where(i => i.ProjectId != null).ToList();
        if (projectItems.Count > 0)
        {
            options.SelectedProjectIds = projectItems
                .Where(i => checkedKeys.Contains(i.Key))
                .Select(i => i.ProjectId!)
                .ToHashSet();
            options.ExcludedProjectIds = projectItems
                .Where(i => !checkedKeys.Contains(i.Key))
                .Select(i => i.ProjectId!)
                .ToHashSet();
        }
        if (_previewItems.Any(i => i.Key.StartsWith("row:")))
            options.SelectedRowKeys = checkedKeys.Where(k => k.StartsWith("row:")).ToHashSet();
    }

    private void Cancel_Click(object? sender, RoutedEventArgs e)
    {
        _cts?.Cancel();
    }

    private async void Download_Click(object? sender, RoutedEventArgs e)
    {
        if (_busy) return;
        var options = BuildOptions(out var error);
        if (options == null)
        {
            AppendLog(error ?? "Invalid options");
            return;
        }

        if (options.SourceKind != SourceKind.Modpack)
        {
            if (!_previewLoaded || _previewSignature != PreviewSignatureOf(options))
            {
                if (await LoadPreviewAsync())
                {
                    AppendLog("Review the mods list, check/uncheck items, then press Download again.");
                    return;
                }
                return;
            }
            ApplySelectionToOptions(options);
            var selectedCount = options.SelectedProjectIds?.Count ?? options.SelectedRowKeys?.Count ?? 0;
            if ((options.SelectedProjectIds != null || options.SelectedRowKeys != null) && selectedCount == 0)
            {
                AppendLog("No mods checked - check at least one item or load the list again.");
                return;
            }
        }

        var cleanTargets = new List<string>();
        if (options.DownloadMods && options.CleanMods) cleanTargets.Add(options.ModsDir);
        if (options.DownloadResourcepacks && options.CleanResourcepacks) cleanTargets.Add(options.ResourcepacksDir);
        if (options.DownloadShaders && options.CleanShaders) cleanTargets.Add(options.ShadersDir);
        if (options.DownloadMods && options.CleanMods)
        {
            var tracked = JarVersionPatcher.LoadTracker(options.ClientRoot);
            if (tracked.Count > 0)
                AppendLog($"! {tracked.Count} patched mod(s) tracked; cleaning mods folder will remove patched jars");
        }

        if (cleanTargets.Count > 0)
        {
            var confirmed = await ConfirmAsync(
                "Clean these folders before downloading? Existing files will be deleted:\n\n" + string.Join("\n", cleanTargets));
            if (!confirmed) return;
        }

        SaveSettings();
        _cts = new CancellationTokenSource();
        SetBusy(true);
        AppendLog($"Starting {_activeTab} | Minecraft {options.McVersion} | {Loaders.Display(options.Loader)}");
        AppendLog(new string('-', 60));

        try
        {
            var summary = await Task.Run(async () =>
            {
                using var client = new ModrinthClient();
                var downloader = new ModDownloader(client);
                return await downloader.RunAsync(options, AppendLog, _cts.Token);
            });
            var rebuilt = summary.Rebuilt > 0 ? $", {summary.Rebuilt} rebuilt" : "";
            AppendLog($"Summary: {summary.Added} downloaded{rebuilt}, {summary.UpToDate} up to date, {summary.Skipped} skipped, {summary.Failed} failed");
            StatusText.Text = $"Done: {summary.Added} downloaded{rebuilt}, {summary.UpToDate} up to date, {summary.Failed} failed";
        }
        catch (OperationCanceledException)
        {
            AppendLog("Cancelled.");
            StatusText.Text = "Cancelled";
        }
        catch (Exception ex)
        {
            AppendLog($"Error: {ex.Message}");
            StatusText.Text = "Failed";
        }
        finally
        {
            _cts?.Dispose();
            _cts = null;
            SetBusy(false);
            SaveSettings();
            LogTrackerAudit(options.ClientRoot, true);
        }
    }

    private async Task<bool> ConfirmAsync(string message)
    {
        var dialog = new DarkDialogWindow
        {
            Title = "Confirm clean download",
            Width = 520,
            Height = 220,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = new Avalonia.Media.SolidColorBrush(Avalonia.Media.Color.Parse("#252526")),
            Foreground = new Avalonia.Media.SolidColorBrush(Avalonia.Media.Color.Parse("#E6E6E6"))
        };
        var yes = new Button { Content = "Yes", Width = 90, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right, Margin = new Avalonia.Thickness(0, 0, 8, 0) };
        var no = new Button { Content = "No", Width = 90, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right };
        yes.Click += (_, _) => dialog.Close(true);
        no.Click += (_, _) => dialog.Close(false);
        dialog.Content = new StackPanel
        {
            Margin = new Avalonia.Thickness(18),
            Spacing = 14,
            Children =
            {
                new TextBlock { Text = message, TextWrapping = Avalonia.Media.TextWrapping.Wrap },
                new StackPanel
                {
                    Orientation = Avalonia.Layout.Orientation.Horizontal,
                    HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
                    Children = { yes, no }
                }
            }
        };
        return await dialog.ShowDialog<bool>(this);
    }

    private DownloadOptions? BuildOptions(out string? error)
    {
        error = null;
        var root = RootBox.Text?.Trim() ?? "";
        if (root.Length == 0) { error = "Select a client root folder first."; return null; }
        var mc = McVersionBox.Text?.Trim() ?? "";
        if (mc.Length == 0) { error = "Enter a Minecraft version first."; return null; }
        var loader = Loaders.Normalize(LoaderCombo.SelectedItem?.ToString() ?? Loaders.Fabric);

        var options = new DownloadOptions
        {
            McVersion = mc,
            Loader = loader,
            ClientRoot = root,
            DownloadMods = ChkMods.IsChecked == true,
            DownloadResourcepacks = ChkResourcepacks.IsChecked == true,
            DownloadShaders = ChkShaders.IsChecked == true,
            CleanMods = ChkCleanMods.IsChecked == true,
            CleanResourcepacks = ChkCleanResourcepacks.IsChecked == true,
            CleanShaders = ChkCleanShaders.IsChecked == true,
            WithDeps = ChkDeps.IsChecked == true,
            ReleasesOnly = ChkReleases.IsChecked == true,
            AutoRebuild = ChkAutoRebuild.IsChecked == true,
            AutoRebuildDownloads = _autoRebuildDownloads,
            AutoRebuildMode = _autoRebuildMode
        };

        switch (_activeTab)
        {
            case "Collection":
                options.SourceKind = SourceKind.Collection;
                options.SourceInput = CollectionBox.Text?.Trim() ?? "";
                if (InputParser.ParseCollectionId(options.SourceInput) == null)
                {
                    error = "Enter a Modrinth collection link or id first.";
                    return null;
                }
                break;
            case "List":
                options.SourceKind = SourceKind.List;
                options.SourceInput = ListTextBox.Text ?? "";
                if (InputParser.ParseModrinthList(options.SourceInput).Count == 0)
                {
                    error = "Enter at least one mod in the list first.";
                    return null;
                }
                break;
            case "Modpack":
                options.SourceKind = SourceKind.Modpack;
                options.SourceInput = ReadUrlOrPath(ModpackBox.Text) ?? "";
                if (InputParser.ParseModpackLink(options.SourceInput) == null)
                {
                    error = "Enter a Modrinth modpack link first.";
                    return null;
                }
                break;
            case "Excel":
                options.SourceKind = SourceKind.Excel;
                options.SourceInput = ExcelBox.Text?.Trim().Trim('"') ?? "";
                if (!File.Exists(options.SourceInput))
                {
                    error = "Choose an existing .xlsx file first.";
                    return null;
                }
                break;
            case "Google Sheet":
                options.SourceKind = SourceKind.GoogleSheet;
                options.SourceInput = ReadUrlOrPath(SheetBox.Text) ?? "";
                if (InputParser.ParseGoogleSheetExportUrl(options.SourceInput) == null)
                {
                    error = "Enter a Google Sheets link first.";
                    return null;
                }
                break;
        }
        return options;
    }
}
