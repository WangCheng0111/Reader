using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.Web.WebView2.Core;
using Reader.Models;
using Reader.Services;
using Reader.ViewModels;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Windows.System;

namespace Reader.Views;

public sealed partial class ReaderView : UserControl
{
    private const string ReaderHostName = "reader.local";
    private const string ReaderPageUrl = "https://reader.local/Assets/Reader/index.html";
    private const string BookHostName = "book.local";

    private readonly record struct EpubRestoreState(double Ratio, string? AnchorPath, double AnchorOffset)
    {
        public static EpubRestoreState Empty => new(0, null, 0);
    }

    private enum EpubViewMode
    {
        None,
        Single,
        Continuous
    }

    private Task? _initializeTask;
    private bool _isWebReady;
    private string? _pendingHtml;
    private int _pendingStartIndex;
    private double? _pendingStartOffset;
    private bool _pendingStartAtEnd;
    private string? _pendingEpubRoot;
    private string? _pendingEpubUrl;
    private EpubRestoreState _pendingEpubRestore = EpubRestoreState.Empty;
    private EpubRestoreState _epubRestore = EpubRestoreState.Empty;
    private CoreWebView2Frame? _epubFrame;
    private bool _suppressChapterReload;
    private Uri? _lastFrameNavigationUri;
    private int _loadToken;
    private bool _chapterBoundaryNavigationPending;
    private long _chapterBoundaryNavigationAt;
    private readonly TaskCompletionSource<bool> _webReadyTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private const string EpubContinuousFramePrefix = "epub-continuous-";
    private readonly Dictionary<int, CoreWebView2Frame> _epubContinuousFrames = new();
    private readonly Dictionary<int, int> _epubContinuousFrameTokens = new();
    private int _epubContinuousFrameGeneration;
    private EpubRestoreState _pendingEpubContinuousRestore = EpubRestoreState.Empty;
    private int _pendingEpubContinuousRestoreChapter = -1;
    private int _epubContinuousPositionToken;
    private EpubViewMode _epubViewMode = EpubViewMode.None;
    private bool _epubContinuousTransitionStaged;
    private int _epubContinuousTransitionChapter = -1;
    private int _epubContinuousTransitionToken;
    private bool _epubSingleTransitionStaged;
    private int _epubSingleTransitionToken;

    public event EventHandler? ReaderReady;

    private MainViewModel? VM => DataContext as MainViewModel;

    private TransparentWebViewHost _readerWebHost = null!;

    public ReaderView()
    {
        InitializeComponent();
        _readerWebHost = new TransparentWebViewHost(readerWebViewHost);
        _readerWebHost.FilesDropped += OnFilesDropped;
        readerWebViewHost.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, ReaderWebViewHost_VisibilityChanged);
        Loaded += ReaderView_Loaded;

