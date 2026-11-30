using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using TtsManager.Models;
using TtsManager.Services;

namespace TtsManager.ViewModels
{
    public sealed class RelayCommand : ICommand
    {
        private readonly Func<object?, Task>? _asyncExecute;
        private readonly Action<object?>? _syncExecute;
        private readonly Func<object?, bool>? _canExecute;

        public RelayCommand(Action<object?> execute, Func<object?, bool>? canExecute = null)
        {
            _syncExecute = execute;
            _canExecute = canExecute;
        }

        public RelayCommand(Func<object?, Task> asyncExecute, Func<object?, bool>? canExecute = null)
        {
            _asyncExecute = asyncExecute;
            _canExecute = canExecute;
        }

        public bool CanExecute(object? parameter) => _canExecute?.Invoke(parameter) ?? true;

        public async void Execute(object? parameter)
        {
            if (!CanExecute(parameter)) return;
            if (_syncExecute != null)
            {
                _syncExecute(parameter);
            }
            else if (_asyncExecute != null)
            {
                await _asyncExecute(parameter);
            }
        }

        public event EventHandler? CanExecuteChanged
        {
            add => CommandManager.RequerySuggested += value;
            remove => CommandManager.RequerySuggested -= value;
        }
    }

    public sealed class PackRowViewModel : INotifyPropertyChanged
    {
        private static readonly ConcurrentDictionary<string, BitmapImage?> ThumbCache =
            new ConcurrentDictionary<string, BitmapImage?>(StringComparer.OrdinalIgnoreCase);

        private BitmapImage? _thumbnail;
        private bool _thumbRequested;

        public PackItem Model { get; }

