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

    private Task? _initializeTask;
    private bool _isWebReady;
    private string? _pendingHtml;
    private int _pendingStartIndex;
    private double? _pendingStartOffset;
    private string? _pendingEpubRoot;
    private string? _pendingEpubUrl;
    private EpubRestoreState _pendingEpubRestore = EpubRestoreState.Empty;
    private EpubRestoreState _epubRestore = EpubRestoreState.Empty;
    private CoreWebView2Frame? _epubFrame;
    private bool _suppressChapterReload;
    private Uri? _lastFrameNavigationUri;
    private int _loadToken;

    public event EventHandler? ReaderReady;

    private MainViewModel? VM => DataContext as MainViewModel;

    private TransparentWebViewHost _readerWebHost = null!;

    public ReaderView()
    {
        InitializeComponent();
        _readerWebHost = new TransparentWebViewHost(readerWebViewHost);
        readerWebViewHost.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, ReaderWebViewHost_VisibilityChanged);
        Loaded += ReaderView_Loaded;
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

        if (readerWebViewHost.Visibility == Visibility.Visible)
        {
            await EnsureReaderInitializedAsync();
        }

        if (BookLibrary.Instance.CurrentBook != null)
        {
            LoadCurrentChapter();
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.SelectedChapter) && !_suppressChapterReload)
        {
            LoadCurrentChapter();
        }
    }

    private void OnSettingsPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(SettingsViewModel.BodyFontSize) &&
            e.PropertyName != nameof(SettingsViewModel.TitleFontSize) &&
            e.PropertyName != nameof(SettingsViewModel.SelectedFont))
        {
            return;
        }

        _ = ApplySettingsFromViewModelAsync();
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
                titleFontSize = settings.TitleFontSize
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
                        OnLocationChanged(paragraphIndex, paragraphOffset);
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
        ReaderReady?.Invoke(this, EventArgs.Empty);
        if (!string.IsNullOrEmpty(_pendingEpubUrl) && !string.IsNullOrEmpty(_pendingEpubRoot))
        {
            var root = _pendingEpubRoot;
            var url = _pendingEpubUrl;
            var restore = _pendingEpubRestore;
            _pendingEpubRoot = null;
            _pendingEpubUrl = null;
            _pendingEpubRestore = EpubRestoreState.Empty;
            await ShowEpubChapterAsync(root, url, restore);
        }
        else if (_pendingHtml != null)
        {
            await ExecuteSetContentAsync(_pendingHtml, _pendingStartIndex, _pendingStartOffset);
        }
    }

    private void CoreWebView2_FrameCreated(CoreWebView2 sender, CoreWebView2FrameCreatedEventArgs args)
    {
        var frame = args.Frame;
        if (!string.Equals(frame.Name, "epub-frame", StringComparison.Ordinal))
        {
            return;
        }

        _epubFrame = frame;
        frame.DOMContentLoaded += EpubFrame_DOMContentLoaded;
        frame.WebMessageReceived += EpubFrame_WebMessageReceived;
        frame.Destroyed += EpubFrame_Destroyed;
    }

    private async void EpubFrame_DOMContentLoaded(CoreWebView2Frame sender, CoreWebView2DOMContentLoadedEventArgs args)
    {
        var restore = _epubRestore;
        try
        {
            var result = await sender.ExecuteScriptAsync(BuildEpubProgressScript(restore));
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
    }

    private void EpubFrame_WebMessageReceived(CoreWebView2Frame sender, CoreWebView2WebMessageReceivedEventArgs args)
    {
        try
        {
            using var document = JsonDocument.Parse(args.WebMessageAsJson);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("type", out var typeElement) ||
                typeElement.GetString() != "epub-location-changed")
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

    private static string BuildEpubProgressScript(EpubRestoreState restore)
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

                var restore = {{restorePayload}};
                var restoreCancelled = false;
                var restoreObserver = null;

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
                    if (!isScrollable(el)) {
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
                                    el.scrollTop = Math.max(0, el.scrollTop + delta);
                                    return;
                                }
                            }
                        }
                    }

                    if (restore.ratio > 0) {
                        var max = el.scrollHeight - el.clientHeight;
                        if (max > 0) {
                            el.scrollTop = restore.ratio * max;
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
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"EPUB 章节渲染失败: {ex}");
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

    private static string BuildEpubUrl(BookChapter chapter)
    {
        var href = chapter.Href.Replace('\\', '/').TrimStart('/');
        var segments = href
            .Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Select(Uri.EscapeDataString);
        var url = $"https://{BookHostName}/" + string.Join("/", segments);
        if (!string.IsNullOrWhiteSpace(chapter.Anchor))
        {
            url += "#" + Uri.EscapeDataString(chapter.Anchor);
        }
        return url;
    }

    private void OnLocationChanged(int paragraphIndex, double? paragraphOffset)
    {
        if (VM is not { } vm) return;

        var book = BookLibrary.Instance.CurrentBook;
        if (book == null) return;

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

        var book = BookLibrary.Instance.CurrentBook;
        if (book == null)
        {
            vm.Paragraphs.Clear();
            await RenderHtmlAsync(string.Empty, 0);
            return;
        }
        if (book.Chapters.Count == 0) return;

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
            var savedRestore = new EpubRestoreState(
                savedRatio,
                book.CurrentEpubAnchorPath,
                book.CurrentEpubAnchorOffset);
            var url = BuildEpubUrl(chapter);
            _pendingHtml = null;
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

        var chapterIndex = Math.Clamp(book.CurrentChapterIndex, 0, book.Chapters.Count - 1);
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

            var savedIndex = paragraphs.Count > 0
                ? Math.Clamp(book.CurrentParagraphIndex, 0, paragraphs.Count - 1)
                : 0;
            double? savedOffset = book.CurrentTxtParagraphOffset is { } saved &&
                                  double.IsFinite(saved) &&
                                  Math.Abs(saved) < 1_000_000
                ? saved
                : null;
            await RenderParagraphsAsync(paragraphs, savedIndex, savedOffset);
        }
        catch (Exception ex)
        {
            if (token != _loadToken) return;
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
        double? startOffset = null)
    {
        await RenderHtmlAsync(BuildChapterHtml(paragraphs), startParagraphIndex, startOffset);
    }

    private async Task RenderHtmlAsync(string html, int startParagraphIndex, double? startOffset = null)
    {
        _pendingEpubRoot = null;
        _pendingEpubUrl = null;
        _pendingEpubRestore = EpubRestoreState.Empty;
        _pendingHtml = html;
        _pendingStartIndex = startParagraphIndex;
        _pendingStartOffset = startOffset;
        if (!_isWebReady)
        {
            return;
        }

        await ExecuteSetContentAsync(html, startParagraphIndex, startOffset);
    }

    private async Task ExecuteSetContentAsync(string html, int startParagraphIndex, double? startOffset = null)
    {
        if (_readerWebHost.CoreWebView2 == null)
        {
            return;
        }

        try
        {
            var json = JsonSerializer.Serialize(html);
            var offsetJson = startOffset is { } offset && double.IsFinite(offset)
                ? offset.ToString("R", CultureInfo.InvariantCulture)
                : "null";
            await _readerWebHost.ExecuteScriptAsync(
                $"window.readerEngine && window.readerEngine.setContent({json}, {startParagraphIndex}, {offsetJson})");
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"WebView2 渲染失败: {ex}");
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