        if (BookLibrary.Instance.CurrentBook != null)
        {
            _ = EnsureReaderInitializedAsync();
        }
    }

    public Task EnsureReaderInitializedAsync()
    {
        _initializeTask ??= InitializeReaderAsync();
        return _initializeTask;
    }

    private async void ReaderView_Loaded(object sender, RoutedEventArgs e)
    {
        if (VM is { } vm)
        {
            vm.PropertyChanged += OnViewModelPropertyChanged;
            vm.Settings.PropertyChanged += OnSettingsPropertyChanged;
        }

        if (BookLibrary.Instance.CurrentBook != null)
        {
            LoadCurrentChapter();
        }

        if (readerWebViewHost.Visibility == Visibility.Visible)
        {
            await EnsureReaderInitializedAsync();
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.SelectedChapter) && !_suppressChapterReload)
        {
            if (VM is { SelectedChapter: null } && BookLibrary.Instance.CurrentBook != null)
            {
                return;
            }
            LoadCurrentChapter();
        }
    }

    private void OnSettingsPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SettingsViewModel.IsContinuousReadingEnabled))
        {
            if (_epubContinuousTransitionStaged || _epubSingleTransitionStaged)
            {
                _ = CancelEpubStagedTransitionAsync();
                return;
            }
            if (TryStartEpubModeTransition())
            {
                return;
            }
            LoadCurrentChapter();
            return;
        }

        if (e.PropertyName != nameof(SettingsViewModel.BodyFontSize) &&
            e.PropertyName != nameof(SettingsViewModel.TitleFontSize) &&
            e.PropertyName != nameof(SettingsViewModel.SelectedFont) &&
            e.PropertyName != nameof(SettingsViewModel.ContentHorizontalMargin))
        {
            return;
        }

        _ = ApplySettingsFromViewModelAsync();
    }

    private bool TryStartEpubModeTransition()
    {
        if (!_isWebReady || VM is not { } vm)
        {
            return false;
        }

        if (BookLibrary.Instance.CurrentBook is not { Format: BookFormat.Epub } book ||
            book.Chapters.Count == 0 ||
            string.IsNullOrWhiteSpace(book.ContentRoot) ||
            !Directory.Exists(book.ContentRoot))
        {
            return false;
        }

        var wantContinuous = vm.Settings.IsContinuousReadingEnabled;
        if (wantContinuous && _epubViewMode == EpubViewMode.Single)
        {
            _ = TransitionEpubSingleToContinuousAsync(book, vm);
            return true;
        }
        if (!wantContinuous && _epubViewMode == EpubViewMode.Continuous)
        {
            _ = TransitionEpubContinuousToSingleAsync(book, vm);
            return true;
        }
        return false;
    }

    private static EpubRestoreState NormalizeEpubRestore(EpubRestoreState restore)
    {
        var ratio = double.IsFinite(restore.Ratio) ? Math.Clamp(restore.Ratio, 0.0, 1.0) : 0.0;
        var anchorPath = SanitizeAnchorPath(restore.AnchorPath);
        var hasAnchor = anchorPath.Length > 0 &&
                        double.IsFinite(restore.AnchorOffset) &&
                        Math.Abs(restore.AnchorOffset) < 1_000_000;
        return new EpubRestoreState(
            ratio,
            hasAnchor ? anchorPath : null,
            hasAnchor ? restore.AnchorOffset : 0.0);
    }

    private void ApplyEpubRestoreToBook(MainViewModel vm, Book book, int chapterIndex, EpubRestoreState restore)
    {
        var clampedChapter = Math.Clamp(chapterIndex, 0, book.Chapters.Count - 1);
        var normalized = NormalizeEpubRestore(restore);
        _suppressChapterReload = true;
        try
        {
            book.CurrentChapterIndex = clampedChapter;
            vm.SyncContinuousEpubLocation(
                clampedChapter,
                normalized.Ratio,
                normalized.AnchorPath ?? "",
                normalized.AnchorOffset);
        }
        finally
        {
            _suppressChapterReload = false;
        }
    }

    private void SetPendingEpubContinuousRestore(int chapterIndex, EpubRestoreState restore)
    {
        ResetEpubContinuousState();
        var normalized = NormalizeEpubRestore(restore);
        _pendingEpubContinuousRestore = normalized;
        _pendingEpubContinuousRestoreChapter = chapterIndex;
    }

    private async Task<EpubRestoreState?> CaptureEpubSinglePositionAsync()
    {
        if (_epubFrame == null || _readerWebHost.CoreWebView2 == null)
        {
            return null;
        }

        try
        {
            var result = await _epubFrame.ExecuteScriptAsync(
                "window.__readerEpubGetPosition ? window.__readerEpubGetPosition() : null");
            if (string.IsNullOrWhiteSpace(result) || string.Equals(result, "null", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            using var document = JsonDocument.Parse(result);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var ratio = 0.0;
            if (root.TryGetProperty("ratio", out var ratioElement) &&
                ratioElement.TryGetDouble(out var parsedRatio) &&
                double.IsFinite(parsedRatio))
            {
                ratio = Math.Clamp(parsedRatio, 0.0, 1.0);
            }

            var anchorPath = "";
            if (root.TryGetProperty("anchorPath", out var pathElement) &&
                pathElement.ValueKind == JsonValueKind.String)
            {
                anchorPath = SanitizeAnchorPath(pathElement.GetString());
            }

            var anchorOffset = 0.0;
            if (anchorPath.Length > 0 &&
                root.TryGetProperty("anchorOffset", out var offsetElement) &&
                offsetElement.TryGetDouble(out var parsedOffset) &&
                double.IsFinite(parsedOffset) &&
                Math.Abs(parsedOffset) < 1_000_000)
            {
                anchorOffset = parsedOffset;
            }
            else if (anchorPath.Length > 0)
            {
                anchorPath = "";
            }

            return NormalizeEpubRestore(new EpubRestoreState(ratio, anchorPath, anchorOffset));
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"EPUB 捕获单章位置失败: {ex}");
            return null;
        }
    }

    private async Task<(int ChapterIndex, EpubRestoreState Restore)?> CaptureEpubContinuousPositionAsync()
    {
        if (_readerWebHost.CoreWebView2 == null)
        {
            return null;
        }

        try
        {
            var mainResult = await _readerWebHost.ExecuteScriptAsync(
                "window.readerEngine && window.readerEngine.getContinuousEpubPosition ? window.readerEngine.getContinuousEpubPosition() : null");
            if (string.IsNullOrWhiteSpace(mainResult) ||
                string.Equals(mainResult, "null", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            int chapterIndex;
            double localTop;
            double ratio;
            using (var mainDocument = JsonDocument.Parse(mainResult))
            {
                var mainRoot = mainDocument.RootElement;
                if (mainRoot.ValueKind != JsonValueKind.Object ||
                    !mainRoot.TryGetProperty("chapterIndex", out var chapterElement) ||
                    !chapterElement.TryGetInt32(out chapterIndex) ||
                    !mainRoot.TryGetProperty("localTop", out var localElement) ||
                    !localElement.TryGetDouble(out localTop) ||
                    !double.IsFinite(localTop))
                {
                    return null;
                }

                ratio = 0.0;
                if (mainRoot.TryGetProperty("ratio", out var ratioElement) &&
                    ratioElement.TryGetDouble(out var parsedRatio) &&
                    double.IsFinite(parsedRatio))
                {
                    ratio = Math.Clamp(parsedRatio, 0.0, 1.0);
                }
            }

            if (!_epubContinuousFrames.TryGetValue(chapterIndex, out var frame))
            {
                return null;
            }

            var localJson = localTop.ToString("R", CultureInfo.InvariantCulture);
            var positionResult = await frame.ExecuteScriptAsync(
                $"window.__readerEpubContinuous ? window.__readerEpubContinuous.getPosition({localJson}) : null");
            if (string.IsNullOrWhiteSpace(positionResult) ||
                string.Equals(positionResult, "null", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            using var positionDocument = JsonDocument.Parse(positionResult);
            var positionRoot = positionDocument.RootElement;
            if (positionRoot.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var anchorPath = "";
            if (positionRoot.TryGetProperty("anchorPath", out var pathElement) &&
                pathElement.ValueKind == JsonValueKind.String)
            {
                anchorPath = SanitizeAnchorPath(pathElement.GetString());
            }

            var anchorOffset = 0.0;
            if (anchorPath.Length > 0 &&
                positionRoot.TryGetProperty("anchorOffset", out var offsetElement) &&
                offsetElement.TryGetDouble(out var parsedOffset) &&
                double.IsFinite(parsedOffset) &&
                Math.Abs(parsedOffset) < 1_000_000)
            {
                anchorOffset = parsedOffset;
            }
            else if (anchorPath.Length > 0)
            {
                anchorPath = "";
            }

            return (chapterIndex, NormalizeEpubRestore(new EpubRestoreState(ratio, anchorPath, anchorOffset)));
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"EPUB 捕获连续位置失败: {ex}");
            return null;
        }
    }

    private async Task CancelEpubStagedTransitionAsync()
    {
        if (!_epubContinuousTransitionStaged && !_epubSingleTransitionStaged)
        {
            return;
        }

        var wasContinuousStaged = _epubContinuousTransitionStaged;
        _loadToken++;
        _epubContinuousTransitionStaged = false;
        _epubContinuousTransitionChapter = -1;
        _epubContinuousTransitionToken = 0;
        _epubSingleTransitionStaged = false;
        _epubSingleTransitionToken = 0;
        _epubRestore = EpubRestoreState.Empty;
        if (wasContinuousStaged)
        {
            ResetEpubContinuousState();
        }

        try
        {
            if (_isWebReady && _readerWebHost.CoreWebView2 != null)
            {
                await _readerWebHost.ExecuteScriptAsync(
                    "window.readerEngine && window.readerEngine.cancelEpubStaging && window.readerEngine.cancelEpubStaging()");
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"取消 EPUB 模式切换过渡失败: {ex}");
        }
    }

    private async Task TransitionEpubSingleToContinuousAsync(Book book, MainViewModel vm)
    {
        var token = ++_loadToken;
        var chapterIndex = Math.Clamp(book.CurrentChapterIndex, 0, book.Chapters.Count - 1);
        _epubSingleTransitionStaged = false;
        _epubSingleTransitionToken = 0;
        _epubContinuousTransitionStaged = true;
        _epubContinuousTransitionChapter = chapterIndex;
        _epubContinuousTransitionToken = token;
        try
        {
            var captured = await CaptureEpubSinglePositionAsync();
            if (token != _loadToken)
            {
                return;
            }

            var restore = captured ??
                NormalizeEpubRestore(new EpubRestoreState(
                    book.CurrentEpubScrollRatio,
                    book.CurrentEpubAnchorPath,
                    book.CurrentEpubAnchorOffset));
            ApplyEpubRestoreToBook(vm, book, chapterIndex, restore);

            _pendingHtml = null;
            _pendingStartAtEnd = false;
            _pendingEpubRoot = null;
            _pendingEpubUrl = null;
            _pendingEpubRestore = EpubRestoreState.Empty;

            if (_readerWebHost.CoreWebView2 == null)
            {
                _epubContinuousTransitionStaged = false;
                _epubContinuousTransitionChapter = -1;
                _epubContinuousTransitionToken = 0;
                return;
            }

            SetPendingEpubContinuousRestore(chapterIndex, restore);
            _readerWebHost.CoreWebView2.SetVirtualHostNameToFolderMapping(
                BookHostName,
                book.ContentRoot,
                CoreWebView2HostResourceAccessKind.DenyCors);
            var url = BuildEpubUrl(book.Chapters[chapterIndex], includeAnchor: false);
            var json = JsonSerializer.Serialize(url);
            var hasPreviousJson = chapterIndex > 0 ? "true" : "false";
            var hasNextJson = chapterIndex < book.Chapters.Count - 1 ? "true" : "false";
            await _readerWebHost.ExecuteScriptAsync(
                $"window.readerEngine && window.readerEngine.prepareEpubContinuousChapter({chapterIndex}, {json}, {hasPreviousJson}, {hasNextJson})");
        }
        catch (Exception ex)
        {
            if (token != _loadToken)
            {
                return;
            }
            _epubContinuousTransitionStaged = false;
            _epubContinuousTransitionChapter = -1;
            _epubContinuousTransitionToken = 0;
            ResetEpubContinuousState();
            Debug.WriteLine($"EPUB 切换到连续阅读失败: {ex}");
            try
            {
                await _readerWebHost.ExecuteScriptAsync(
                    "window.readerEngine && window.readerEngine.cancelEpubStaging && window.readerEngine.cancelEpubStaging()");
            }
            catch { }
            _epubViewMode = EpubViewMode.Single;
            LoadCurrentChapter();
        }
    }

    private async Task TransitionEpubContinuousToSingleAsync(Book book, MainViewModel vm)
    {
        var token = ++_loadToken;
        _epubContinuousTransitionStaged = false;
        _epubContinuousTransitionChapter = -1;
        _epubContinuousTransitionToken = 0;
        _epubSingleTransitionStaged = true;
        _epubSingleTransitionToken = token;
        try
        {
            var captured = await CaptureEpubContinuousPositionAsync();
            if (token != _loadToken)
            {
                return;
            }

            int chapterIndex;
            EpubRestoreState restore;
            if (captured is { } position)
            {
                chapterIndex = Math.Clamp(position.ChapterIndex, 0, book.Chapters.Count - 1);
                restore = position.Restore;
            }
            else
            {
                chapterIndex = Math.Clamp(book.CurrentChapterIndex, 0, book.Chapters.Count - 1);
                restore = NormalizeEpubRestore(new EpubRestoreState(
                    book.CurrentEpubScrollRatio,
                    book.CurrentEpubAnchorPath,
                    book.CurrentEpubAnchorOffset));
            }

            ApplyEpubRestoreToBook(vm, book, chapterIndex, restore);
            _epubRestore = restore;

            if (_readerWebHost.CoreWebView2 == null)
            {
                _epubSingleTransitionStaged = false;
                _epubSingleTransitionToken = 0;
                _epubRestore = EpubRestoreState.Empty;
                return;
            }

            _readerWebHost.CoreWebView2.SetVirtualHostNameToFolderMapping(
                BookHostName,
                book.ContentRoot,
                CoreWebView2HostResourceAccessKind.DenyCors);
            var url = BuildEpubUrl(book.Chapters[chapterIndex]);
            var json = JsonSerializer.Serialize(url);
            await _readerWebHost.ExecuteScriptAsync(
                $"window.readerEngine && window.readerEngine.prepareEpubSingleChapter({json})");
        }
        catch (Exception ex)
        {
            if (token != _loadToken)
            {
                return;
            }
            _epubSingleTransitionStaged = false;
            _epubSingleTransitionToken = 0;
            _epubRestore = EpubRestoreState.Empty;
            Debug.WriteLine($"EPUB 切换到单章阅读失败: {ex}");
            try
            {
                await _readerWebHost.ExecuteScriptAsync(
                    "window.readerEngine && window.readerEngine.cancelEpubStaging && window.readerEngine.cancelEpubStaging()");
            }
            catch { }
            _epubViewMode = EpubViewMode.Continuous;
            LoadCurrentChapter();
        }
    }

    private async Task OnEpubSingleFrameReadyAsync()
    {
        if (!_epubSingleTransitionStaged ||
            _epubSingleTransitionToken != _loadToken)
        {
            return;
        }

        _epubSingleTransitionStaged = false;
        _epubSingleTransitionToken = 0;
        _epubRestore = EpubRestoreState.Empty;
        try
        {
            var result = await _readerWebHost.ExecuteScriptAsync(
                "window.readerEngine && window.readerEngine.finishEpubSingleTransition ? window.readerEngine.finishEpubSingleTransition() : false");
            if (string.Equals(result, "true", StringComparison.OrdinalIgnoreCase))
            {
                _chapterBoundaryNavigationPending = false;
                _epubViewMode = EpubViewMode.Single;
                ResetEpubContinuousState();
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"完成 EPUB 单章切换失败: {ex}");
        }
    }

    private async Task ApplySettingsFromViewModelAsync()
    {
        if (!_isWebReady)
        {
            return;
        }

        var anchor = VM?.CurrentParagraphIndex ?? -1;
        await ApplySettingsCoreAsync(anchor);
    }

    private async Task ApplySettingsCoreAsync(int anchorParagraphIndex)
    {
        if (_readerWebHost.CoreWebView2 == null || VM is not { } vm)
        {
            return;
        }

        try
        {
            var settings = vm.Settings;
            var payload = JsonSerializer.Serialize(new
            {
                fontFamily = GetCssFontFamily(settings.FontFamilySource),
                fontSize = settings.BodyFontSize,
                titleFontSize = settings.TitleFontSize,
                contentHorizontalMargin = settings.ContentHorizontalMargin
            });
            await _readerWebHost.ExecuteScriptAsync(
                $"window.readerEngine && window.readerEngine.applySettings({payload}, {anchorParagraphIndex})");
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"WebView2 应用设置失败: {ex}");
        }
    }

    private static string GetCssFontFamily(string source)
    {
        if (string.IsNullOrWhiteSpace(source) ||
            source.StartsWith("ms-appx:", StringComparison.OrdinalIgnoreCase))
        {
            return "\"HarmonyOS Sans SC\", \"Microsoft YaHei\", sans-serif";
        }

        var escaped = source.Replace("\\", "\\\\").Replace("\"", "\\\"");
        var fallback = string.Equals(source, "SimSun", StringComparison.OrdinalIgnoreCase) ||
                       string.Equals(source, "KaiTi", StringComparison.OrdinalIgnoreCase)
            ? "serif"
            : "sans-serif";
        return $"\"{escaped}\", {fallback}";
    }

    private async void ReaderWebViewHost_VisibilityChanged(DependencyObject sender, DependencyProperty dp)
    {
        _readerWebHost.SyncBounds();
        if (IsLoaded && readerWebViewHost.Visibility == Visibility.Visible)
        {
            await EnsureReaderInitializedAsync();
        }
    }

    private async Task InitializeReaderAsync()
    {
        try
        {
            await _readerWebHost.EnsureCoreWebView2Async();

            var core = _readerWebHost.CoreWebView2;
            if (core == null)
            {
                return;
            }

            core.Settings.IsStatusBarEnabled = false;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.IsZoomControlEnabled = false;
            core.Settings.AreDefaultScriptDialogsEnabled = false;
            core.Settings.IsPasswordAutosaveEnabled = false;
            core.Settings.IsGeneralAutofillEnabled = false;

            core.WebMessageReceived += CoreWebView2_WebMessageReceived;
            core.FrameCreated += CoreWebView2_FrameCreated;
            core.FrameNavigationStarting += CoreWebView2_FrameNavigationStarting;
            core.FrameNavigationCompleted += CoreWebView2_FrameNavigationCompleted;
            core.NewWindowRequested += CoreWebView2_NewWindowRequested;
            core.SetVirtualHostNameToFolderMapping(
                ReaderHostName,
                AppContext.BaseDirectory,
                CoreWebView2HostResourceAccessKind.DenyCors);
            core.Navigate(ReaderPageUrl);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"WebView2 初始化失败: {ex}");
        }
    }

    private void CoreWebView2_WebMessageReceived(CoreWebView2 sender, CoreWebView2WebMessageReceivedEventArgs args)
    {
        try
        {
            using var document = JsonDocument.Parse(args.WebMessageAsJson);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("type", out var typeElement))
            {
                return;
            }

            switch (typeElement.GetString())
            {
                case "ready":
                    _ = OnWebReadyAsync();
                    break;

                case "location-changed":
                    if (root.TryGetProperty("paragraphIndex", out var indexElement) &&
                        indexElement.TryGetInt32(out var paragraphIndex))
                    {
                        double? paragraphOffset = null;
                        if (root.TryGetProperty("paragraphOffset", out var offsetElement) &&
                            offsetElement.ValueKind == JsonValueKind.Number &&
                            offsetElement.TryGetDouble(out var offsetValue) &&
                            double.IsFinite(offsetValue))
                        {
                            paragraphOffset = offsetValue;
                        }
                        int? chapterIndex = null;
                        if (root.TryGetProperty("chapterIndex", out var chapterElement) &&
                            chapterElement.TryGetInt32(out var parsedChapterIndex))
                        {
                            chapterIndex = parsedChapterIndex;
                        }
                        OnLocationChanged(paragraphIndex, paragraphOffset, chapterIndex);
                    }
                    break;

                case "chapter-boundary":
                    if (root.TryGetProperty("direction", out var directionElement) &&
                        directionElement.TryGetInt32(out var direction))
                    {
                        OnChapterBoundaryRequested(direction);
                    }
                    break;

                case "continuous-txt-chapter-request":
                    if (root.TryGetProperty("direction", out var requestDirectionElement) &&
                        requestDirectionElement.TryGetInt32(out var requestDirection) &&
                        root.TryGetProperty("edgeChapterIndex", out var edgeElement) &&
                        edgeElement.TryGetInt32(out var edgeChapterIndex))
                    {
                        _ = HandleContinuousTxtChapterRequestAsync(requestDirection, edgeChapterIndex);
                    }
                    break;

                case "epub-continuous-chapter-request":
                    if (root.TryGetProperty("direction", out var epubDirectionElement) &&
                        epubDirectionElement.TryGetInt32(out var epubDirection) &&
                        root.TryGetProperty("edgeChapterIndex", out var epubEdgeElement) &&
                        epubEdgeElement.TryGetInt32(out var epubEdgeChapterIndex))
                    {
                        _ = HandleEpubContinuousChapterRequestAsync(epubDirection, epubEdgeChapterIndex);
                    }
                    break;

                case "epub-continuous-position":
                    if (root.TryGetProperty("chapterIndex", out var epubChapterElement) &&
                        epubChapterElement.TryGetInt32(out var epubChapterIndex) &&
                        root.TryGetProperty("localTop", out var localTopElement) &&
                        localTopElement.TryGetDouble(out var localTop))
                    {
                        var ratio = 0.0;
                        if (root.TryGetProperty("ratio", out var ratioElement) &&
                            ratioElement.TryGetDouble(out var parsedRatio) &&
                            double.IsFinite(parsedRatio))
                        {
                            ratio = Math.Clamp(parsedRatio, 0.0, 1.0);
                        }
                        _ = OnEpubContinuousPositionAsync(epubChapterIndex, localTop, ratio);
                    }
                    break;
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"WebView2 消息处理失败: {ex}");
        }
    }

    private async Task OnWebReadyAsync()
    {
        await ApplySettingsCoreAsync(-1);
        _isWebReady = true;
        _webReadyTcs.TrySetResult(true);
        ReaderReady?.Invoke(this, EventArgs.Empty);
        if (!string.IsNullOrEmpty(_pendingEpubUrl) && !string.IsNullOrEmpty(_pendingEpubRoot))
        {
            var root = _pendingEpubRoot;
            var url = _pendingEpubUrl;
            var restore = _pendingEpubRestore;
            _pendingEpubRoot = null;
            _pendingEpubUrl = null;
            _pendingEpubRestore = EpubRestoreState.Empty;
            _pendingStartAtEnd = false;
            await ShowEpubChapterAsync(root, url, restore);
        }
        else if (_pendingHtml != null)
        {
            await ExecuteSetContentAsync(_pendingHtml, _pendingStartIndex, _pendingStartOffset, _pendingStartAtEnd);
        }
    }

    private void CoreWebView2_FrameCreated(CoreWebView2 sender, CoreWebView2FrameCreatedEventArgs args)
    {
        var frame = args.Frame;
        if (string.Equals(frame.Name, "epub-frame", StringComparison.Ordinal))
        {
            _epubFrame = frame;
            frame.DOMContentLoaded += EpubFrame_DOMContentLoaded;
            frame.WebMessageReceived += EpubFrame_WebMessageReceived;
            frame.Destroyed += EpubFrame_Destroyed;
            return;
        }

        if (frame.Name.StartsWith(EpubContinuousFramePrefix, StringComparison.Ordinal) &&
            int.TryParse(frame.Name.AsSpan(EpubContinuousFramePrefix.Length), out var chapterIndex))
        {
            var frameToken = ++_epubContinuousFrameGeneration;
            _epubContinuousFrames[chapterIndex] = frame;
            _epubContinuousFrameTokens[chapterIndex] = frameToken;
            var isFirstNavigation = true;
            frame.NavigationStarting += (s, e) =>
            {
                if (!IsCurrentEpubContinuousFrame(chapterIndex, frameToken))
                {
                    e.Cancel = true;
                    return;
                }
                if (isFirstNavigation)
                {
                    isFirstNavigation = false;
                    return;
                }
                if (!e.IsRedirected)
                {
                    OnEpubContinuousFrameNavigation(e);
                }
            };
            frame.NavigationCompleted += (s, e) =>
            {
                if (!IsCurrentEpubContinuousFrame(chapterIndex, frameToken))
                {
                    return;
                }
                if (!e.IsSuccess)
                {
                    if (_pendingEpubContinuousRestoreChapter == chapterIndex)
                    {
                        _epubContinuousTransitionStaged = false;
                        _epubContinuousTransitionChapter = -1;
                        _epubContinuousTransitionToken = 0;
                        ResetEpubContinuousState();
                        _ = ShowEpubErrorAsync(LocalizationService.Instance["Reader.EpubLoadError"]);
                    }
                    return;
                }
                _epubContinuousFrames[chapterIndex] = s;
                EpubContinuousFrame_Loaded(chapterIndex, frameToken, s);
            };
            frame.WebMessageReceived += (s, e) =>
            {
                if (IsCurrentEpubContinuousFrame(chapterIndex, frameToken))
                {
                    EpubContinuousFrame_WebMessageReceived(chapterIndex, s, e);
                }
            };
            frame.Destroyed += (s, _) => EpubContinuousFrame_Destroyed(chapterIndex, frameToken);
        }
    }

    private async void EpubFrame_DOMContentLoaded(CoreWebView2Frame sender, CoreWebView2DOMContentLoadedEventArgs args)
    {
        var restore = _epubRestore;
        var staged = _epubSingleTransitionStaged;
        try
        {
            var result = await sender.ExecuteScriptAsync(BuildEpubProgressScript(restore, staged));
            if (string.Equals(result, "true", StringComparison.OrdinalIgnoreCase) &&
                _epubRestore.Equals(restore))
            {
                _epubRestore = EpubRestoreState.Empty;
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"EPUB 进度监听注入失败: {ex.Message}");
        }
        finally
        {
            _chapterBoundaryNavigationPending = false;
        }
    }

    private void OnChapterBoundaryRequested(int direction)
    {
        if (direction != 1 && direction != -1)
        {
            return;
        }

        if (VM is not { } vm || vm.Settings.IsContinuousReadingEnabled)
        {
            return;
        }

        var now = Environment.TickCount64;
        if (_chapterBoundaryNavigationPending)
        {
            if (now - _chapterBoundaryNavigationAt < 3000)
            {
                return;
            }
            _chapterBoundaryNavigationPending = false;
        }

        if (now - _chapterBoundaryNavigationAt < 400)
        {
            return;
        }

        if (vm.TryNavigateAdjacentChapter(direction))
        {
            _chapterBoundaryNavigationAt = now;
            _chapterBoundaryNavigationPending = true;
        }
    }

    private void EpubFrame_WebMessageReceived(CoreWebView2Frame sender, CoreWebView2WebMessageReceivedEventArgs args)
    {
        try
        {
            using var document = JsonDocument.Parse(args.WebMessageAsJson);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("type", out var typeElement) ||
                typeElement.ValueKind != JsonValueKind.String)
            {
                return;
            }

            var messageType = typeElement.GetString();
            if (messageType == "chapter-boundary")
            {
                if (root.TryGetProperty("direction", out var directionElement) &&
                    directionElement.TryGetInt32(out var direction))
                {
                    OnChapterBoundaryRequested(direction);
                }
                return;
            }

            if (messageType == "epub-single-ready")
            {
                _ = OnEpubSingleFrameReadyAsync();
                return;
            }

            if (messageType != "epub-location-changed")
            {
                return;
            }

            if (!root.TryGetProperty("scrollRatio", out var ratioElement) ||
                !ratioElement.TryGetDouble(out var ratio))
            {
                return;
            }

            string? href = null;
            if (root.TryGetProperty("href", out var hrefElement) &&
                hrefElement.ValueKind == JsonValueKind.String)
            {
                href = hrefElement.GetString();
            }

            string? anchorPath = null;
            if (root.TryGetProperty("anchorPath", out var anchorPathElement) &&
                anchorPathElement.ValueKind == JsonValueKind.String)
            {
                anchorPath = anchorPathElement.GetString();
            }

            var anchorOffset = double.NaN;
            if (root.TryGetProperty("anchorOffset", out var anchorOffsetElement) &&
                anchorOffsetElement.ValueKind == JsonValueKind.Number)
            {
                anchorOffsetElement.TryGetDouble(out anchorOffset);
            }

            OnEpubLocationChanged(href, ratio, anchorPath, anchorOffset);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"EPUB 位置消息处理失败: {ex}");
        }
    }

    private void EpubFrame_Destroyed(CoreWebView2Frame sender, object args)
    {
        if (ReferenceEquals(_epubFrame, sender))
        {
            _epubFrame = null;
        }
    }

    private static string BuildTxtContinuousSectionHtml(int chapterIndex, IReadOnlyList<ReaderParagraph> paragraphs)
    {
        var builder = new StringBuilder();
        builder.Append("<section class=\"reader-chapter\" data-chapter-index=\"");
        builder.Append(chapterIndex);
        builder.Append("\">");
        builder.Append(BuildChapterHtml(paragraphs));
        builder.Append("</section>");
        return builder.ToString();
    }

    private static string BuildTxtContinuousSection(Book book, int chapterIndex)
    {
        var paragraphs = TxtParser.ReadChapterParagraphs(book, chapterIndex);
        return BuildTxtContinuousSectionHtml(chapterIndex, paragraphs);
    }

    private async Task HandleContinuousTxtChapterRequestAsync(int direction, int edgeChapterIndex)
    {
        if ((direction != 1 && direction != -1) ||
            VM is not { } vm ||
            !vm.Settings.IsContinuousReadingEnabled)
        {
            return;
        }

        if (BookLibrary.Instance.CurrentBook is not { Format: BookFormat.Txt } book || book.Chapters.Count == 0)
        {
            return;
        }

        var token = _loadToken;
        var targetIndex = edgeChapterIndex + direction;
        if (targetIndex < 0 || targetIndex >= book.Chapters.Count)
        {
            await _readerWebHost.ExecuteScriptAsync(
                $"window.readerEngine && window.readerEngine.markContinuousTxtEdgeUnavailable({direction})");
            return;
        }

        try
        {
            var html = await Task.Run(() => BuildTxtContinuousSection(book, targetIndex));
            if (token != _loadToken ||
                !ReferenceEquals(BookLibrary.Instance.CurrentBook, book) ||
                VM is not { } currentVm ||
                !currentVm.Settings.IsContinuousReadingEnabled)
            {
                return;
            }

            var htmlJson = JsonSerializer.Serialize(html);
            var hasMore = direction > 0
                ? (targetIndex < book.Chapters.Count - 1 ? "true" : "false")
                : (targetIndex > 0 ? "true" : "false");
            var method = direction > 0 ? "appendContinuousChapter" : "prependContinuousChapter";
            await _readerWebHost.ExecuteScriptAsync(
                $"window.readerEngine && window.readerEngine.{method}({targetIndex}, {htmlJson}, {hasMore})");
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"连续阅读加载 TXT 章节失败: {ex}");
            if (token == _loadToken)
            {
                _ = _readerWebHost.ExecuteScriptAsync(
                    $"window.readerEngine && window.readerEngine.markContinuousTxtEdgeUnavailable({direction})");
            }
        }
    }

    private bool IsCurrentEpubContinuousFrame(int chapterIndex, int frameToken)
    {
        return _epubContinuousFrameTokens.TryGetValue(chapterIndex, out var currentToken) &&
               currentToken == frameToken;
    }

    private void ResetEpubContinuousState()
    {
        _epubContinuousFrames.Clear();
        _epubContinuousFrameTokens.Clear();
        _pendingEpubContinuousRestoreChapter = -1;
        _pendingEpubContinuousRestore = EpubRestoreState.Empty;
        _epubContinuousPositionToken++;
    }

    private async void EpubContinuousFrame_Loaded(int chapterIndex, int frameToken, CoreWebView2Frame sender)
    {
        if (!IsCurrentEpubContinuousFrame(chapterIndex, frameToken))
        {
            return;
        }

        var isInitial = _pendingEpubContinuousRestoreChapter == chapterIndex;
        var restore = isInitial ? _pendingEpubContinuousRestore : EpubRestoreState.Empty;
        try
        {
            await sender.ExecuteScriptAsync(BuildEpubContinuousFrameScript(chapterIndex, restore, isInitial));
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"EPUB 连续章节脚本注入失败: {ex.Message}");
        }
    }

    private async void EpubContinuousFrame_WebMessageReceived(
        int chapterIndex,
        CoreWebView2Frame sender,
        CoreWebView2WebMessageReceivedEventArgs args)
    {
        try
        {
            using var document = JsonDocument.Parse(args.WebMessageAsJson);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("type", out var typeElement) ||
                typeElement.ValueKind != JsonValueKind.String)
            {
                return;
            }

            var messageType = typeElement.GetString();
            if ((messageType != "epub-continuous-height" && messageType != "epub-continuous-ready") ||
                !root.TryGetProperty("height", out var heightElement) ||
                !heightElement.TryGetDouble(out var height) ||
                !double.IsFinite(height))
            {
                return;
            }

            if (messageType == "epub-continuous-ready" &&
                _pendingEpubContinuousRestoreChapter == chapterIndex)
            {
                double? restoreAnchorTop = null;
                if (root.TryGetProperty("restoreAnchorTop", out var restoreTopElement) &&
                    restoreTopElement.ValueKind == JsonValueKind.Number &&
                    restoreTopElement.TryGetDouble(out var parsedTop) &&
                    double.IsFinite(parsedTop))
                {
                    restoreAnchorTop = parsedTop;
                }

                var restoreRatio = _pendingEpubContinuousRestore.Ratio;
                if (root.TryGetProperty("restoreRatio", out var restoreRatioElement) &&
                    restoreRatioElement.ValueKind == JsonValueKind.Number &&
                    restoreRatioElement.TryGetDouble(out var parsedRatio) &&
                    double.IsFinite(parsedRatio))
                {
                    restoreRatio = Math.Clamp(parsedRatio, 0.0, 1.0);
                }

                await ApplyEpubContinuousReadyAsync(chapterIndex, height, restoreAnchorTop, restoreRatio);
            }
            else
            {
                var heightJson = height.ToString("R", CultureInfo.InvariantCulture);
                await _readerWebHost.ExecuteScriptAsync(
                    $"window.readerEngine && window.readerEngine.updateEpubContinuousFrameHeight({chapterIndex}, {heightJson})");
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"EPUB 连续章节消息处理失败: {ex}");
        }
    }

    private async Task ApplyEpubContinuousReadyAsync(int chapterIndex, double height, double? restoreAnchorTop, double restoreRatio)
    {
        try
        {
            var heightJson = height.ToString("R", CultureInfo.InvariantCulture);
            var topJson = restoreAnchorTop is { } anchorTop && double.IsFinite(anchorTop)
                ? anchorTop.ToString("R", CultureInfo.InvariantCulture)
                : "null";
            var ratioJson = (double.IsFinite(restoreRatio) ? Math.Clamp(restoreRatio, 0.0, 1.0) : 0.0)
                .ToString("R", CultureInfo.InvariantCulture);
            await _readerWebHost.ExecuteScriptAsync(
                $"window.readerEngine && window.readerEngine.updateEpubContinuousFrameHeight({chapterIndex}, {heightJson})");
            if (_pendingEpubContinuousRestoreChapter == chapterIndex)
            {
                await _readerWebHost.ExecuteScriptAsync(
                    $"window.readerEngine && window.readerEngine.scrollEpubContinuousToChapter({chapterIndex}, {topJson}, {ratioJson})");
                if (_epubContinuousTransitionStaged &&
                    _epubContinuousTransitionChapter == chapterIndex &&
                    _epubContinuousTransitionToken == _loadToken)
                {
                    var finished = await _readerWebHost.ExecuteScriptAsync(
                        "window.readerEngine && window.readerEngine.finishEpubContinuousTransition ? window.readerEngine.finishEpubContinuousTransition() : false");
                    if (string.Equals(finished, "true", StringComparison.OrdinalIgnoreCase))
                    {
                        _epubContinuousTransitionStaged = false;
                        _epubContinuousTransitionChapter = -1;
                        _epubContinuousTransitionToken = 0;
                        _epubViewMode = EpubViewMode.Continuous;
                    }
                }
            }
        }
        finally
        {
            if (_pendingEpubContinuousRestoreChapter == chapterIndex)
            {
                _pendingEpubContinuousRestoreChapter = -1;
                _pendingEpubContinuousRestore = EpubRestoreState.Empty;
            }
        }
    }

    private void EpubContinuousFrame_Destroyed(int chapterIndex, int frameToken)
    {
        if (IsCurrentEpubContinuousFrame(chapterIndex, frameToken))
        {
            _epubContinuousFrames.Remove(chapterIndex);
            _epubContinuousFrameTokens.Remove(chapterIndex);
        }
    }

    private async Task HandleEpubContinuousChapterRequestAsync(int direction, int edgeChapterIndex)
    {
        if ((direction != 1 && direction != -1) ||
            VM is not { } vm ||
            !vm.Settings.IsContinuousReadingEnabled)
        {
            return;
        }

        if (BookLibrary.Instance.CurrentBook is not { Format: BookFormat.Epub } book ||
            book.Chapters.Count == 0 ||
            string.IsNullOrWhiteSpace(book.ContentRoot) ||
            !Directory.Exists(book.ContentRoot))
        {
            return;
        }

        var targetIndex = edgeChapterIndex + direction;
        if (targetIndex < 0 || targetIndex >= book.Chapters.Count)
        {
            return;
        }

        if (_epubContinuousFrames.ContainsKey(targetIndex))
        {
            return;
        }

        try
        {
            _readerWebHost.CoreWebView2?.SetVirtualHostNameToFolderMapping(
                BookHostName,
                book.ContentRoot,
                CoreWebView2HostResourceAccessKind.DenyCors);
            var url = BuildEpubUrl(book.Chapters[targetIndex], includeAnchor: false);
            var urlJson = JsonSerializer.Serialize(url);
            var hasMore = direction > 0
                ? (targetIndex < book.Chapters.Count - 1 ? "true" : "false")
                : (targetIndex > 0 ? "true" : "false");
            var method = direction > 0 ? "appendEpubContinuousChapter" : "prependEpubContinuousChapter";
            await _readerWebHost.ExecuteScriptAsync(
                $"window.readerEngine && window.readerEngine.{method}({targetIndex}, {urlJson}, {hasMore})");
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"EPUB 连续阅读加载章节失败: {ex}");
        }
    }

    private async Task OnEpubContinuousPositionAsync(int chapterIndex, double localTop, double ratio)
    {
        if (VM is not { } vm || !vm.Settings.IsContinuousReadingEnabled)
        {
            return;
        }

        if (BookLibrary.Instance.CurrentBook is not { Format: BookFormat.Epub } book ||
            book.Chapters.Count == 0 ||
            chapterIndex < 0 ||
            chapterIndex >= book.Chapters.Count ||
            !_epubContinuousFrames.TryGetValue(chapterIndex, out var frame))
        {
            return;
        }

        var token = ++_epubContinuousPositionToken;
        try
        {
            var localJson = localTop.ToString("R", CultureInfo.InvariantCulture);
            var result = await frame.ExecuteScriptAsync(
                $"window.__readerEpubContinuous ? window.__readerEpubContinuous.getPosition({localJson}) : null");
            if (token != _epubContinuousPositionToken || string.IsNullOrWhiteSpace(result))
            {
                return;
            }

            using var document = JsonDocument.Parse(result);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            var anchorPath = "";
            if (root.TryGetProperty("anchorPath", out var pathElement) &&
                pathElement.ValueKind == JsonValueKind.String)
            {
                anchorPath = SanitizeAnchorPath(pathElement.GetString());
            }

            var anchorOffset = 0.0;
            if (anchorPath.Length > 0 &&
                root.TryGetProperty("anchorOffset", out var offsetElement) &&
                offsetElement.TryGetDouble(out var parsedOffset) &&
                double.IsFinite(parsedOffset) &&
                Math.Abs(parsedOffset) < 1_000_000)
            {
                anchorOffset = parsedOffset;
            }
            else if (anchorPath.Length > 0)
            {
                anchorPath = "";
            }

            var clampedRatio = double.IsFinite(ratio) ? Math.Clamp(ratio, 0.0, 1.0) : 0.0;
            var ratioChanged = Math.Abs(book.CurrentEpubScrollRatio - clampedRatio) >= 0.00005;
            var anchorChanged =
                !string.Equals(book.CurrentEpubAnchorPath, anchorPath, StringComparison.Ordinal) ||
                (anchorPath.Length > 0 && Math.Abs(book.CurrentEpubAnchorOffset - anchorOffset) >= 0.25);
            if (book.CurrentChapterIndex == chapterIndex && !ratioChanged && !anchorChanged)
            {
                return;
            }

            _suppressChapterReload = true;
            try
            {
                vm.SyncContinuousEpubLocation(chapterIndex, clampedRatio, anchorPath, anchorOffset);
            }
            finally
            {
                _suppressChapterReload = false;
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"EPUB 连续位置同步失败: {ex}");
        }
    }

    private static string SanitizeAnchorPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Length > 512)
        {
            return "";
        }

        var segments = path.Split('/');
        foreach (var segment in segments)
        {
            if (segment.Length == 0 || segment.Length > 9)
            {
                return "";
            }

            foreach (var c in segment)
            {
                if (c < '0' || c > '9')
                {
                    return "";
                }
            }
        }

        return path;
    }

    private static string BuildEpubProgressScript(EpubRestoreState restore, bool staged = false)
    {
        var ratio = double.IsFinite(restore.Ratio) ? Math.Clamp(restore.Ratio, 0.0, 1.0) : 0.0;
        var anchorPath = SanitizeAnchorPath(restore.AnchorPath);
        var hasAnchor = anchorPath.Length > 0 &&
                        double.IsFinite(restore.AnchorOffset) &&
                        Math.Abs(restore.AnchorOffset) < 1_000_000;
        var restorePayload = JsonSerializer.Serialize(new
        {
            ratio,
            anchorPath = hasAnchor ? anchorPath : null,
            anchorOffset = hasAnchor ? restore.AnchorOffset : 0.0
        });
        var stagedJson = staged ? "true" : "false";

        return $$"""
            (function () {
                if (window.location.hostname !== "book.local") {
                    return false;
                }
                if (window.__readerEpubProgressInstalled) {
                    return true;
                }
                window.__readerEpubProgressInstalled = true;

                var reportTimer = 0;
                var suppressReport = false;
                var suppressTimer = 0;

                function isScrollable(el) {
                    return !!el && el.nodeType === 1 && el.scrollHeight - el.clientHeight > 1;
                }

                function isDocumentScroller(el) {
                    return el === document.scrollingElement ||
                        el === document.documentElement ||
                        el === document.body;
                }

                function getViewportTop(el) {
                    return isDocumentScroller(el) ? 0 : el.getBoundingClientRect().top;
                }

                function getScrollingElement() {
                    var docEl = document.scrollingElement || document.documentElement;
                    if (isScrollable(docEl)) {
                        return docEl;
                    }

                    var best = docEl;
                    var bestRange = docEl ? docEl.scrollHeight - docEl.clientHeight : 0;
                    var candidates = document.querySelectorAll("body, body *");
                    for (var i = 0; i < candidates.length; i++) {
                        var el = candidates[i];
                        var range = el.scrollHeight - el.clientHeight;
                        if (range <= 1) {
                            continue;
                        }
                        var overflowY = window.getComputedStyle(el).overflowY;
                        if (overflowY === "auto" || overflowY === "scroll" || overflowY === "overlay") {
                            if (range > bestRange) {
                                best = el;
                                bestRange = range;
                            }
                        }
                    }
                    return best || document.body || document.documentElement;
                }

                var epubScrollbarHost = null;
                var epubScrollbarThumb = null;
                var epubScrollbarHovered = false;
                var epubScrollbarDragging = false;
                var epubScrollbarDragStartY = 0;
                var epubScrollbarDragStartTop = 0;
                var epubScrollbarHideTimer = 0;
                var epubScrollbarScroller = null;

                function getOverlayScroller() {
                    if (epubScrollbarScroller && isScrollable(epubScrollbarScroller) &&
                        epubScrollbarScroller.isConnected) {
                        return epubScrollbarScroller;
                    }
                    epubScrollbarScroller = getScrollingElement();
                    return epubScrollbarScroller;
                }

                function scheduleEpubScrollbarHide(delay) {
                    window.clearTimeout(epubScrollbarHideTimer);
                    if (epubScrollbarHovered || epubScrollbarDragging) {
                        return;
                    }
                    epubScrollbarHideTimer = window.setTimeout(function () {
                        if (!epubScrollbarHovered && !epubScrollbarDragging && epubScrollbarThumb) {
                            epubScrollbarThumb.classList.remove("visible");
                        }
                    }, delay);
                }

                function updateEpubScrollbar(el) {
                    if (!epubScrollbarHost || !epubScrollbarThumb) {
                        return false;
                    }
                    var scroller = el || getOverlayScroller();
                    if (!scroller) {
                        return false;
                    }

                    var viewport = scroller.clientHeight;
                    var content = scroller.scrollHeight;
                    if (viewport <= 0 || content <= viewport + 1) {
                        epubScrollbarThumb.classList.remove("visible");
                        return false;
                    }

                    if (isDocumentScroller(scroller)) {
                        epubScrollbarHost.style.setProperty("top", "0px", "important");
                        epubScrollbarHost.style.setProperty("height", window.innerHeight + "px", "important");
                    } else {
                        var rect = scroller.getBoundingClientRect();
                        var hostTop = Math.max(0, rect.top);
                        var hostHeight = Math.max(0, Math.min(rect.bottom, window.innerHeight) - hostTop);
                        epubScrollbarHost.style.setProperty("top", hostTop + "px", "important");
                        epubScrollbarHost.style.setProperty("height", hostHeight + "px", "important");
                    }

                    var maxScroll = content - viewport;
                    var thumbHeight = Math.max(16, (viewport * viewport) / content);
                    var maxThumbTop = Math.max(0, viewport - thumbHeight);
                    var thumbTop = maxScroll > 0 ? (scroller.scrollTop / maxScroll) * maxThumbTop : 0;
                    epubScrollbarThumb.style.height = thumbHeight + "px";
                    epubScrollbarThumb.style.transform = "translateY(" + thumbTop + "px)";
                    return true;
                }

                function showEpubScrollbar(el) {
                    var scroller = el || getOverlayScroller();
                    if (!updateEpubScrollbar(scroller) || !epubScrollbarThumb) {
                        return;
                    }
                    epubScrollbarScroller = scroller;
                    epubScrollbarThumb.classList.add("visible");
                    scheduleEpubScrollbarHide(2000);
                }

                function finishEpubScrollbarDrag(event) {
                    if (!epubScrollbarDragging) {
                        return;
                    }
                    epubScrollbarDragging = false;
                    if (epubScrollbarThumb) {
                        epubScrollbarThumb.classList.remove("dragging");
                        if (event && epubScrollbarThumb.hasPointerCapture &&
                            epubScrollbarThumb.hasPointerCapture(event.pointerId)) {
                            epubScrollbarThumb.releasePointerCapture(event.pointerId);
                        }
                    }
                    if (!epubScrollbarHovered) {
                        scheduleEpubScrollbarHide(100);
                    }
                }

                function installEpubScrollbar() {
                    if (epubScrollbarHost || !document.documentElement) {
                        return;
                    }

                    var initialScroller = getScrollingElement();
                    var style = document.createElement("style");
                    style.setAttribute("data-reader-scrollbar-style", "1");
                    var css = "html, body { scrollbar-width: none !important; -ms-overflow-style: none !important; }" +
                        "html::-webkit-scrollbar, body::-webkit-scrollbar { display: none !important; width: 0 !important; height: 0 !important; }";
                    if (initialScroller && !isDocumentScroller(initialScroller)) {
                        initialScroller.setAttribute("data-reader-main-scroll", "1");
                        epubScrollbarScroller = initialScroller;
                        css += " [data-reader-main-scroll] { scrollbar-width: none !important; -ms-overflow-style: none !important; }" +
                            " [data-reader-main-scroll]::-webkit-scrollbar { display: none !important; width: 0 !important; height: 0 !important; }";
                    }
                    style.textContent = css;
                    (document.head || document.documentElement).appendChild(style);

                    var host = document.createElement("div");
                    host.setAttribute("data-reader-scrollbar", "1");
                    host.setAttribute("aria-hidden", "true");
                    var inline = host.style;
                    inline.setProperty("all", "initial", "important");
                    inline.setProperty("position", "fixed", "important");
                    inline.setProperty("top", "0", "important");
                    inline.setProperty("right", "0", "important");
                    inline.setProperty("width", "12px", "important");
                    inline.setProperty("height", "100%", "important");
                    inline.setProperty("z-index", "2147483647", "important");
                    inline.setProperty("pointer-events", "none", "important");
                    inline.setProperty("display", "block", "important");
                    inline.setProperty("margin", "0", "important");
                    inline.setProperty("padding", "0", "important");
                    inline.setProperty("background", "transparent", "important");

                    var shadow = host.attachShadow ? host.attachShadow({ mode: "closed" }) : host;
                    var shadowStyle = document.createElement("style");
                    shadowStyle.textContent =
                        ".thumb { position: absolute; top: 0; right: 4px; width: 4px; min-height: 16px;" +
                        " border-radius: 2px; background-color: #8C8C8C; opacity: 0; pointer-events: none;" +
                        " transition: opacity 0.1s ease, background-color 0.15s ease; }" +
                        ".thumb.visible { opacity: 1; pointer-events: auto; }" +
                        ".thumb:hover, .thumb.dragging { background-color: #404040; }";
                    var thumb = document.createElement("div");
                    thumb.className = "thumb";
                    shadow.appendChild(shadowStyle);
                    shadow.appendChild(thumb);
                    document.documentElement.appendChild(host);
                    epubScrollbarHost = host;
                    epubScrollbarThumb = thumb;

                    thumb.addEventListener("pointerdown", function (event) {
                        if (event.button !== undefined && event.button !== 0) {
                            return;
                        }
                        if (!thumb.classList.contains("visible")) {
                            return;
                        }
                        var scroller = getOverlayScroller();
                        if (!isScrollable(scroller)) {
                            return;
                        }
                        epubScrollbarDragging = true;
                        epubScrollbarScroller = scroller;
                        epubScrollbarDragStartY = event.clientY;
                        epubScrollbarDragStartTop = scroller.scrollTop;
                        thumb.classList.add("dragging");
                        if (thumb.setPointerCapture) {
                            thumb.setPointerCapture(event.pointerId);
                        }
                        window.clearTimeout(epubScrollbarHideTimer);
                        event.preventDefault();
                        event.stopPropagation();
                    });

                    thumb.addEventListener("pointermove", function (event) {
                        if (!epubScrollbarDragging) {
                            return;
                        }
                        var scroller = epubScrollbarScroller || getOverlayScroller();
                        if (!scroller) {
                            return;
                        }
                        var viewport = scroller.clientHeight;
                        var content = scroller.scrollHeight;
                        if (viewport <= 0 || content <= viewport + 1) {
                            return;
                        }
                        var maxScroll = content - viewport;
                        var thumbHeight = Math.max(16, (viewport * viewport) / content);
                        var maxThumbTop = Math.max(1, viewport - thumbHeight);
                        var deltaY = event.clientY - epubScrollbarDragStartY;
                        var nextTop = epubScrollbarDragStartTop + (deltaY / maxThumbTop) * maxScroll;
                        scroller.scrollTop = Math.max(0, Math.min(maxScroll, nextTop));
                        updateEpubScrollbar(scroller);
                        event.preventDefault();
                    });

                    thumb.addEventListener("pointerup", finishEpubScrollbarDrag);
                    thumb.addEventListener("pointercancel", finishEpubScrollbarDrag);
                    thumb.addEventListener("lostpointercapture", function () {
                        if (epubScrollbarDragging) {
                            finishEpubScrollbarDrag(null);
                        }
                    });

                    document.addEventListener("pointermove", function () {
                        if (!epubScrollbarHovered) {
                            epubScrollbarHovered = true;
                            window.clearTimeout(epubScrollbarHideTimer);
                            showEpubScrollbar();
                        }
                    }, { passive: true });
                    document.documentElement.addEventListener("pointerleave", function () {
                        epubScrollbarHovered = false;
                        if (!epubScrollbarDragging) {
                            scheduleEpubScrollbarHide(100);
                        }
                    });
                    window.addEventListener("blur", function () {
                        epubScrollbarHovered = false;
                        if (!epubScrollbarDragging) {
                            scheduleEpubScrollbarHide(100);
                        }
                    });

                    window.addEventListener("resize", function () {
                        updateEpubScrollbar();
                    }, { passive: true });
                    if (window.ResizeObserver) {
                        var overlayObserver = new ResizeObserver(function () {
                            updateEpubScrollbar();
                        });
                        overlayObserver.observe(document.documentElement);
                        if (document.body) {
                            overlayObserver.observe(document.body);
                        }
                    }
                }

                function getRelativePath() {
                    var path = window.location.pathname || "";
                    while (path.charAt(0) === "/") {
                        path = path.substring(1);
                    }
                    try {
                        return decodeURIComponent(path);
                    } catch (e) {
                        return path;
                    }
                }

                function computeRatio(el) {
                    if (!isScrollable(el)) {
                        return 0;
                    }
                    var max = el.scrollHeight - el.clientHeight;
                    if (max <= 0) {
                        return 0;
                    }
                    if (el.scrollTop + el.clientHeight >= el.scrollHeight - 1) {
                        return 1;
                    }
                    return Math.min(1, Math.max(0, el.scrollTop / max));
                }

                function hasDirectContent(node) {
                    var tag = node.tagName;
                    if (tag === "IMG" || tag === "SVG" || tag === "IMAGE" || tag === "HR" ||
                        tag === "PICTURE" || tag === "VIDEO" || tag === "CANVAS") {
                        return true;
                    }
                    for (var i = 0; i < node.childNodes.length; i++) {
                        var child = node.childNodes[i];
                        if (child.nodeType === 3 && child.nodeValue && child.nodeValue.trim().length > 0) {
                            return true;
                        }
                    }
                    return false;
                }

                function getDepth(node, root) {
                    var depth = 0;
                    var current = node;
                    while (current && current !== root) {
                        depth++;
                        current = current.parentElement;
                    }
                    return depth;
                }

                function findAnchorElement(el) {
                    var body = document.body;
                    if (!body) {
                        return null;
                    }

                    var probeY = getViewportTop(el) + 1;
                    var all = body.querySelectorAll("*");
                    var bestCovering = null;
                    var bestCoveringDepth = -1;
                    var nextElement = null;
                    var nextTop = Infinity;

                    for (var i = 0; i < all.length; i++) {
                        var node = all[i];
                        var rect = node.getBoundingClientRect();
                        if (rect.width <= 0 || rect.height <= 0) {
                            continue;
                        }
                        if (rect.bottom <= probeY) {
                            continue;
                        }

                        var style = window.getComputedStyle(node);
                        if (style.display === "none" || style.visibility === "hidden" ||
                            style.position === "fixed") {
                            continue;
                        }

                        if (rect.top <= probeY) {
                            var depth = getDepth(node, body);
                            if (depth > bestCoveringDepth) {
                                bestCoveringDepth = depth;
                                bestCovering = node;
                            }
                        } else if (rect.top < nextTop) {
                            nextTop = rect.top;
                            nextElement = node;
                        }
                    }

                    if (bestCovering && hasDirectContent(bestCovering)) {
                        return bestCovering;
                    }
                    return nextElement || bestCovering;
                }

                function getElementPath(el) {
                    var body = document.body;
                    if (!body || !el) {
                        return "";
                    }

                    var path = [];
                    var current = el;
                    while (current && current !== body && current.nodeType === 1) {
                        var parent = current.parentElement;
                        if (!parent) {
                            return "";
                        }

                        var index = 0;
                        var sibling = parent.firstElementChild;
                        while (sibling && sibling !== current) {
                            index++;
                            sibling = sibling.nextElementSibling;
                        }
                        if (!sibling) {
                            return "";
                        }

                        path.unshift(index);
                        current = parent;
                    }

                    return current === body ? path.join("/") : "";
                }

                function resolveElementPath(path) {
                    if (typeof path !== "string" || path.length === 0) {
                        return null;
                    }

                    var parts = path.split("/");
                    var current = document.body;
                    if (!current) {
                        return null;
                    }

                    for (var i = 0; i < parts.length; i++) {
                        if (!/^\d+$/.test(parts[i])) {
                            return null;
                        }
                        var index = parseInt(parts[i], 10);
                        if (!current.children || index < 0 || index >= current.children.length) {
                            return null;
                        }
                        current = current.children[index];
                    }

                    return current && current.nodeType === 1 ? current : null;
                }

                function postLocation(el) {
                    var ratio = computeRatio(el || getScrollingElement());
                    var anchor = findAnchorElement(el);
                    var anchorPath = anchor ? getElementPath(anchor) : "";
                    var anchorOffset = anchor && anchorPath
                        ? getViewportTop(el) - anchor.getBoundingClientRect().top
                        : 0;
                    if (window.chrome && window.chrome.webview) {
                        window.chrome.webview.postMessage({
                            type: "epub-location-changed",
                            scrollRatio: ratio,
                            href: getRelativePath(),
                            anchorPath: anchorPath,
                            anchorOffset: anchorOffset
                        });
                    }
                }

                window.__readerEpubGetPosition = function () {
                    var el = getScrollingElement();
                    var ratio = computeRatio(el);
                    var anchor = findAnchorElement(el);
                    var anchorPath = anchor ? getElementPath(anchor) : "";
                    var anchorOffset = anchor && anchorPath
                        ? getViewportTop(el) - anchor.getBoundingClientRect().top
                        : 0;
                    return {
                        ratio: ratio,
                        href: getRelativePath(),
                        anchorPath: anchorPath,
                        anchorOffset: anchorOffset
                    };
                };

                function suppressReporting(ms) {
                    suppressReport = true;
                    window.clearTimeout(suppressTimer);
                    suppressTimer = window.setTimeout(function () {
                        suppressReport = false;
                    }, ms);
                }

                function onScroll(event) {
                    var target = event && event.target;
                    var el = isScrollable(target) ? target : getScrollingElement();
                    if (restoreEndSpacer && isDocumentScroller(el)) {
                        var spacerHeight = restoreEndSpacer.offsetHeight;
                        var naturalMax = Math.max(0, el.scrollHeight - spacerHeight - el.clientHeight);
                        if (el.scrollTop <= naturalMax + 0.5) {
                            removeRestoreEndSpacer();
                        }
                    }
                    updateEpubScrollbar(el);
                    if (suppressReport) {
                        return;
                    }
                    showEpubScrollbar(el);
                    window.clearTimeout(reportTimer);
                    reportTimer = window.setTimeout(function () {
                        postLocation(el);
                    }, 150);
                }

                installEpubScrollbar();
                document.addEventListener("scroll", onScroll, true);

                var boundaryWheelDirection = 0;
                var boundaryWheelAt = 0;
                window.addEventListener("wheel", function (event) {
                    if (event.ctrlKey) {
                        return;
                    }
                    var deltaX = event.deltaX || 0;
                    var deltaY = event.deltaY || 0;
                    if (deltaY === 0 || Math.abs(deltaX) > Math.abs(deltaY)) {
                        return;
                    }
                    var scroller = getScrollingElement();
                    if (!scroller) {
                        return;
                    }
                    var direction = deltaY > 0 ? 1 : -1;
                    var atBottom = scroller.scrollTop + scroller.clientHeight >= scroller.scrollHeight - 1;
                    var atTop = scroller.scrollTop <= 1;
                    if ((direction > 0 && atBottom) || (direction < 0 && atTop)) {
                        var now = performance.now();
                        if (boundaryWheelDirection !== direction || now - boundaryWheelAt > 400) {
                            boundaryWheelDirection = direction;
                            boundaryWheelAt = now;
                            if (window.chrome && window.chrome.webview) {
                                window.chrome.webview.postMessage({ type: "chapter-boundary", direction: direction });
                            }
                        }
                    } else {
                        boundaryWheelDirection = 0;
                    }
                }, { passive: true, capture: true });

                var restore = {{restorePayload}};
                var isStaged = {{stagedJson}};
                var restoreCancelled = false;
                var restoreObserver = null;
                var restoreEndSpacer = null;

                function removeRestoreEndSpacer() {
                    if (restoreEndSpacer && restoreEndSpacer.parentNode) {
                        restoreEndSpacer.parentNode.removeChild(restoreEndSpacer);
                    }
                    restoreEndSpacer = null;
                }

                function setRestoreScrollTop(el, targetScrollTop) {
                    var target = Math.max(0, targetScrollTop);
                    if (!isDocumentScroller(el)) {
                        el.scrollTop = target;
                        return;
                    }
                    if (restoreEndSpacer) {
                        removeRestoreEndSpacer();
                    }
                    var naturalMax = Math.max(0, el.scrollHeight - el.clientHeight);
                    if (target > naturalMax + 0.5) {
                        var spacer = document.createElement("div");
                        spacer.setAttribute("data-reader-end-spacer", "1");
                        spacer.style.cssText =
                            "display:block;width:0;height:0;margin:0;padding:0;border:0;pointer-events:none;visibility:hidden;";
                        (document.body || document.documentElement).appendChild(spacer);
                        if (el.scrollHeight <= el.clientHeight + 0.5) {
                            spacer.style.height = Math.ceil(target + el.clientHeight) + "px";
                            var contentHeight = el.scrollHeight - spacer.offsetHeight;
                            var needed = target + el.clientHeight - contentHeight + 1;
                            spacer.style.height = Math.ceil(Math.max(1, needed)) + "px";
                        } else {
                            spacer.style.height = Math.ceil(target - naturalMax + 1) + "px";
                        }
                        restoreEndSpacer = spacer;
                    }
                    el.scrollTop = target;
                }

                function hasRestorePosition() {
                    return restore.ratio > 0 ||
                        (typeof restore.anchorPath === "string" && restore.anchorPath.length > 0 &&
                            Number.isFinite(restore.anchorOffset));
                }

                function cancelRestore() {
                    restoreCancelled = true;
                    if (suppressReport) {
                        suppressReport = false;
                        window.clearTimeout(suppressTimer);
                    }
                    if (restoreObserver) {
                        try {
                            restoreObserver.disconnect();
                        } catch (e) {
                        }
                        restoreObserver = null;
                    }
                }

                function applyRestore() {
                    if (!hasRestorePosition() || restoreCancelled) {
                        return;
                    }

                    suppressReporting(600);
                    var el = getScrollingElement();
                    if (!isScrollable(el) && !isDocumentScroller(el)) {
                        return;
                    }

                    if (typeof restore.anchorPath === "string" && restore.anchorPath.length > 0 &&
                        Number.isFinite(restore.anchorOffset)) {
                        var anchor = resolveElementPath(restore.anchorPath);
                        if (anchor) {
                            var rect = anchor.getBoundingClientRect();
                            if (rect.width > 0 || rect.height > 0) {
                                var currentOffset = getViewportTop(el) - rect.top;
                                var delta = restore.anchorOffset - currentOffset;
                                if (Number.isFinite(delta)) {
                                    setRestoreScrollTop(el, Math.max(0, el.scrollTop + delta));
                                    return;
                                }
                            }
                        }
                    }

                    if (restore.ratio > 0) {
                        var spacerHeight = restoreEndSpacer ? restoreEndSpacer.offsetHeight : 0;
                        var max = el.scrollHeight - spacerHeight - el.clientHeight;
                        if (max > 0) {
                            setRestoreScrollTop(el, restore.ratio * max);
                        }
                    }
                }

                function scheduleRestore() {
                    if (!hasRestorePosition() || restoreCancelled) {
                        return;
                    }
                    window.requestAnimationFrame(applyRestore);
                }

                if (hasRestorePosition()) {
                    applyRestore();
                    scheduleRestore();
                    window.addEventListener("load", scheduleRestore, { once: true });
                    if (document.fonts && document.fonts.ready) {
                        document.fonts.ready.then(scheduleRestore);
                    }
                    document.addEventListener("load", function (event) {
                        if (event.target && event.target.tagName === "IMG") {
                            scheduleRestore();
                        }
                    }, true);

                    if (window.ResizeObserver) {
                        restoreObserver = new ResizeObserver(function () {
                            scheduleRestore();
                        });
                        if (document.documentElement) {
                            restoreObserver.observe(document.documentElement);
                        }
                        if (document.body) {
                            restoreObserver.observe(document.body);
                        }
                        window.setTimeout(function () {
                            if (restoreObserver) {
                                try {
                                    restoreObserver.disconnect();
                                } catch (e) {
                                }
                                restoreObserver = null;
                            }
                        }, 5000);
                    }

                    window.setTimeout(scheduleRestore, 250);
                    window.setTimeout(scheduleRestore, 700);
                    window.setTimeout(scheduleRestore, 1200);
                    window.setTimeout(scheduleRestore, 2500);

                    window.addEventListener("wheel", cancelRestore, { passive: true });
                    window.addEventListener("touchstart", cancelRestore, { passive: true });
                    window.addEventListener("pointerdown", cancelRestore, { passive: true, capture: true });
                    window.addEventListener("keydown", cancelRestore, true);
                }

                if (isStaged) {
                    var stagedReadyPosted = false;
                    function postStagedReady() {
                        if (stagedReadyPosted) {
                            return;
                        }
                        applyRestore();
                        window.requestAnimationFrame(function () {
                            if (stagedReadyPosted) {
                                return;
                            }
                            applyRestore();
                            stagedReadyPosted = true;
                            if (window.chrome && window.chrome.webview) {
                                window.chrome.webview.postMessage({
                                    type: "epub-single-ready",
                                    href: getRelativePath()
                                });
                            }
                        });
                    }
                    var stagedLoadPromise;
                    if (document.readyState === "complete") {
                        stagedLoadPromise = Promise.resolve();
                    } else {
                        stagedLoadPromise = new Promise(function (resolve) {
                            window.addEventListener("load", resolve, { once: true });
                        });
                    }
                    var stagedFontsPromise = document.fonts && document.fonts.ready
                        ? document.fonts.ready.catch(function () { })
                        : Promise.resolve();
                    Promise.all([stagedLoadPromise, stagedFontsPromise]).then(postStagedReady);
                    window.setTimeout(postStagedReady, 1200);
                }

                return true;
            })()
            """;
    }

    private static string BuildEpubContinuousFrameScript(int chapterIndex, EpubRestoreState restore, bool isInitial)
    {
        var ratio = double.IsFinite(restore.Ratio) ? Math.Clamp(restore.Ratio, 0.0, 1.0) : 0.0;
        var anchorPath = SanitizeAnchorPath(restore.AnchorPath);
        var hasAnchor = anchorPath.Length > 0 &&
                        double.IsFinite(restore.AnchorOffset) &&
                        Math.Abs(restore.AnchorOffset) < 1_000_000;
        var restorePayload = JsonSerializer.Serialize(new
        {
            ratio,
            anchorPath = hasAnchor ? anchorPath : null,
            anchorOffset = hasAnchor ? restore.AnchorOffset : 0.0
        });
        var isInitialJson = isInitial ? "true" : "false";
        return $$"""
            (function () {
                if (window.location.hostname !== "book.local") {
                    return false;
                }
                if (window.__readerEpubContinuousInstalled) {
                    return true;
                }
                window.__readerEpubContinuousInstalled = true;

                var scrollbarStyle = document.createElement("style");
                scrollbarStyle.setAttribute("data-reader-continuous-scrollbar-style", "1");
                scrollbarStyle.textContent =
                    "html, body { scrollbar-width: none !important; -ms-overflow-style: none !important; }" +
                    "html::-webkit-scrollbar, body::-webkit-scrollbar { display: none !important; width: 0 !important; height: 0 !important; }";
                (document.head || document.documentElement).appendChild(scrollbarStyle);

                var chapterIndex = {{chapterIndex}};
                var restore = {{restorePayload}};
                var isInitial = {{isInitialJson}};
                var lastHeight = -1;
                var initialReadyPosted = false;

                function post(message) {
                    if (window.chrome && window.chrome.webview) {
                        window.chrome.webview.postMessage(message);
                    }
                }

                function getContentHeight() {
                    var doc = document.documentElement;
                    var body = document.body;
                    var height = doc ? doc.scrollHeight : 0;
                    if (body) {
                        height = Math.max(height, body.scrollHeight);
                        var rect = body.getBoundingClientRect();
                        if (rect && Number.isFinite(rect.bottom)) {
                            height = Math.max(height, Math.ceil(rect.bottom + (window.scrollY || 0)));
                        }
                    }
                    return Math.max(1, Math.ceil(height));
                }

                function hasDirectContent(node) {
                    var tag = node.tagName;
                    if (tag === "IMG" || tag === "SVG" || tag === "IMAGE" || tag === "HR" ||
                        tag === "PICTURE" || tag === "VIDEO" || tag === "CANVAS") {
                        return true;
                    }
                    for (var i = 0; i < node.childNodes.length; i++) {
                        var child = node.childNodes[i];
                        if (child.nodeType === 3 && child.nodeValue && child.nodeValue.trim().length > 0) {
                            return true;
                        }
                    }
                    return false;
                }

                function getDepth(node, root) {
                    var depth = 0;
                    var current = node;
                    while (current && current !== root) {
                        depth++;
                        current = current.parentElement;
                    }
                    return depth;
                }

                function findAnchorElement(probeY) {
                    var body = document.body;
                    if (!body) {
                        return null;
                    }

                    var all = body.querySelectorAll("*");
                    var bestCovering = null;
                    var bestCoveringDepth = -1;
                    var nextElement = null;
                    var nextTop = Infinity;

                    for (var i = 0; i < all.length; i++) {
                        var node = all[i];
                        var rect = node.getBoundingClientRect();
                        if (rect.width <= 0 || rect.height <= 0) {
                            continue;
                        }
                        if (rect.bottom <= probeY) {
                            continue;
                        }

                        var style = window.getComputedStyle(node);
                        if (style.display === "none" || style.visibility === "hidden" ||
                            style.position === "fixed") {
                            continue;
                        }

                        if (rect.top <= probeY) {
                            var depth = getDepth(node, body);
                            if (depth > bestCoveringDepth) {
                                bestCoveringDepth = depth;
                                bestCovering = node;
                            }
                        } else if (rect.top < nextTop) {
                            nextTop = rect.top;
                            nextElement = node;
                        }
                    }

                    if (bestCovering && hasDirectContent(bestCovering)) {
                        return bestCovering;
                    }
                    return nextElement || bestCovering;
                }

                function getElementPath(el) {
                    var body = document.body;
                    if (!body || !el) {
                        return "";
                    }

                    var path = [];
                    var current = el;
                    while (current && current !== body && current.nodeType === 1) {
                        var parent = current.parentElement;
                        if (!parent) {
                            return "";
                        }

                        var index = 0;
                        var sibling = parent.firstElementChild;
                        while (sibling && sibling !== current) {
                            index++;
                            sibling = sibling.nextElementSibling;
                        }
                        if (!sibling) {
                            return "";
                        }

                        path.unshift(index);
                        current = parent;
                    }

                    return current === body ? path.join("/") : "";
                }

                function resolveElementPath(path) {
                    if (typeof path !== "string" || path.length === 0) {
                        return null;
                    }

                    var parts = path.split("/");
                    var current = document.body;
                    if (!current) {
                        return null;
                    }

                    for (var i = 0; i < parts.length; i++) {
                        if (!/^\d+$/.test(parts[i])) {
                            return null;
                        }
                        var index = parseInt(parts[i], 10);
                        if (!current.children || index < 0 || index >= current.children.length) {
                            return null;
                        }
                        current = current.children[index];
                    }

                    return current && current.nodeType === 1 ? current : null;
                }

                function getRestoreAnchorTop() {
                    if (typeof restore.anchorPath === "string" && restore.anchorPath.length > 0 &&
                        Number.isFinite(restore.anchorOffset)) {
                        var anchor = resolveElementPath(restore.anchorPath);
                        if (anchor) {
                            var rect = anchor.getBoundingClientRect();
                            if (rect.width > 0 || rect.height > 0) {
                                return Math.max(0, rect.top + restore.anchorOffset);
                            }
                        }
                    }
                    return null;
                }

                function postInitialReady() {
                    if (!isInitial || initialReadyPosted) {
                        return;
                    }
                    var height = getContentHeight();
                    lastHeight = height;
                    initialReadyPosted = true;
                    post({
                        type: "epub-continuous-ready",
                        chapterIndex: chapterIndex,
                        height: height,
                        restoreAnchorTop: getRestoreAnchorTop(),
                        restoreRatio: restore.ratio
                    });
                }

                function measure() {
                    var height = getContentHeight();
                    if (height === lastHeight) {
                        return;
                    }
                    lastHeight = height;
                    if (isInitial && !initialReadyPosted) {
                        return;
                    }
                    post({
                        type: "epub-continuous-height",
                        chapterIndex: chapterIndex,
                        height: height
                    });
                }

                window.__readerEpubContinuous = {
                    measure: measure,
                    getPosition: function (localTop) {
                        var anchor = findAnchorElement(localTop + 1);
                        var anchorPath = anchor ? getElementPath(anchor) : "";
                        var anchorOffset = 0;
                        if (anchor && anchorPath) {
                            anchorOffset = localTop - anchor.getBoundingClientRect().top;
                        }
                        return {
                            anchorPath: anchorPath,
                            anchorOffset: anchorOffset,
                            height: getContentHeight()
                        };
                    }
                };

                if (isInitial) {
                    var loadPromise;
                    if (document.readyState === "complete") {
                        loadPromise = Promise.resolve();
                    } else {
                        loadPromise = new Promise(function (resolve) {
                            window.addEventListener("load", resolve, { once: true });
                        });
                    }
                    var fontsPromise = document.fonts && document.fonts.ready
                        ? document.fonts.ready.catch(function () { })
                        : Promise.resolve();
                    Promise.all([loadPromise, fontsPromise]).then(postInitialReady);
                    window.setTimeout(postInitialReady, 1200);
                } else {
                    measure();
                }

                document.addEventListener("load", function (event) {
                    if (event.target && event.target.tagName === "IMG") {
                        measure();
                    }
                }, true);
                if (window.ResizeObserver) {
                    var observer = new ResizeObserver(function () {
                        measure();
                    });
                    if (document.documentElement) {
                        observer.observe(document.documentElement);
                    }
                    if (document.body) {
                        observer.observe(document.body);
                    }
                }
                if (document.fonts && document.fonts.ready) {
                    document.fonts.ready.then(measure);
                }
                window.setTimeout(measure, 250);
                measure();
                return true;
            })()
            """;
    }

    private void CoreWebView2_FrameNavigationStarting(CoreWebView2 sender, CoreWebView2NavigationStartingEventArgs args)
    {
        if (!Uri.TryCreate(args.Uri, UriKind.Absolute, out var uri))
        {
            return;
        }

        _lastFrameNavigationUri = uri;

        if (string.Equals(uri.Host, BookHostName, StringComparison.OrdinalIgnoreCase))
        {
            if (VM is { } currentVm && currentVm.Settings.IsContinuousReadingEnabled)
            {
                return;
            }

            OnEpubFrameNavigating(uri);
            return;
        }

        if (string.Equals(uri.Host, ReaderHostName, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(uri.Scheme, "about", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        args.Cancel = true;
        if (uri.Scheme == Uri.UriSchemeHttp ||
            uri.Scheme == Uri.UriSchemeHttps ||
            string.Equals(uri.Scheme, "mailto", StringComparison.OrdinalIgnoreCase))
        {
            _ = Launcher.LaunchUriAsync(uri);
        }
    }

    private void CoreWebView2_FrameNavigationCompleted(CoreWebView2 sender, CoreWebView2NavigationCompletedEventArgs args)
    {
        if (VM?.Settings.IsContinuousReadingEnabled == true)
        {
            return;
        }
        if (!args.IsSuccess &&
            _lastFrameNavigationUri is { } uri &&
            string.Equals(uri.Host, BookHostName, StringComparison.OrdinalIgnoreCase))
        {
            _ = ShowEpubErrorAsync(LocalizationService.Instance["Reader.EpubLoadError"]);
        }
    }

    private void CoreWebView2_NewWindowRequested(CoreWebView2 sender, CoreWebView2NewWindowRequestedEventArgs args)
    {
        args.Handled = true;
        if (!Uri.TryCreate(args.Uri, UriKind.Absolute, out var uri))
        {
            return;
        }

        if (string.Equals(uri.Host, BookHostName, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (uri.Scheme == Uri.UriSchemeHttp ||
            uri.Scheme == Uri.UriSchemeHttps ||
            string.Equals(uri.Scheme, "mailto", StringComparison.OrdinalIgnoreCase))
        {
            _ = Launcher.LaunchUriAsync(uri);
        }
    }

    private void OnEpubContinuousFrameNavigation(CoreWebView2NavigationStartingEventArgs args)
    {
        if (!Uri.TryCreate(args.Uri, UriKind.Absolute, out var uri) ||
            !string.Equals(uri.Host, BookHostName, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        args.Cancel = true;
        if (BookLibrary.Instance.CurrentBook is not { Format: BookFormat.Epub } book ||
            VM is not { } vm ||
            !vm.Settings.IsContinuousReadingEnabled)
        {
            return;
        }

        var path = Uri.UnescapeDataString(uri.AbsolutePath).TrimStart('/');
        var current = vm.SelectedChapter;
        if (current != null && string.Equals(current.Href, path, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var target = book.Chapters.FirstOrDefault(c =>
            string.Equals(c.Href, path, StringComparison.OrdinalIgnoreCase));
        if (target == null)
        {
            return;
        }

        vm.IsProgrammaticChapterSelection = true;
        try
        {
            vm.SelectedChapter = target;
        }
        finally
        {
            vm.IsProgrammaticChapterSelection = false;
        }
    }

    private void OnEpubFrameNavigating(Uri uri)
    {
        if (BookLibrary.Instance.CurrentBook is not { Format: BookFormat.Epub } book) return;
        if (VM is not { } vm) return;

        var path = Uri.UnescapeDataString(uri.AbsolutePath).TrimStart('/');
        var current = vm.SelectedChapter;
        if (current != null && string.Equals(current.Href, path, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var target = book.Chapters.FirstOrDefault(c =>
            string.Equals(c.Href, path, StringComparison.OrdinalIgnoreCase));
        if (target == null)
        {
            return;
        }

        _epubRestore = EpubRestoreState.Empty;
        _pendingEpubRestore = EpubRestoreState.Empty;
        _suppressChapterReload = true;
        try
        {
            vm.SelectedChapter = target;
        }
        finally
        {
            _suppressChapterReload = false;
        }
    }

    private async Task ShowEpubChapterAsync(string contentRoot, string url, EpubRestoreState restore)
    {
        ResetEpubContinuousState();
        var ratio = double.IsFinite(restore.Ratio)
            ? Math.Clamp(restore.Ratio, 0.0, 1.0)
            : 0.0;
        var anchorPath = SanitizeAnchorPath(restore.AnchorPath);
        var hasAnchor = anchorPath.Length > 0 &&
                        double.IsFinite(restore.AnchorOffset) &&
                        Math.Abs(restore.AnchorOffset) < 1_000_000;
        _epubRestore = new EpubRestoreState(
            ratio,
            hasAnchor ? anchorPath : null,
            hasAnchor ? restore.AnchorOffset : 0.0);
        if (_readerWebHost.CoreWebView2 == null)
        {
            return;
        }

        try
        {
            _readerWebHost.CoreWebView2.SetVirtualHostNameToFolderMapping(
                BookHostName,
                contentRoot,
                CoreWebView2HostResourceAccessKind.DenyCors);
            var json = JsonSerializer.Serialize(url);
            await _readerWebHost.ExecuteScriptAsync(
                $"window.readerEngine && window.readerEngine.showEpubChapter({json})");
            _epubViewMode = EpubViewMode.Single;
        }
        catch (Exception ex)
        {
            _chapterBoundaryNavigationPending = false;
            _epubViewMode = EpubViewMode.None;
            Debug.WriteLine($"EPUB 章节渲染失败: {ex}");
        }
    }

    private async Task ShowEpubContinuousChapterAsync(
        string contentRoot,
        int chapterIndex,
        string url,
        EpubRestoreState restore,
        bool hasPrevious,
        bool hasNext)
    {
        ResetEpubContinuousState();
        var ratio = double.IsFinite(restore.Ratio)
            ? Math.Clamp(restore.Ratio, 0.0, 1.0)
            : 0.0;
        var anchorPath = SanitizeAnchorPath(restore.AnchorPath);
        var hasAnchor = anchorPath.Length > 0 &&
                        double.IsFinite(restore.AnchorOffset) &&
                        Math.Abs(restore.AnchorOffset) < 1_000_000;
        _pendingEpubContinuousRestore = new EpubRestoreState(
            ratio,
            hasAnchor ? anchorPath : null,
            hasAnchor ? restore.AnchorOffset : 0.0);
        _pendingEpubContinuousRestoreChapter = chapterIndex;

        if (_readerWebHost.CoreWebView2 == null)
        {
            return;
        }

        try
        {
            _readerWebHost.CoreWebView2.SetVirtualHostNameToFolderMapping(
                BookHostName,
                contentRoot,
                CoreWebView2HostResourceAccessKind.DenyCors);
            var json = JsonSerializer.Serialize(url);
            var hasPreviousJson = hasPrevious ? "true" : "false";
            var hasNextJson = hasNext ? "true" : "false";
            await _readerWebHost.ExecuteScriptAsync(
                $"window.readerEngine && window.readerEngine.showEpubContinuousChapter({chapterIndex}, {json}, {hasPreviousJson}, {hasNextJson})");
            _epubViewMode = EpubViewMode.Continuous;
        }
        catch (Exception ex)
        {
            ResetEpubContinuousState();
            _epubViewMode = EpubViewMode.None;
            Debug.WriteLine($"EPUB 连续章节渲染失败: {ex}");
        }
    }

    private void OnEpubLocationChanged(string? href, double ratio, string? anchorPath, double anchorOffset)
    {
        if (VM is not { } vm) return;
        if (BookLibrary.Instance.CurrentBook is not { Format: BookFormat.Epub } book ||
            book.Chapters.Count == 0)
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(href))
        {
            string decoded;
            try
            {
                decoded = Uri.UnescapeDataString(href);
            }
            catch
            {
                decoded = href;
            }

            decoded = decoded.Replace('\\', '/').TrimStart('/');
            var chapterIndex = Math.Clamp(book.CurrentChapterIndex, 0, book.Chapters.Count - 1);
            var chapter = book.Chapters[chapterIndex];
            if (!string.Equals(decoded, chapter.Href, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
        }

        var clamped = double.IsFinite(ratio) ? Math.Clamp(ratio, 0.0, 1.0) : 0.0;
        var sanitizedPath = SanitizeAnchorPath(anchorPath);
        if (sanitizedPath.Length > 0 &&
            (!double.IsFinite(anchorOffset) || Math.Abs(anchorOffset) >= 1_000_000))
        {
            sanitizedPath = "";
        }
        var offset = sanitizedPath.Length > 0 ? anchorOffset : 0.0;

        var ratioChanged = Math.Abs(book.CurrentEpubScrollRatio - clamped) >= 0.00005;
        var anchorChanged =
            !string.Equals(book.CurrentEpubAnchorPath, sanitizedPath, StringComparison.Ordinal) ||
            (sanitizedPath.Length > 0 &&
             Math.Abs(book.CurrentEpubAnchorOffset - offset) >= 0.25);
        if (!ratioChanged && !anchorChanged)
        {
            return;
        }

        book.CurrentEpubScrollRatio = clamped;
        book.CurrentEpubAnchorPath = sanitizedPath;
        book.CurrentEpubAnchorOffset = offset;
        vm.RefreshReadingProgress();
        BookLibrary.Instance.SaveDebounced();
    }

    private async Task ShowEpubErrorAsync(string message)
    {
        _chapterBoundaryNavigationPending = false;
        _epubViewMode = EpubViewMode.None;
        if (_readerWebHost.CoreWebView2 == null || !_isWebReady)
        {
            return;
        }

        try
        {
            var json = JsonSerializer.Serialize(message);
            await _readerWebHost.ExecuteScriptAsync(
                $"window.readerEngine && window.readerEngine.showEpubError({json})");
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"EPUB 错误提示失败: {ex}");
        }
    }

    private static string BuildEpubUrl(BookChapter chapter, bool includeAnchor = true)
    {
        var href = chapter.Href.Replace('\\', '/').TrimStart('/');
        var segments = href
            .Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Select(Uri.EscapeDataString);
        var url = $"https://{BookHostName}/" + string.Join("/", segments);
        if (includeAnchor && !string.IsNullOrWhiteSpace(chapter.Anchor))
        {
            url += "#" + Uri.EscapeDataString(chapter.Anchor);
        }
        return url;
    }

    private void OnLocationChanged(int paragraphIndex, double? paragraphOffset, int? chapterIndex = null)
    {
        if (VM is not { } vm) return;

        var book = BookLibrary.Instance.CurrentBook;
        if (book == null) return;

        if (chapterIndex is { } continuousChapter &&
            vm.Settings.IsContinuousReadingEnabled &&
            book.Format == BookFormat.Txt)
        {
            var continuousIndex = Math.Max(0, paragraphIndex);
            double? continuousOffset = paragraphOffset is { } rawContinuousOffset &&
                                       double.IsFinite(rawContinuousOffset) &&
                                       Math.Abs(rawContinuousOffset) < 1_000_000
                ? rawContinuousOffset
                : null;
            var chapterChanged = book.CurrentChapterIndex != continuousChapter;
            var paragraphChanged = book.CurrentParagraphIndex != continuousIndex ||
                                   vm.CurrentParagraphIndex != continuousIndex;
            bool continuousOffsetChanged;
            if (book.CurrentTxtParagraphOffset is { } oldContinuousOffset &&
                continuousOffset is { } newContinuousOffset)
            {
                continuousOffsetChanged = Math.Abs(oldContinuousOffset - newContinuousOffset) >= 0.05;
            }
            else
            {
                continuousOffsetChanged =
                    book.CurrentTxtParagraphOffset is not null || continuousOffset is not null;
            }

            if (!chapterChanged && !paragraphChanged && !continuousOffsetChanged)
            {
                return;
            }

            _suppressChapterReload = true;
            try
            {
                vm.SyncContinuousTxtLocation(continuousChapter, continuousIndex, continuousOffset);
            }
            finally
            {
                _suppressChapterReload = false;
            }
            return;
        }

        var count = vm.Paragraphs.Count;
        if (count == 0) return;

        var index = Math.Clamp(paragraphIndex, 0, count - 1);
        double? offset = paragraphOffset is { } rawOffset &&
                         double.IsFinite(rawOffset) &&
                         Math.Abs(rawOffset) < 1_000_000
            ? rawOffset
            : null;

        var indexChanged = vm.CurrentParagraphIndex != index || book.CurrentParagraphIndex != index;
        bool offsetChanged;
        if (book.CurrentTxtParagraphOffset is { } oldOffset && offset is { } newOffset)
        {
            offsetChanged = Math.Abs(oldOffset - newOffset) >= 0.05;
        }
        else
        {
            offsetChanged = book.CurrentTxtParagraphOffset is not null || offset is not null;
        }

        if (!indexChanged && !offsetChanged)
        {
            return;
        }

        vm.CurrentParagraphIndex = index;
        book.CurrentParagraphIndex = index;
        book.CurrentTxtParagraphOffset = offset;
        BookLibrary.Instance.SaveDebounced();
    }

    private async void LoadCurrentChapter()
    {
        if (VM is not { } vm) return;
        if (_epubContinuousTransitionStaged || _epubSingleTransitionStaged)
        {
            await CancelEpubStagedTransitionAsync();
        }

        var startAtEnd = vm.ConsumeChapterStartAtEnd();
        var book = BookLibrary.Instance.CurrentBook;
        if (book == null)
        {
            _epubViewMode = EpubViewMode.None;
            vm.Paragraphs.Clear();
            await RenderHtmlAsync(string.Empty, 0);
            return;
        }
        if (book.Chapters.Count == 0)
        {
            _epubViewMode = EpubViewMode.None;
            return;
        }

        if (book.Format == BookFormat.Epub)
        {
            vm.Paragraphs.Clear();
            var epubToken = ++_loadToken;
            var epubIndex = Math.Clamp(book.CurrentChapterIndex, 0, book.Chapters.Count - 1);
            var chapter = book.Chapters[epubIndex];
            if (string.IsNullOrWhiteSpace(book.ContentRoot) || !Directory.Exists(book.ContentRoot))
            {
                await ShowEpubErrorAsync(LocalizationService.Instance["Reader.EpubContentMissing"]);
                return;
            }

            var savedRatio = double.IsFinite(book.CurrentEpubScrollRatio)
                ? Math.Clamp(book.CurrentEpubScrollRatio, 0.0, 1.0)
                : 0.0;
            var savedRestore = startAtEnd
                ? new EpubRestoreState(1.0, null, 0.0)
                : new EpubRestoreState(savedRatio, book.CurrentEpubAnchorPath, book.CurrentEpubAnchorOffset);
            var url = BuildEpubUrl(chapter);
            if (vm.Settings.IsContinuousReadingEnabled)
            {
                _pendingHtml = null;
                _pendingStartAtEnd = false;
                _pendingEpubRoot = null;
                _pendingEpubUrl = null;
                _pendingEpubRestore = EpubRestoreState.Empty;
                await EnsureReaderInitializedAsync();
                await _webReadyTcs.Task;
                if (epubToken != _loadToken) return;
                await ShowEpubContinuousChapterAsync(
                    book.ContentRoot,
                    epubIndex,
                    BuildEpubUrl(chapter, includeAnchor: false),
                    savedRestore,
                    epubIndex > 0,
                    epubIndex < book.Chapters.Count - 1);
                return;
            }

            _pendingHtml = null;
            _pendingStartAtEnd = false;
            _pendingEpubRoot = book.ContentRoot;
            _pendingEpubUrl = url;
            _pendingEpubRestore = savedRestore;
            await EnsureReaderInitializedAsync();
            if (epubToken != _loadToken) return;
            if (_isWebReady)
            {
                await ShowEpubChapterAsync(book.ContentRoot, url, savedRestore);
            }
            return;
        }

        _epubViewMode = EpubViewMode.None;
        var chapterIndex = Math.Clamp(book.CurrentChapterIndex, 0, book.Chapters.Count - 1);
        if (vm.Settings.IsContinuousReadingEnabled)
        {
            var continuousToken = ++_loadToken;
            try
            {
                var firstChapter = Math.Max(0, chapterIndex - 1);
                var lastChapter = Math.Min(book.Chapters.Count - 1, chapterIndex + 1);
                var result = await Task.Run(() =>
                {
                    var chapterItems = new List<Dictionary<string, object?>>();
                    List<ReaderParagraph>? currentParagraphs = null;
                    for (var i = firstChapter; i <= lastChapter; i++)
                    {
                        var chapterParagraphs = TxtParser.ReadChapterParagraphs(book, i);
                        if (i == chapterIndex)
                        {
                            currentParagraphs = chapterParagraphs;
                        }
                        chapterItems.Add(new Dictionary<string, object?>
                        {
                            ["chapterIndex"] = i,
                            ["html"] = BuildTxtContinuousSectionHtml(i, chapterParagraphs)
                        });
                    }
                    return (chapterItems, currentParagraphs);
                });
                if (continuousToken != _loadToken) return;

                vm.Paragraphs.Clear();
                if (result.currentParagraphs != null)
                {
                    foreach (var paragraph in result.currentParagraphs)
                    {
                        vm.Paragraphs.Add(paragraph);
                    }
                }

                var savedIndex = result.currentParagraphs is { Count: > 0 }
                    ? Math.Clamp(book.CurrentParagraphIndex, 0, result.currentParagraphs.Count - 1)
                    : 0;
                double? savedOffset = book.CurrentTxtParagraphOffset is { } saved &&
                                      double.IsFinite(saved) &&
                                      Math.Abs(saved) < 1_000_000
                    ? saved
                    : null;
                _pendingHtml = null;
                _pendingStartAtEnd = false;
                _pendingEpubRoot = null;
                _pendingEpubUrl = null;
                _pendingEpubRestore = EpubRestoreState.Empty;
                await EnsureReaderInitializedAsync();
                await _webReadyTcs.Task;
                if (continuousToken != _loadToken) return;

                var chaptersJson = JsonSerializer.Serialize(result.chapterItems);
                var offsetJson = savedOffset is { } offset
                    ? offset.ToString("R", CultureInfo.InvariantCulture)
                    : "null";
                var hasMoreBefore = firstChapter > 0 ? "true" : "false";
                var hasMoreAfter = lastChapter < book.Chapters.Count - 1 ? "true" : "false";
                await _readerWebHost.ExecuteScriptAsync(
                    $"window.readerEngine && window.readerEngine.setContinuousContent({chaptersJson}, {chapterIndex}, {savedIndex}, {offsetJson}, {hasMoreBefore}, {hasMoreAfter})");
                _chapterBoundaryNavigationPending = false;
            }
            catch (Exception ex)
            {
                if (continuousToken != _loadToken) return;
                _chapterBoundaryNavigationPending = false;
                vm.Paragraphs.Clear();
                var errorParagraph = new ReaderParagraph
                {
                    Text = string.Format(vm.Loc["Reader.LoadError"], ex.Message)
                };
                vm.Paragraphs.Add(errorParagraph);
                await RenderParagraphsAsync(new[] { errorParagraph }, 0);
            }
            return;
        }

        var token = ++_loadToken;
        try
        {
            var paragraphs = await Task.Run(() => TxtParser.ReadChapterParagraphs(book, chapterIndex));
            if (token != _loadToken) return;

            vm.Paragraphs.Clear();
            foreach (var p in paragraphs)
            {
                vm.Paragraphs.Add(p);
            }

            var savedIndex = startAtEnd
                ? (paragraphs.Count > 0 ? paragraphs.Count - 1 : 0)
                : (paragraphs.Count > 0
                    ? Math.Clamp(book.CurrentParagraphIndex, 0, paragraphs.Count - 1)
                    : 0);
            double? savedOffset = !startAtEnd &&
                                  book.CurrentTxtParagraphOffset is { } saved &&
                                  double.IsFinite(saved) &&
                                  Math.Abs(saved) < 1_000_000
                ? saved
                : null;
            await RenderParagraphsAsync(paragraphs, savedIndex, savedOffset, startAtEnd);
        }
        catch (Exception ex)
        {
            if (token != _loadToken) return;
            _chapterBoundaryNavigationPending = false;
            vm.Paragraphs.Clear();
            var errorParagraph = new ReaderParagraph
            {
                Text = string.Format(vm.Loc["Reader.LoadError"], ex.Message)
            };
            vm.Paragraphs.Add(errorParagraph);
            await RenderParagraphsAsync(new[] { errorParagraph }, 0);
        }
    }

    private async Task RenderParagraphsAsync(
        IReadOnlyList<ReaderParagraph> paragraphs,
        int startParagraphIndex,
        double? startOffset = null,
        bool startAtEnd = false)
    {
        await RenderHtmlAsync(BuildChapterHtml(paragraphs), startParagraphIndex, startOffset, startAtEnd);
    }

    private async Task RenderHtmlAsync(string html, int startParagraphIndex, double? startOffset = null, bool startAtEnd = false)
    {
        _pendingEpubRoot = null;
        _pendingEpubUrl = null;
        _pendingEpubRestore = EpubRestoreState.Empty;
        _pendingHtml = html;
        _pendingStartIndex = startParagraphIndex;
        _pendingStartOffset = startOffset;
        _pendingStartAtEnd = startAtEnd;
        if (!_isWebReady)
        {
            return;
        }

        await ExecuteSetContentAsync(html, startParagraphIndex, startOffset, startAtEnd);
    }

    private async Task ExecuteSetContentAsync(string html, int startParagraphIndex, double? startOffset = null, bool startAtEnd = false)
    {
        if (_readerWebHost.CoreWebView2 == null)
        {
            _chapterBoundaryNavigationPending = false;
            return;
        }

        try
        {
            var json = JsonSerializer.Serialize(html);
            var offsetJson = startOffset is { } offset && double.IsFinite(offset)
                ? offset.ToString("R", CultureInfo.InvariantCulture)
                : "null";
            var startAtEndJson = startAtEnd ? "true" : "false";
            await _readerWebHost.ExecuteScriptAsync(
                $"window.readerEngine && window.readerEngine.setContent({json}, {startParagraphIndex}, {offsetJson}, {startAtEndJson})");
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"WebView2 渲染失败: {ex}");
        }
        finally
        {
            _chapterBoundaryNavigationPending = false;
        }
    }

    private static string BuildChapterHtml(IReadOnlyList<ReaderParagraph> paragraphs)
    {
        var builder = new StringBuilder();
        for (int i = 0; i < paragraphs.Count; i++)
        {
            var paragraph = paragraphs[i];
            if (string.IsNullOrEmpty(paragraph.Text))
            {
                continue;
            }

            var encoded = WebUtility.HtmlEncode(paragraph.Text);
            if (paragraph.IsTitle)
            {
                builder.Append("<h1 data-index=\"").Append(i).Append("\">").Append(encoded).Append("</h1>");
            }
            else
            {
                builder.Append("<p data-index=\"").Append(i).Append("\">").Append(encoded).Append("</p>");
            }
        }
        return builder.ToString();
    }

    private async void OnFilesDropped(IReadOnlyList<string> files)
    {
        if (VM is not { } vm || vm.IsImporting) return;

        vm.IsImporting = true;
        try
        {
            foreach (var path in files)
            {
                var error = await BookImporter.ImportAsync(path);
                if (error != null)
                {
                    await ImportErrorDialog.ShowAsync(error);
                }
            }
        }
        finally
        {
            vm.IsImporting = false;
        }
    }

    private async void ContentEmptyHint_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (VM is not { } vm || vm.IsImporting) return;
        if (App.MainWindow is not { } window) return;

        var file = await BookImporter.PickBookFileAsync(window);
        if (file == null) return;

        vm.IsImporting = true;
        try
        {
            var error = await BookImporter.ImportAsync(file.Path);
            if (error != null)
            {
                await ImportErrorDialog.ShowAsync(error);
            }
        }
        finally
        {
            vm.IsImporting = false;
        }
    }
}