        public PackRowViewModel(PackItem model)
        {
            Model = model;
            Model.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(PackItem.IsSelected))
                {
                    OnPropertyChanged(nameof(IsSelected));
                }
            };
        }

        public bool IsSelected
        {
            get => Model.IsSelected;
            set
            {
                if (Model.IsSelected != value)
                {
                    Model.IsSelected = value;
                    OnPropertyChanged();
                }
            }
        }

        public string DisplayName => Model.DisplayName;
        public string FileName => Model.FileName;
        public string JsonSizeLabel => Model.JsonSizeLabel;
        public string StatusBadgeText => Model.StatusBadgeText;
        public string CategoryLabel => Model.CategoryLabel;
        public bool HasMissing => Model.HasMissing;
        public bool NeedsLinkOrRescue => Model.NeedsLinkOrRescue;
        public bool IsComplete => Model.IsComplete;
        public int MissingCount => Model.MissingCount;
        public int OldCdnCount => Model.OldCdnCount;
        public int RescuableLegacyCacheCount => Model.RescuableLegacyCacheCount;
        public int CachedCount => Model.CachedCount;
        public int TotalAssetCount => Model.TotalAssetCount;
        public string CachedBytesLabel => PackItem.FormatBytes(Model.TotalCachedBytes);

        public BitmapImage? Thumbnail
        {
            get
            {
                if (!_thumbRequested)
                {
                    _thumbRequested = true;
                    LoadThumbnailAsync();
                }
                return _thumbnail;
            }
        }

        private void LoadThumbnailAsync()
        {
            string? cover = Model.CoverPath;
            if (string.IsNullOrEmpty(cover) || !File.Exists(cover)) return;

            if (ThumbCache.TryGetValue(cover, out var cached))
            {
                _thumbnail = cached;
                return;
            }

            var dispatcher = Application.Current?.Dispatcher;
            Task.Run(() =>
            {
                try
                {
                    var bmp = new BitmapImage();
                    bmp.BeginInit();
                    bmp.CacheOption = BitmapCacheOption.OnLoad;
                    bmp.DecodePixelWidth = 88;
                    bmp.UriSource = new Uri(cover, UriKind.Absolute);
                    bmp.EndInit();
                    bmp.Freeze();
                    ThumbCache[cover] = bmp;
                    dispatcher?.BeginInvoke(DispatcherPriority.Background, new Action(() =>
                    {
                        _thumbnail = bmp;
                        OnPropertyChanged(nameof(Thumbnail));
                    }));
                }
                catch
                {
                    ThumbCache[cover] = null;
                }
            });
        }

        public event PropertyChangedEventHandler? PropertyChanged;
        private void OnPropertyChanged([CallerMemberName] string? name = null) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    public sealed class MainViewModel : INotifyPropertyChanged
    {
        private readonly IndexCacheService _indexService = new IndexCacheService();
        private AppSettings _settings;
        private List<PackItem> _allPacks = new List<PackItem>();
        private Dictionary<string, List<CachedFileEntry>> _cacheIndex = new Dictionary<string, List<CachedFileEntry>>(StringComparer.OrdinalIgnoreCase);
        private List<CachedFileEntry> _allCacheFiles = new List<CachedFileEntry>();

        private PackCategory _activeCategory = PackCategory.Workshop;
        private string _activeFilter = "All"; // All | Missing | LinkOrRescue | Complete
        private string _searchText = string.Empty;
        private PackRowViewModel? _selectedPack;
        private bool _isBusy;
        private string _taskTitle = "就绪";
        private string _taskDetail = string.Empty;
        private int _taskCurrent;
        private int _taskTotal = 100;
        private bool _isTaskIndeterminate;
        private CancellationTokenSource? _activeCts;
        private string _connectivitySummary = "未测试";
        private bool _isOrphanDrawerOpen;
        private string _orphanSummary = string.Empty;
        private bool _isCandidateDrawerOpen;
        private bool _isLogExpanded;

        public MainViewModel(bool autoInitialize = true)
        {
            _settings = DirectoryDetector.LoadOrInitializeSettings();

            RefreshCommand = new RelayCommand(_ => RefreshScanAsync());
            DetectDirsCommand = new RelayCommand(_ => OpenCandidateDirsAsync());
            ChangeModsDirCommand = new RelayCommand(_ => ChangeModsDirAsync());
            ChangeSavesDirCommand = new RelayCommand(_ => ChangeSavesDirAsync());
            TidyBackupsCommand = new RelayCommand(_ => TidyStrayBackupsAsync());
            TestProxyCommand = new RelayCommand(_ => TestConnectivityAsync());
            CancelTaskCommand = new RelayCommand(_ => _activeCts?.Cancel(), _ => IsBusy);

            SetCategoryCommand = new RelayCommand(p =>
            {
                if (p is string s && Enum.TryParse<PackCategory>(s, out var cat))
                {
                    ActiveCategory = cat;
                }
            });
            SetFilterCommand = new RelayCommand(p =>
            {
                if (p is string f) ActiveFilter = f;
            });

            SelectAllVisibleCommand = new RelayCommand(_ => SetAllVisibleSelection(true));
            ClearSelectionCommand = new RelayCommand(_ => SetAllVisibleSelection(false));

            ImportArchiveCommand = new RelayCommand(_ => PickAndImportArchiveAsync());
            UndoImportCommand = new RelayCommand(_ => UndoLastImportAsync(), _ => HasPendingUndo && !IsBusy);
            ScanOrphansCommand = new RelayCommand(_ => OpenOrphanScannerAsync(), _ => !IsBusy);

            BatchDownloadCommand = new RelayCommand(_ => DownloadPacksAsync(GetTargetPacksForBatch()), _ => !IsBusy);
            BatchFixCdnCommand = new RelayCommand(_ => FixCdnPacksAsync(GetTargetPacksForBatch()), _ => !IsBusy);
            BatchExportCommand = new RelayCommand(_ => BatchExportPacksAsync(GetTargetPacksForBatch()), _ => !IsBusy);
            BatchArchiveCommand = new RelayCommand(_ => BatchArchiveOrRestoreAsync(GetTargetPacksForBatch()), _ => !IsBusy);

            DownloadSelectedCommand = new RelayCommand(_ =>
            {
                if (SelectedPack != null) return DownloadPacksAsync(new[] { SelectedPack.Model });
                return Task.CompletedTask;
            }, _ => SelectedPack != null && !IsBusy);

            FixCdnSelectedCommand = new RelayCommand(_ =>
            {
                if (SelectedPack != null) return FixCdnPacksAsync(new[] { SelectedPack.Model });
                return Task.CompletedTask;
            }, _ => SelectedPack != null && !IsBusy);

            ExportZipSelectedCommand = new RelayCommand(_ =>
            {
                if (SelectedPack != null) return ExportSinglePackZipAsync(SelectedPack.Model);
                return Task.CompletedTask;
            }, _ => SelectedPack != null && !IsBusy);

            ExportFolderSelectedCommand = new RelayCommand(_ =>
            {
                if (SelectedPack != null) return ExportSinglePackFolderAsync(SelectedPack.Model);
                return Task.CompletedTask;
            }, _ => SelectedPack != null && !IsBusy);

            ShareSelectedCommand = new RelayCommand(p =>
            {
                if (SelectedPack != null && p is string s && Enum.TryParse<ShareTarget>(s, out var t))
                    return SharePackAsync(SelectedPack.Model, t);
                return Task.CompletedTask;
            }, _ => SelectedPack != null && !IsBusy);

            CopyShareCaptionCommand = new RelayCommand(_ =>
            {
                if (SelectedPack == null) return;
                string zipName = PackageShareService.SanitizeFileName(SelectedPack.DisplayName) + ".zip";
                string text = PackageShareService.BuildGroupShareCaption(SelectedPack.Model, zipName);
                if (ShellInterop.TrySetClipboardText(text, out string? err))
                    AppendLog("已复制发群文案到剪贴板。");
                else
                    AppendLog($"复制发群文案失败: {err}");
            }, _ => SelectedPack != null);

            ArchiveOrRestoreSelectedCommand = new RelayCommand(_ =>
            {
                if (SelectedPack != null) return BatchArchiveOrRestoreAsync(new[] { SelectedPack.Model });
                return Task.CompletedTask;
            }, _ => SelectedPack != null && !IsBusy);

            RefreshOldCacheSelectedCommand = new RelayCommand(_ =>
            {
                if (SelectedPack != null) return CleanRefreshableOldCacheAsync(SelectedPack.Model);
                return Task.CompletedTask;
            }, _ => SelectedPack != null && !IsBusy);

            LocateSelectedCommand = new RelayCommand(_ =>
            {
                if (SelectedPack != null) ShellInterop.OpenInExplorerSelect(SelectedPack.Model.JsonPath);
            }, _ => SelectedPack != null);

            SmartDeleteSelectedCommand = new RelayCommand(_ =>
            {
                if (SelectedPack != null) return SmartDeletePackAsync(SelectedPack.Model);
                return Task.CompletedTask;
            }, _ => SelectedPack != null && !IsBusy);

            CloseOrphanDrawerCommand = new RelayCommand(_ => IsOrphanDrawerOpen = false);
            SelectAllOrphansCommand = new RelayCommand(_ =>
            {
                foreach (var o in OrphanItems) o.IsSelected = true;
                RefreshOrphanListUi();
            });
            ClearOrphansCommand = new RelayCommand(_ =>
            {
                foreach (var o in OrphanItems) o.IsSelected = false;
                RefreshOrphanListUi();
            });
            ExportOrphanReportCommand = new RelayCommand(_ => ExportOrphanReportAsync());
            RecycleSelectedOrphansCommand = new RelayCommand(_ => RecycleSelectedOrphansAsync(), _ => !IsBusy);

            CloseCandidateDrawerCommand = new RelayCommand(_ => IsCandidateDrawerOpen = false);
            UseCandidateDirCommand = new RelayCommand(p =>
            {
                if (p is CandidateModsDir cand)
                {
                    ModsDirectory = cand.Path;
                    IsCandidateDrawerOpen = false;
                    _ = RefreshScanAsync();
                }
            });
            OpenCandidateDirCommand = new RelayCommand(p =>
            {
                if (p is CandidateModsDir cand) ShellInterop.OpenFolder(cand.Path);
            });
            ToggleLogCommand = new RelayCommand(_ => IsLogExpanded = !IsLogExpanded);

            if (autoInitialize && DirectoryDetector.IsValidModsDirectory(_settings.ModsDirectory))
            {
                _ = RefreshScanAsync();
            }
        }

        public ObservableCollection<PackRowViewModel> VisiblePacks { get; } = new ObservableCollection<PackRowViewModel>();
        public ObservableCollection<string> SelectedIssueUrls { get; } = new ObservableCollection<string>();
        public ObservableCollection<string> ActivityLogs { get; } = new ObservableCollection<string>();
        public ObservableCollection<OrphanEntry> OrphanItems { get; } = new ObservableCollection<OrphanEntry>();
        public ObservableCollection<CandidateModsDir> CandidateDirectories { get; } = new ObservableCollection<CandidateModsDir>();

        public string ModsDirectory
        {
            get => _settings.ModsDirectory;
            set
            {
                if (_settings.ModsDirectory != value)
                {
                    _settings.ModsDirectory = value;
                    DirectoryDetector.SaveSettings(_settings);
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(HasPendingUndo));
                }
            }
        }

        public string SavesDirectory
        {
            get => _settings.SavesDirectory;
            set
            {
                if (_settings.SavesDirectory != value)
                {
                    _settings.SavesDirectory = value;
                    DirectoryDetector.SaveSettings(_settings);
                    OnPropertyChanged();
                }
            }
        }

        public ProxyMode ProxyMode
        {
            get => _settings.ProxyMode;
            set
            {
                if (_settings.ProxyMode != value)
                {
                    _settings.ProxyMode = value;
                    DirectoryDetector.SaveSettings(_settings);
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(IsAutoProxy));
                    OnPropertyChanged(nameof(IsManualProxy));
                    OnPropertyChanged(nameof(IsDirectProxy));
                }
            }
        }

        public bool IsAutoProxy
        {
            get => _settings.ProxyMode == ProxyMode.Auto;
            set { if (value) ProxyMode = ProxyMode.Auto; }
        }

        public bool IsManualProxy
        {
            get => _settings.ProxyMode == ProxyMode.Manual;
            set { if (value) ProxyMode = ProxyMode.Manual; }
        }

        public bool IsDirectProxy
        {
            get => _settings.ProxyMode == ProxyMode.Direct;
            set { if (value) ProxyMode = ProxyMode.Direct; }
        }

        public string ManualProxy
        {
            get => _settings.ManualProxy;
            set
            {
                if (_settings.ManualProxy != value)
                {
                    _settings.ManualProxy = value;
                    DirectoryDetector.SaveSettings(_settings);
                    OnPropertyChanged();
                }
            }
        }

        public int Concurrency
        {
            get => _settings.Concurrency;
            set
            {
                int clamped = Math.Clamp(value, 1, 32);
                if (_settings.Concurrency != clamped)
                {
                    _settings.Concurrency = clamped;
                    DirectoryDetector.SaveSettings(_settings);
                    OnPropertyChanged();
                }
            }
        }

        public PackCategory ActiveCategory
        {
            get => _activeCategory;
            set
            {
                if (_activeCategory != value)
                {
                    _activeCategory = value;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(IsWorkshopTab));
                    OnPropertyChanged(nameof(IsSavesTab));
                    OnPropertyChanged(nameof(IsSavedObjectsTab));
                    OnPropertyChanged(nameof(IsArchivedTab));
                    OnPropertyChanged(nameof(ArchiveButtonText));
                    ApplyFilter();
                }
            }
        }

        public bool IsWorkshopTab => ActiveCategory == PackCategory.Workshop;
        public bool IsSavesTab => ActiveCategory == PackCategory.Saves;
        public bool IsSavedObjectsTab => ActiveCategory == PackCategory.SavedObjects;
        public bool IsArchivedTab => ActiveCategory == PackCategory.Archived;
        public string ArchiveButtonText => IsArchivedTab ? "恢复原目录" : "暂存归档";

        public string ActiveFilter
        {
            get => _activeFilter;
            set
            {
                if (_activeFilter != value)
                {
                    _activeFilter = value;
                    OnPropertyChanged();
                    ApplyFilter();
                }
            }
        }

        public string SearchText
        {
            get => _searchText;
            set
            {
                if (_searchText != value)
                {
                    _searchText = value;
                    OnPropertyChanged();
                    ApplyFilter();
                }
            }
        }

        public PackRowViewModel? SelectedPack
        {
            get => _selectedPack;
            set
            {
                if (_selectedPack != value)
                {
                    _selectedPack = value;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(HasSelectedPack));
                    OnPropertyChanged(nameof(SelectedCoverBitmap));
                    OnPropertyChanged(nameof(SelectedSummaryText));
                    OnPropertyChanged(nameof(SelectedArchiveActionLabel));
                    PopulateSelectedIssues();
                    CommandManager.InvalidateRequerySuggested();
                }
            }
        }

        public bool HasSelectedPack => SelectedPack != null;
        public string SelectedArchiveActionLabel => SelectedPack?.Model.Category == PackCategory.Archived ? "恢复到原目录" : "暂存归档";

        public BitmapImage? SelectedCoverBitmap
        {
            get
            {
                string? p = SelectedPack?.Model.CoverPath;
                if (string.IsNullOrEmpty(p) || !File.Exists(p)) return null;
                try
                {
                    var bmp = new BitmapImage();
                    bmp.BeginInit();
                    bmp.CacheOption = BitmapCacheOption.OnLoad;
                    bmp.DecodePixelWidth = 320;
                    bmp.UriSource = new Uri(p, UriKind.Absolute);
                    bmp.EndInit();
                    bmp.Freeze();
                    return bmp;
                }
                catch
                {
                    return null;
                }
            }
        }

        public string SelectedSummaryText
        {
            get
            {
                if (SelectedPack == null) return "请在左侧选择一个图包或存档查看详情。";
                var m = SelectedPack.Model;
                return $"路径：{m.JsonPath}\n" +
                       $"类别：{m.CategoryLabel}  |  JSON大小：{m.JsonSizeLabel}  |  模式：{(string.IsNullOrEmpty(m.GameMode) ? "-" : m.GameMode)}\n" +
                       $"资源引用：{m.TotalAssetCount} 个  |  已缓存：{m.CachedCount} 个（{PackItem.FormatBytes(m.TotalCachedBytes)}）\n" +
                       $"缺失：{m.MissingCount} 个  |  旧版CDN：{m.OldCdnCount} 处  |  可复用旧缓存：{m.RescuableLegacyCacheCount} 个  |  第三方域名：{m.ThirdPartyCount} 个";
            }
        }

        public bool IsBusy
        {
            get => _isBusy;
            set
            {
                if (_isBusy != value)
                {
                    _isBusy = value;
                    OnPropertyChanged();
                    CommandManager.InvalidateRequerySuggested();
                }
            }
        }

        public string TaskTitle { get => _taskTitle; set { _taskTitle = value; OnPropertyChanged(); } }
        public string TaskDetail { get => _taskDetail; set { _taskDetail = value; OnPropertyChanged(); } }
        public int TaskCurrent { get => _taskCurrent; set { _taskCurrent = value; OnPropertyChanged(); } }
        public int TaskTotal { get => _taskTotal; set { _taskTotal = value; OnPropertyChanged(); } }
        public bool IsTaskIndeterminate { get => _isTaskIndeterminate; set { _isTaskIndeterminate = value; OnPropertyChanged(); } }
        public string ConnectivitySummary { get => _connectivitySummary; set { _connectivitySummary = value; OnPropertyChanged(); } }
        public bool IsOrphanDrawerOpen { get => _isOrphanDrawerOpen; set { _isOrphanDrawerOpen = value; OnPropertyChanged(); } }
        public string OrphanSummary { get => _orphanSummary; set { _orphanSummary = value; OnPropertyChanged(); } }
        public bool IsCandidateDrawerOpen { get => _isCandidateDrawerOpen; set { _isCandidateDrawerOpen = value; OnPropertyChanged(); } }
        public bool IsLogExpanded { get => _isLogExpanded; set { _isLogExpanded = value; OnPropertyChanged(); } }
        public bool HasPendingUndo => PackageShareService.HasPendingUndo(ModsDirectory);

        public int WorkshopCount => _allPacks.Count(p => p.Category == PackCategory.Workshop);
        public int SavesCount => _allPacks.Count(p => p.Category == PackCategory.Saves);
        public int SavedObjectsCount => _allPacks.Count(p => p.Category == PackCategory.SavedObjects);
        public int ArchivedCount => _allPacks.Count(p => p.Category == PackCategory.Archived);
        public string StatsBanner => $"缓存总文件：{_allCacheFiles.Count} 个 ({PackItem.FormatBytes(_allCacheFiles.Sum(f => f.SizeBytes))})  ·  当前筛选显示：{VisiblePacks.Count} 项  ·  已勾选：{VisiblePacks.Count(v => v.IsSelected)} 项";

        public ICommand RefreshCommand { get; }
        public ICommand DetectDirsCommand { get; }
        public ICommand ChangeModsDirCommand { get; }
        public ICommand ChangeSavesDirCommand { get; }
        public ICommand TidyBackupsCommand { get; }
        public ICommand TestProxyCommand { get; }
        public ICommand CancelTaskCommand { get; }
        public ICommand SetCategoryCommand { get; }
        public ICommand SetFilterCommand { get; }
        public ICommand SelectAllVisibleCommand { get; }
        public ICommand ClearSelectionCommand { get; }
        public ICommand ImportArchiveCommand { get; }
        public ICommand UndoImportCommand { get; }
        public ICommand ScanOrphansCommand { get; }
        public ICommand BatchDownloadCommand { get; }
        public ICommand BatchFixCdnCommand { get; }
        public ICommand BatchExportCommand { get; }
        public ICommand BatchArchiveCommand { get; }
        public ICommand DownloadSelectedCommand { get; }
        public ICommand FixCdnSelectedCommand { get; }
        public ICommand ExportZipSelectedCommand { get; }
        public ICommand ExportFolderSelectedCommand { get; }
        public ICommand ShareSelectedCommand { get; }
        public ICommand CopyShareCaptionCommand { get; }
        public ICommand ArchiveOrRestoreSelectedCommand { get; }
        public ICommand RefreshOldCacheSelectedCommand { get; }
        public ICommand LocateSelectedCommand { get; }
        public ICommand SmartDeleteSelectedCommand { get; }
        public ICommand CloseOrphanDrawerCommand { get; }
        public ICommand SelectAllOrphansCommand { get; }
        public ICommand ClearOrphansCommand { get; }
        public ICommand ExportOrphanReportCommand { get; }
        public ICommand RecycleSelectedOrphansCommand { get; }
        public ICommand CloseCandidateDrawerCommand { get; }
        public ICommand UseCandidateDirCommand { get; }
        public ICommand OpenCandidateDirCommand { get; }
        public ICommand ToggleLogCommand { get; }

        public async Task RefreshScanAsync()
        {
            if (!DirectoryDetector.IsValidModsDirectory(ModsDirectory))
            {
                AppendLog("Mods 目录未设置或无效，请点击「自动检测」或「更改 Mods」。");
                return;
            }

            await RunBackgroundTaskAsync("正在扫描图包与缓存", async (progress, ct) =>
            {
                var scan = await _indexService.ScanAllAsync(ModsDirectory, SavesDirectory, progress, ct);
                _allPacks = scan.Packs;
                _cacheIndex = scan.CacheIndex;
                _allCacheFiles = scan.AllCacheFiles;

                string? prevPath = SelectedPack?.Model.JsonPath;
                ApplyFilter();
                if (!string.IsNullOrEmpty(prevPath))
                {
                    SelectedPack = VisiblePacks.FirstOrDefault(v => v.Model.JsonPath.Equals(prevPath, StringComparison.OrdinalIgnoreCase))
                                   ?? VisiblePacks.FirstOrDefault();
                }
                else
                {
                    SelectedPack = VisiblePacks.FirstOrDefault();
                }

                NotifyCountsChanged();
                AppendLog($"扫描完成：{scan.Packs.Count} 个项目（命中增量索引 {scan.CacheHits}，新解析 {scan.CacheMisses}，耗时 {scan.ElapsedMs} ms）。");
            });
        }

        private async Task OpenCandidateDirsAsync()
        {
            await RunBackgroundTaskAsync("正在扫描系统中的 TTS 目录", async (_, _) =>
            {
                var cands = await Task.Run(() => DirectoryDetector.DetectCandidateModsDirectories());
                CandidateDirectories.Clear();
                foreach (var c in cands) CandidateDirectories.Add(c);
                IsCandidateDrawerOpen = true;
                AppendLog($"共检测到 {cands.Count} 个候选 TTS Mods 目录。");
            }, indeterminate: true);
        }

        private Task ChangeModsDirAsync()
        {
            string? picked = ShellInterop.PickFolderDialog("请选择 Tabletop Simulator 的 Mods 文件夹", ModsDirectory);
            if (!string.IsNullOrEmpty(picked))
            {
                if (!DirectoryDetector.IsValidModsDirectory(picked))
                {
                    MessageBox.Show("所选目录不是可识别的 TTS Mods 目录（需包含 Workshop、Images 或 Models 文件夹）。", "目录无效", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return Task.CompletedTask;
                }
                ModsDirectory = picked;
                return RefreshScanAsync();
            }
            return Task.CompletedTask;
        }

        private Task ChangeSavesDirAsync()
        {
            string? picked = ShellInterop.PickFolderDialog("请选择 Tabletop Simulator 的 Saves 文件夹", SavesDirectory);
            if (!string.IsNullOrEmpty(picked))
            {
                SavesDirectory = picked;
                return RefreshScanAsync();
            }
            return Task.CompletedTask;
        }

        private async Task TidyStrayBackupsAsync()
        {
            if (!DirectoryDetector.IsValidModsDirectory(ModsDirectory)) return;
            await RunBackgroundTaskAsync("整理遗留备份文件", async (_, _) =>
            {
                int moved = await Task.Run(() => CdnFixerService.TidyStrayBackups(ModsDirectory));
                AppendLog(moved > 0
                    ? $"已将 Workshop 目录下 {moved} 个遗留 .tts-tool-bak 备份移入独立备份文件夹。"
                    : "Workshop 目录下没有遗留的 .tts-tool-bak 备份文件。");
            }, indeterminate: true);
        }

        private async Task TestConnectivityAsync()
        {
            ConnectivitySummary = "测试中…";
            var results = await DownloadService.TestConnectivityAsync(_settings);
            ConnectivitySummary = string.Join("  |  ", results.Select(r => $"{r.Name}: {r.Message}"));
            AppendLog($"连通性检测：{ConnectivitySummary}");
        }

        public async Task HandleDroppedFilesAsync(string[] files)
        {
            var supported = files.Where(f =>
                f.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ||
                f.EndsWith(".rar", StringComparison.OrdinalIgnoreCase) ||
                f.EndsWith(".ttsmod", StringComparison.OrdinalIgnoreCase)).ToList();

            if (supported.Count == 0)
            {
                AppendLog("仅支持拖入 .zip / .rar / .ttsmod 格式的图包。");
                return;
            }

            foreach (string file in supported)
            {
                await ImportSingleArchiveAsync(file);
            }
            await RefreshScanAsync();
        }

        private async Task PickAndImportArchiveAsync()
        {
            string? file = ShellInterop.PickOpenArchiveDialog();
            if (string.IsNullOrEmpty(file)) return;
            await ImportSingleArchiveAsync(file);
            await RefreshScanAsync();
        }

        private async Task ImportSingleArchiveAsync(string archivePath)
        {
            if (!DirectoryDetector.IsValidModsDirectory(ModsDirectory))
            {
                MessageBox.Show("请先设置有效的 Mods 目录。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            await RunBackgroundTaskAsync($"导入 {Path.GetFileName(archivePath)}", async (progress, ct) =>
            {
                var res = await PackageShareService.ImportArchiveAsync(archivePath, ModsDirectory, SavesDirectory, progress, ct);
                OnPropertyChanged(nameof(HasPendingUndo));
                AppendLog($"导入完成：写入 {res.WrittenFiles} 个文件，覆盖 {res.OverwrittenFiles} 个同名文件（可点击「撤销上次导入」回退）。");
            });
        }

        private async Task UndoLastImportAsync()
        {
            var confirm = MessageBox.Show("确定撤销最近一次导入吗？将删除新写入的文件并还原被覆盖的旧文件。", "撤销导入", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (confirm != MessageBoxResult.Yes) return;

            await RunBackgroundTaskAsync("正在撤销上次导入", async (_, ct) =>
            {
                var (removed, restored) = await PackageShareService.UndoLastImportAsync(ModsDirectory, ct);
                OnPropertyChanged(nameof(HasPendingUndo));
                AppendLog($"撤销完成：移除新文件 {removed} 个，还原被覆盖文件 {restored} 个。");
            }, indeterminate: true);
            await RefreshScanAsync();
        }

        private async Task DownloadPacksAsync(IReadOnlyList<PackItem> packs)
        {
            if (packs.Count == 0)
            {
                AppendLog("请先选择或勾选至少一个图包。");
                return;
            }

            int thirdParty = packs.Sum(p => p.Assets.Count(a => !a.IsCached && a.IsThirdPartyDomain));
            if (thirdParty > 0)
            {
                AppendLog($"提示：本次待下载资源中包含 {thirdParty} 项第三方非 Steam 域名链接，将并发尝试拉取并自动拦截 HTML 错误页。");
            }

            await RunBackgroundTaskAsync($"并发补全缺失资源 ({packs.Count} 个项目)", async (progress, ct) =>
            {
                var sum = await DownloadService.DownloadMissingAsync(packs, ModsDirectory, _cacheIndex, _settings, progress, ct);
                AppendLog($"补全完成：总计 {sum.Total} 项，成功 {sum.Succeeded}（其中本地旧缓存直接复用 {sum.RescuedFromLegacyCache}），失败 {sum.Failed}，拦截错误页 {sum.SkippedInvalid}。");
                foreach (string f in sum.FailureMessages.Take(8))
                {
                    AppendLog("  失败详情: " + f);
                }
            });
            await RefreshScanAsync();
        }

        private async Task FixCdnPacksAsync(IReadOnlyList<PackItem> packs)
        {
            if (packs.Count == 0)
            {
                AppendLog("请先选择或勾选至少一个图包。");
                return;
            }

            await RunBackgroundTaskAsync($"修复旧版链接并映射本地缓存 ({packs.Count} 个项目)", async (progress, ct) =>
            {
                int totalUrls = 0;
                int totalRescued = 0;
                int totalHardLinks = 0;

                for (int i = 0; i < packs.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var p = packs[i];
                    progress.Report(new TaskProgressInfo
                    {
                        Title = "修复旧版链接并映射缓存",
                        Current = i + 1,
                        Total = packs.Count,
                        Detail = p.DisplayName
                    });
                    var res = await CdnFixerService.FixPackAsync(p, ModsDirectory, _cacheIndex, ct);
                    totalUrls += res.RewrittenUrls;
                    totalRescued += res.RescuedCacheFiles;
                    totalHardLinks += res.HardLinkedCount;
                }

                AppendLog($"修复完成：改写旧 CDN 链接 {totalUrls} 处（原文件已备份至 链接修复备份），自动复用映射本地旧缓存 {totalRescued} 个（其中零空间硬链接 {totalHardLinks} 个）。");
            });
            await RefreshScanAsync();
        }

        private async Task ExportSinglePackZipAsync(PackItem pack)
        {
            string? outDir = ShellInterop.PickFolderDialog("选择图包 ZIP 导出目录");
            if (string.IsNullOrEmpty(outDir)) return;

            string zipPath = Path.Combine(outDir, PackageShareService.SanitizeFileName(pack.DisplayName) + ".zip");
            await RunBackgroundTaskAsync($"导出 {pack.DisplayName}", async (progress, ct) =>
            {
                var res = await PackageShareService.ExportPackAsync(pack, zipPath, ModsDirectory, SavesDirectory, progress, ct);
                AppendLog($"导出完成：{res.OutputPath}（素材 {res.BundledAssetFiles} 个，压缩包 {PackItem.FormatBytes(res.OutputSizeBytes)}，未缓存 {res.UncachedRemoteCount}）。");
                ShellInterop.OpenInExplorerSelect(res.OutputPath);
            });
        }

        private async Task ExportSinglePackFolderAsync(PackItem pack)
        {
            string? outDir = ShellInterop.PickFolderDialog("选择直接复制导出的目标文件夹");
            if (string.IsNullOrEmpty(outDir)) return;

            string target = Path.Combine(outDir, PackageShareService.SanitizeFileName(pack.DisplayName));
            await RunBackgroundTaskAsync($"复制导出 {pack.DisplayName}", async (progress, ct) =>
            {
                var res = await PackageShareService.ExportFolderCopyAsync(pack, target, ModsDirectory, SavesDirectory, progress, ct);
                AppendLog($"文件夹导出完成：{res.OutputPath}（素材 {res.BundledAssetFiles} 个，总计 {PackItem.FormatBytes(res.OutputSizeBytes)}）。");
                ShellInterop.OpenFolder(res.OutputPath);
            });
        }

        private async Task BatchExportPacksAsync(IReadOnlyList<PackItem> packs)
        {
            if (packs.Count == 0)
            {
                AppendLog("请先勾选要批量导出的图包。");
                return;
            }
            string? outDir = ShellInterop.PickFolderDialog($"选择批量导出目录（共 {packs.Count} 个项目）");
            if (string.IsNullOrEmpty(outDir)) return;

            await RunBackgroundTaskAsync($"批量极速导出 ({packs.Count} 个项目)", async (progress, ct) =>
            {
                int ok = 0;
                for (int i = 0; i < packs.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var p = packs[i];
                    string zipPath = Path.Combine(outDir, PackageShareService.SanitizeFileName(p.DisplayName) + ".zip");
                    await PackageShareService.ExportPackAsync(p, zipPath, ModsDirectory, SavesDirectory, progress, ct);
                    ok++;
                }
                AppendLog($"批量导出完成：成功 {ok}/{packs.Count} 个压缩包，输出目录：{outDir}");
                ShellInterop.OpenFolder(outDir);
            });
        }

        private async Task SharePackAsync(PackItem pack, ShareTarget target)
        {
            await RunBackgroundTaskAsync($"一键分享 {pack.DisplayName}", async (progress, ct) =>
            {
                var res = await PackageShareService.SharePackAsync(pack, target, ModsDirectory, SavesDirectory, progress, ct);
                AppendLog(res.StatusMessage);
            });
        }

        private async Task BatchArchiveOrRestoreAsync(IReadOnlyList<PackItem> packs)
        {
            if (packs.Count == 0)
            {
                AppendLog("请先选择或勾选至少一个项目。");
                return;
            }

            bool restoring = IsArchivedTab || packs.All(p => p.Category == PackCategory.Archived);
            await RunBackgroundTaskAsync(restoring ? "正在恢复暂存项目" : "正在暂存归档项目", async (_, ct) =>
            {
                if (restoring)
                {
                    int n = await CacheMaintenanceService.RestoreArchivedPacksAsync(packs, ModsDirectory, SavesDirectory, ct);
                    AppendLog($"已从暂存归档恢复 {n} 个项目到原目录。");
                }
                else
                {
                    int n = await CacheMaintenanceService.ArchivePacksAsync(packs, ModsDirectory, SavesDirectory, ct);
                    AppendLog($"已将 {n} 个项目移入暂存归档（缓存素材仍受保护不会被误删）。");
                }
            }, indeterminate: true);
            await RefreshScanAsync();
        }

        private async Task CleanRefreshableOldCacheAsync(PackItem pack)
        {
            await RunBackgroundTaskAsync($"检测可刷新旧缓存 ({pack.DisplayName})", async (progress, ct) =>
            {
                var plan = await CacheMaintenanceService.AnalyzeRefreshableOldCacheAsync(pack, _settings, progress, ct);
                if (plan.RefreshableFiles.Count == 0)
                {
                    AppendLog($"「{pack.DisplayName}」没有可安全清理的可重下旧缓存（已保留 {plan.PreservedDeadOrLocalCount} 个失效/本地文件）。");
                    return;
                }

                long bytes = plan.RefreshableFiles.Sum(f => f.SizeBytes);
                var ans = MessageBox.Show(
                    $"检测到 {plan.RefreshableFiles.Count} 个可重新下载的旧缓存文件（{PackItem.FormatBytes(bytes)}），将移入 Windows 回收站。\n" +
                    $"已自动保护 {plan.PreservedDeadOrLocalCount} 个网上已失效或本地自带文件。\n\n是否继续移入回收站？",
                    "清除可刷新旧缓存",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Question);

                if (ans == MessageBoxResult.Yes)
                {
                    var paths = plan.RefreshableFiles.Select(f => f.FullPath).ToList();
                    var (ok, fail) = await Task.Run(() => ShellInterop.SendToRecycleBinBatched(paths));
                    AppendLog($"已将 {ok} 个旧缓存移入回收站（释放 {PackItem.FormatBytes(bytes)}，失败 {fail}）。");
                }
            });
            await RefreshScanAsync();
        }

        private async Task SmartDeletePackAsync(PackItem pack)
        {
            DeleteAnalysis? analysis = null;
            await RunBackgroundTaskAsync($"分析独占引用 ({pack.DisplayName})", async (_, _) =>
            {
                analysis = await Task.Run(() => CacheMaintenanceService.AnalyzeDeletePack(pack, _allPacks));
            }, indeterminate: true);

            if (analysis == null) return;

            var confirm = MessageBox.Show(
                $"即将安全删除「{pack.DisplayName}」：\n" +
                $"• 删除：JSON 与封面 + 仅该包独占的缓存 {analysis.ExclusiveFiles.Count} 个（{PackItem.FormatBytes(analysis.ExclusiveBytes)}）\n" +
                $"• 保护保留：与其他图包/存档/暂存包共用的素材 {analysis.SharedFiles.Count} 个\n\n" +
                $"删除前会自动将以上内容打包备份到「TTS图包管家-备份\\删除备份」，解压即可还原。\n确定继续吗？",
                "智能安全删除",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);

            if (confirm != MessageBoxResult.Yes) return;

            await RunBackgroundTaskAsync($"备份并安全删除 {pack.DisplayName}", async (progress, ct) =>
            {
                string backupZip = await CacheMaintenanceService.ExecuteDeletePackAsync(analysis, ModsDirectory, SavesDirectory, progress, ct);
                AppendLog($"已安全删除「{pack.DisplayName}」，备份已保存至：{backupZip}");
            });
            await RefreshScanAsync();
        }

        private async Task OpenOrphanScannerAsync()
        {
            await RunBackgroundTaskAsync("正在全盘交叉扫描孤儿缓存", async (_, _) =>
            {
                var orphans = await Task.Run(() => CacheMaintenanceService.ScanOrphans(_allPacks, _allCacheFiles));
                OrphanItems.Clear();
                foreach (var o in orphans) OrphanItems.Add(o);
                long bytes = orphans.Sum(o => o.File.SizeBytes);
                OrphanSummary = $"扫描缓存 {_allCacheFiles.Count} 个：其中被工坊/存档/保存物品/暂存归档引用 {_allCacheFiles.Count - orphans.Count} 个，无用孤儿缓存 {orphans.Count} 个（共 {PackItem.FormatBytes(bytes)}）。";
                IsOrphanDrawerOpen = true;
                AppendLog(OrphanSummary);
            }, indeterminate: true);
        }

        private async Task ExportOrphanReportAsync()
        {
            string? dir = ShellInterop.PickFolderDialog("选择孤儿资源报告保存目录");
            if (string.IsNullOrEmpty(dir)) return;
            string outPath = Path.Combine(dir, "tts-orphan-report.txt");
            await Task.Run(() => CacheMaintenanceService.ExportOrphanReport(outPath, _allCacheFiles.Count, OrphanItems.ToList()));
            AppendLog($"已保存孤儿缓存清单：{outPath}");
            ShellInterop.OpenInExplorerSelect(outPath);
        }

        private async Task RecycleSelectedOrphansAsync()
        {
            var targets = OrphanItems.Where(o => o.IsSelected).Select(o => o.File.FullPath).ToList();
            if (targets.Count == 0)
            {
                MessageBox.Show("请先勾选要清理的文件。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            long bytes = OrphanItems.Where(o => o.IsSelected).Sum(o => o.File.SizeBytes);
            var confirm = MessageBox.Show(
                $"确定将这 {targets.Count} 个孤儿缓存文件（{PackItem.FormatBytes(bytes)}）批量移入 Windows 回收站吗？\n在回收站可随时还原。",
                "确认移入回收站",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);
            if (confirm != MessageBoxResult.Yes) return;

            await RunBackgroundTaskAsync($"批量移入回收站 ({targets.Count} 个文件)", async (_, _) =>
            {
                var (ok, fail) = await Task.Run(() => ShellInterop.SendToRecycleBinBatched(targets));
                AppendLog($"清理完成：已将 {ok} 个孤儿文件移入回收站（释放 {PackItem.FormatBytes(bytes)}，失败 {fail}）。");
            }, indeterminate: true);

            IsOrphanDrawerOpen = false;
            await RefreshScanAsync();
        }

        private void RefreshOrphanListUi()
        {
            var copy = OrphanItems.ToList();
            OrphanItems.Clear();
            foreach (var item in copy) OrphanItems.Add(item);
        }

        private IReadOnlyList<PackItem> GetTargetPacksForBatch()
        {
            var checkedPacks = VisiblePacks.Where(v => v.IsSelected).Select(v => v.Model).ToList();
            if (checkedPacks.Count > 0) return checkedPacks;
            return SelectedPack != null ? new[] { SelectedPack.Model } : Array.Empty<PackItem>();
        }

        private void SetAllVisibleSelection(bool selected)
        {
            foreach (var v in VisiblePacks) v.IsSelected = selected;
            OnPropertyChanged(nameof(StatsBanner));
        }

        private void ApplyFilter()
        {
            IEnumerable<PackItem> query = _allPacks.Where(p => p.Category == ActiveCategory);

            query = ActiveFilter switch
            {
                "Missing" => query.Where(p => p.HasMissing),
                "LinkOrRescue" => query.Where(p => p.NeedsLinkOrRescue),
                "Complete" => query.Where(p => p.IsComplete),
                _ => query
            };

            if (!string.IsNullOrWhiteSpace(SearchText))
            {
                string kw = SearchText.Trim();
                query = query.Where(p =>
                    p.DisplayName.Contains(kw, StringComparison.OrdinalIgnoreCase) ||
                    p.FileName.Contains(kw, StringComparison.OrdinalIgnoreCase) ||
                    p.GameMode.Contains(kw, StringComparison.OrdinalIgnoreCase));
            }

            VisiblePacks.Clear();
            foreach (var p in query)
            {
                var row = new PackRowViewModel(p);
                row.PropertyChanged += (_, e) =>
                {
                    if (e.PropertyName == nameof(PackRowViewModel.IsSelected))
                    {
                        OnPropertyChanged(nameof(StatsBanner));
                    }
                };
                VisiblePacks.Add(row);
            }
            OnPropertyChanged(nameof(StatsBanner));
        }

        private void PopulateSelectedIssues()
        {
            SelectedIssueUrls.Clear();
            if (SelectedPack == null) return;

            var issues = SelectedPack.Model.Assets
                .Where(a => !a.IsCached || a.IsOldSteamCdn || a.HasLegacyCacheMatch || a.IsThirdPartyDomain)
                .Take(200);

            foreach (var a in issues)
            {
                string tag = a.HasLegacyCacheMatch ? "[可复用本地旧缓存]"
                    : a.IsOldSteamCdn ? "[旧CDN链接]"
                    : !a.IsCached ? "[缺失]"
                    : "[第三方域名]";
                SelectedIssueUrls.Add($"{tag} {a.CleanUrl}");
            }

            if (SelectedIssueUrls.Count == 0)
            {
                SelectedIssueUrls.Add("资源已全部本地缓存，且无旧版 Steam CDN 链接。");
            }
        }

        private void NotifyCountsChanged()
        {
            OnPropertyChanged(nameof(WorkshopCount));
            OnPropertyChanged(nameof(SavesCount));
            OnPropertyChanged(nameof(SavedObjectsCount));
            OnPropertyChanged(nameof(ArchivedCount));
            OnPropertyChanged(nameof(HasPendingUndo));
            OnPropertyChanged(nameof(StatsBanner));
        }

        private async Task RunBackgroundTaskAsync(
            string title,
            Func<IProgress<TaskProgressInfo>, CancellationToken, Task> work,
            bool indeterminate = false)
        {
            if (IsBusy) return;
            _activeCts?.Dispose();
            _activeCts = new CancellationTokenSource();
            IsBusy = true;
            TaskTitle = title;
            TaskDetail = string.Empty;
            TaskCurrent = 0;
            TaskTotal = 100;
            IsTaskIndeterminate = indeterminate;

            var progress = new Progress<TaskProgressInfo>(info =>
            {
                TaskTitle = info.Title;
                TaskDetail = info.Detail;
                TaskCurrent = info.Current;
                TaskTotal = Math.Max(1, info.Total);
                IsTaskIndeterminate = false;
            });

            try
            {
                await work(progress, _activeCts.Token);
            }
            catch (OperationCanceledException)
            {
                AppendLog($"已取消：{title}");
            }
            catch (Exception ex)
            {
                AppendLog($"操作出错（{title}）：{ex.Message}");
                MessageBox.Show(ex.Message, "操作失败", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                IsBusy = false;
                IsTaskIndeterminate = false;
                TaskTitle = "就绪";
                TaskDetail = string.Empty;
            }
        }

        public void AppendLog(string message)
        {
            string line = $"[{DateTime.Now:HH:mm:ss}] {message}";
            var disp = Application.Current?.Dispatcher;
            if (disp != null && !disp.CheckAccess())
            {
                disp.BeginInvoke(new Action(() => InsertLog(line)));
            }
            else
            {
                InsertLog(line);
            }
        }

        private void InsertLog(string line)
        {
            ActivityLogs.Insert(0, line);
            while (ActivityLogs.Count > 120)
            {
                ActivityLogs.RemoveAt(ActivityLogs.Count - 1);
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;
        private void OnPropertyChanged([CallerMemberName] string? name = null) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
