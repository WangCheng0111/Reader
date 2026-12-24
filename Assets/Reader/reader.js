(function () {
    "use strict";

    const root = document.documentElement;
    let suppressReport = false;
    let suppressTimer = 0;
    let reportTimer = 0;

    function post(message) {
        if (window.chrome && window.chrome.webview) {
            window.chrome.webview.postMessage(message);
        }
    }

    function applySettings(settings, anchorParagraphIndex) {
        if (!settings) {
            return;
        }

        if (typeof settings.fontFamily === "string" && settings.fontFamily.length > 0) {
            root.style.setProperty("--reader-font-family", settings.fontFamily);
        }
        if (Number.isFinite(settings.fontSize)) {
            root.style.setProperty("--reader-font-size", `${settings.fontSize}px`);
        }
        if (Number.isFinite(settings.titleFontSize)) {
            root.style.setProperty("--reader-title-font-size", `${settings.titleFontSize}px`);
        }
        if (Number.isFinite(settings.lineHeight)) {
            root.style.setProperty("--reader-line-height", `${settings.lineHeight}`);
        }
        if (Number.isFinite(settings.contentWidth)) {
            root.style.setProperty("--reader-content-width", `${settings.contentWidth}px`);
        }
        if (typeof settings.textIndent === "string") {
            root.style.setProperty("--reader-text-indent", settings.textIndent);
        }
        if (typeof settings.textColor === "string") {
            root.style.setProperty("--reader-color", settings.textColor);
        }
        if (typeof settings.titleColor === "string") {
            root.style.setProperty("--reader-title-color", settings.titleColor);
        }
        if (typeof settings.backgroundColor === "string") {
            root.style.setProperty("--reader-bg", settings.backgroundColor);
        }
        if (Number.isInteger(anchorParagraphIndex) && anchorParagraphIndex >= 0) {
            scrollToParagraph(anchorParagraphIndex);
        }
        window.requestAnimationFrame(updateOverlayScrollbar);
    }

    function getScroller() {
        return document.getElementById("reader-root");
    }

    function getScrollbar() {
        return document.getElementById("reader-scrollbar");
    }

    function getScrollbarThumb() {
        return document.getElementById("reader-scrollbar-thumb");
    }

    function updateOverlayScrollbar() {
        const scroller = getScroller();
        const scrollbar = getScrollbar();
        const thumb = getScrollbarThumb();
        if (!scroller || !scrollbar || !thumb) {
            return;
        }

        const viewport = scroller.clientHeight;
        const content = scroller.scrollHeight;
        if (viewport <= 0 || content <= viewport + 1) {
            scrollbar.classList.remove("visible");
            thumb.style.height = "0px";
            return;
        }

        const maxScroll = content - viewport;
        const thumbHeight = Math.max(16, (viewport * viewport) / content);
        const maxThumbTop = Math.max(0, viewport - thumbHeight);
        const thumbTop = maxScroll > 0 ? (scroller.scrollTop / maxScroll) * maxThumbTop : 0;
        thumb.style.height = `${thumbHeight}px`;
        thumb.style.transform = `translateY(${thumbTop}px)`;
    }

    let scrollbarHovered = false;
    let scrollbarDragging = false;
    let scrollbarDragStartY = 0;
    let scrollbarDragStartTop = 0;
    let scrollbarHideTimer = 0;

    function scheduleOverlayScrollbarHide(delay) {
        window.clearTimeout(scrollbarHideTimer);
        if (scrollbarHovered || scrollbarDragging) {
            return;
        }
        scrollbarHideTimer = window.setTimeout(function () {
            if (!scrollbarHovered && !scrollbarDragging) {
                const scrollbar = getScrollbar();
                if (scrollbar) {
                    scrollbar.classList.remove("visible");
                }
            }
        }, delay);
    }

    function showOverlayScrollbar() {
        const scroller = getScroller();
        const scrollbar = getScrollbar();
        if (!scroller || !scrollbar) {
            return;
        }
        if (scroller.scrollHeight <= scroller.clientHeight + 1) {
            scrollbar.classList.remove("visible");
            return;
        }
        updateOverlayScrollbar();
        scrollbar.classList.add("visible");
        scheduleOverlayScrollbarHide(2000);
    }

    function finishScrollbarDrag(event) {
        if (!scrollbarDragging) {
            return;
        }
        scrollbarDragging = false;
        const thumb = getScrollbarThumb();
        if (thumb) {
            thumb.classList.remove("dragging");
            if (event && thumb.hasPointerCapture && thumb.hasPointerCapture(event.pointerId)) {
                thumb.releasePointerCapture(event.pointerId);
            }
        }
        if (!scrollbarHovered) {
            scheduleOverlayScrollbarHide(100);
        }
    }

    function getContentNodes() {
        return document.querySelectorAll("#reader-content [data-index]");
    }

    function findTopVisibleParagraphInfo() {
        const scroller = getScroller();
        const nodes = getContentNodes();
        if (!scroller || nodes.length === 0) {
            return null;
        }

        const scrollerTop = scroller.getBoundingClientRect().top;
        for (let i = 0; i < nodes.length; i++) {
            const rect = nodes[i].getBoundingClientRect();
            if (rect.bottom > scrollerTop + 1) {
                const index = Number(nodes[i].getAttribute("data-index"));
                return {
                    index: Number.isFinite(index) ? index : i,
                    offset: rect.top - scrollerTop
                };
            }
        }

        const last = nodes[nodes.length - 1];
        const lastIndex = Number(last.getAttribute("data-index"));
        return {
            index: Number.isFinite(lastIndex) ? lastIndex : nodes.length - 1,
            offset: last.getBoundingClientRect().top - scrollerTop
        };
    }

    function scheduleLocationReport() {
        if (suppressReport) {
            return;
        }

        window.clearTimeout(reportTimer);
        reportTimer = window.setTimeout(function () {
            const info = findTopVisibleParagraphInfo();
            if (info) {
                post({
                    type: "location-changed",
                    paragraphIndex: info.index,
                    paragraphOffset: info.offset
                });
            }
        }, 150);
    }

    function suppressScrollReporting() {
        suppressReport = true;
        window.clearTimeout(suppressTimer);
        suppressTimer = window.setTimeout(function () {
            suppressReport = false;
        }, 200);
    }

    function scrollToParagraph(index, offset) {
        const scroller = getScroller();
        if (!scroller) {
            return;
        }

        suppressScrollReporting();
        if (!Number.isInteger(index) || index < 0) {
            scroller.scrollTop = 0;
            window.requestAnimationFrame(updateOverlayScrollbar);
            return;
        }

        const node = document.querySelector(`#reader-content [data-index="${index}"]`);
        if (!node) {
            scroller.scrollTop = 0;
            window.requestAnimationFrame(updateOverlayScrollbar);
            return;
        }

        const hasSavedOffset = Number.isFinite(offset);
        if (!hasSavedOffset && index === 0) {
            scroller.scrollTop = 0;
            window.requestAnimationFrame(updateOverlayScrollbar);
            return;
        }

        const scrollerTop = scroller.getBoundingClientRect().top;
        const nodeTop = node.getBoundingClientRect().top;
        const targetOffset = hasSavedOffset ? offset : 12;
        scroller.scrollTop = Math.max(0, scroller.scrollTop + nodeTop - scrollerTop - targetOffset);
        window.requestAnimationFrame(updateOverlayScrollbar);
    }

    function hideEpubFrame() {
        const frame = document.getElementById("epub-frame");
        if (frame) {
            frame.classList.remove("visible");
            frame.removeAttribute("src");
        }

        const rootElement = getScroller();
        if (rootElement) {
            rootElement.classList.remove("hidden");
        }
        window.requestAnimationFrame(updateOverlayScrollbar);
    }

    function showEpubChapter(url) {
        const frame = document.getElementById("epub-frame");
        const rootElement = getScroller();
        if (!frame || !rootElement) {
            return;
        }

        const scrollbar = getScrollbar();
        if (scrollbar) {
            scrollbar.classList.remove("visible");
        }
        rootElement.classList.add("hidden");
        frame.classList.add("visible");
        frame.setAttribute("src", url);
    }

    function showEpubError(message) {
        const frame = document.getElementById("epub-frame");
        if (frame) {
            frame.classList.remove("visible");
            frame.removeAttribute("src");
        }

        const rootElement = getScroller();
        if (rootElement) {
            rootElement.classList.remove("hidden");
        }

        const content = document.getElementById("reader-content");
        if (content) {
            content.innerHTML = "";
            const paragraph = document.createElement("p");
            paragraph.className = "reader-error";
            paragraph.textContent = message || "EPUB 章节加载失败";
            content.appendChild(paragraph);
        }
        window.requestAnimationFrame(updateOverlayScrollbar);
    }

    function setContent(html, startParagraphIndex, startOffset) {
        hideEpubFrame();
        const content = document.getElementById("reader-content");
        if (content) {
            content.innerHTML = html || "";
        }

        const scroller = getScroller();
        if (!scroller) {
            return;
        }

        if (Number.isInteger(startParagraphIndex) && startParagraphIndex >= 0 &&
            (startParagraphIndex > 0 || Number.isFinite(startOffset))) {
            scrollToParagraph(startParagraphIndex, Number.isFinite(startOffset) ? startOffset : undefined);
        } else {
            suppressScrollReporting();
            scroller.scrollTop = 0;
        }
        updateOverlayScrollbar();
        window.requestAnimationFrame(updateOverlayScrollbar);
    }

    const scroller = getScroller();
    if (scroller) {
        scroller.addEventListener("scroll", function () {
            updateOverlayScrollbar();
            showOverlayScrollbar();
            scheduleLocationReport();
        }, { passive: true });

        scroller.addEventListener("pointerenter", function () {
            scrollbarHovered = true;
            window.clearTimeout(scrollbarHideTimer);
            showOverlayScrollbar();
        });

        scroller.addEventListener("pointerleave", function () {
            scrollbarHovered = false;
            if (!scrollbarDragging) {
                scheduleOverlayScrollbarHide(100);
            }
        });
    }

    const scrollbarThumb = getScrollbarThumb();
    if (scrollbarThumb && scroller) {
        scrollbarThumb.addEventListener("pointerdown", function (event) {
            if (event.button !== undefined && event.button !== 0) {
                return;
            }
            const scrollbar = getScrollbar();
            if (!scrollbar || !scrollbar.classList.contains("visible")) {
                return;
            }
            scrollbarDragging = true;
            scrollbarDragStartY = event.clientY;
            scrollbarDragStartTop = scroller.scrollTop;
            scrollbarThumb.classList.add("dragging");
            scrollbarThumb.setPointerCapture(event.pointerId);
            window.clearTimeout(scrollbarHideTimer);
            event.preventDefault();
            event.stopPropagation();
        });

        scrollbarThumb.addEventListener("pointermove", function (event) {
            if (!scrollbarDragging) {
                return;
            }
            const viewport = scroller.clientHeight;
            const content = scroller.scrollHeight;
            if (content <= viewport + 1) {
                return;
            }
            const maxScroll = content - viewport;
            const thumbHeight = Math.max(16, (viewport * viewport) / content);
            const maxThumbTop = Math.max(1, viewport - thumbHeight);
            const deltaY = event.clientY - scrollbarDragStartY;
            const nextTop = scrollbarDragStartTop + (deltaY / maxThumbTop) * maxScroll;
            scroller.scrollTop = Math.max(0, Math.min(maxScroll, nextTop));
            updateOverlayScrollbar();
            event.preventDefault();
        });

        scrollbarThumb.addEventListener("pointerup", finishScrollbarDrag);
        scrollbarThumb.addEventListener("pointercancel", finishScrollbarDrag);
        scrollbarThumb.addEventListener("lostpointercapture", function () {
            if (scrollbarDragging) {
                finishScrollbarDrag(null);
            }
        });
    }

    window.addEventListener("resize", updateOverlayScrollbar, { passive: true });
    if (window.ResizeObserver) {
        const scrollbarObserver = new ResizeObserver(function () {
            updateOverlayScrollbar();
        });
        const content = document.getElementById("reader-content");
        if (content) {
            scrollbarObserver.observe(content);
        }
        if (scroller) {
            scrollbarObserver.observe(scroller);
        }
    }

    window.readerEngine = {
        applySettings,
        setContent,
        scrollToParagraph,
        showEpubChapter,
        showEpubError
    };

    post({ type: "ready" });
})();
