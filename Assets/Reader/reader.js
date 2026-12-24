(function () {
    "use strict";

    const root = document.documentElement;
    let suppressReport = false;
    let suppressTimer = 0;
    let reportTimer = 0;
    let boundaryWheelDirection = 0;
    let boundaryWheelAt = 0;
    let continuousTxtActive = false;
    let continuousTxtMin = -1;
    let continuousTxtMax = -1;
    let continuousTxtHasMoreBefore = false;
    let continuousTxtHasMoreAfter = false;
    let continuousTxtPendingBefore = false;
    let continuousTxtPendingAfter = false;
    let continuousEpubActive = false;
    let continuousEpubFrames = new Map();
    let continuousEpubHasMoreBefore = false;
    let continuousEpubHasMoreAfter = false;
    let continuousEpubPendingBefore = false;
    let continuousEpubPendingAfter = false;
    let continuousEpubPositionTimer = 0;
    let continuousEpubSuppressUntil = 0;
    let continuousEpubPendingScrollTop = null;
    let continuousEpubFinishWhenRestored = false;
    let epubStagingToken = 0;
    let epubStagingMode = null;

    function post(message) {
        if (window.chrome && window.chrome.webview) {
            window.chrome.webview.postMessage(message);
        }
    }

    function applySettings(settings, anchorParagraphIndex) {
        if (!settings) {
            return;
        }

        const continuousAnchor = continuousTxtActive ? findTopVisibleParagraphInfo() : null;

        if (typeof settings.fontFamily === "string" && settings.fontFamily.length > 0) {
            root.style.setProperty("--reader-font-family", settings.fontFamily);
        }
        if (Number.isFinite(settings.fontSize)) {
            root.style.setProperty("--reader-font-size", `${settings.fontSize}px`);
        }
        if (Number.isFinite(settings.titleFontSize)) {
            root.style.setProperty("--reader-title-font-size", `${settings.titleFontSize}px`);
        }
        if (Number.isFinite(settings.contentHorizontalMargin)) {
            const margin = Math.max(0, Math.min(50, settings.contentHorizontalMargin));
            root.style.setProperty("--reader-content-margin", `${margin}%`);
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
        if (continuousTxtActive && continuousAnchor && Number.isInteger(continuousAnchor.chapterIndex)) {
            scrollContinuousTextToPosition(continuousAnchor);
        } else if (!continuousTxtActive && !continuousEpubActive &&
                   Number.isInteger(anchorParagraphIndex) && anchorParagraphIndex >= 0) {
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

    function getNodeChapterIndex(node) {
        const section = node && node.closest ? node.closest("[data-chapter-index]") : null;
        if (!section) {
            return null;
        }
        const value = Number(section.getAttribute("data-chapter-index"));
        return Number.isFinite(value) ? value : null;
    }

    function findTopVisibleParagraphInfo() {
        const scroller = getScroller();
        if (!scroller) {
            return null;
        }

        const scrollerTop = scroller.getBoundingClientRect().top;
        const content = document.getElementById("reader-content");
        const sections = content ? content.querySelectorAll("section[data-chapter-index]") : [];
        if (sections.length > 0) {
            for (let s = 0; s < sections.length; s++) {
                const section = sections[s];
                if (section.getBoundingClientRect().bottom <= scrollerTop + 1) {
                    continue;
                }
                const sectionChapter = Number(section.getAttribute("data-chapter-index"));
                const sectionNodes = section.querySelectorAll("[data-index]");
                for (let i = 0; i < sectionNodes.length; i++) {
                    const rect = sectionNodes[i].getBoundingClientRect();
                    if (rect.bottom > scrollerTop + 1) {
                        const index = Number(sectionNodes[i].getAttribute("data-index"));
                        return {
                            index: Number.isFinite(index) ? index : i,
                            offset: rect.top - scrollerTop,
                            chapterIndex: Number.isFinite(sectionChapter) ? sectionChapter : null
                        };
                    }
                }
            }
        }

        const nodes = getContentNodes();
        if (nodes.length === 0) {
            return null;
        }
        for (let i = 0; i < nodes.length; i++) {
            const rect = nodes[i].getBoundingClientRect();
            if (rect.bottom > scrollerTop + 1) {
                const index = Number(nodes[i].getAttribute("data-index"));
                return {
                    index: Number.isFinite(index) ? index : i,
                    offset: rect.top - scrollerTop,
                    chapterIndex: getNodeChapterIndex(nodes[i])
                };
            }
        }

        const last = nodes[nodes.length - 1];
        const lastIndex = Number(last.getAttribute("data-index"));
        return {
            index: Number.isFinite(lastIndex) ? lastIndex : nodes.length - 1,
            offset: last.getBoundingClientRect().top - scrollerTop,
            chapterIndex: getNodeChapterIndex(last)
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
                const message = {
                    type: "location-changed",
                    paragraphIndex: info.index,
                    paragraphOffset: info.offset
                };
                if (Number.isInteger(info.chapterIndex) && info.chapterIndex >= 0) {
                    message.chapterIndex = info.chapterIndex;
                }
                post(message);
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

    function clearTxtEndOverscroll() {
        root.style.removeProperty("--reader-end-overscroll");
    }

    function setTxtEndOverscroll(targetScrollTop) {
        const scroller = getScroller();
        if (!scroller || continuousTxtActive || continuousEpubActive) {
            clearTxtEndOverscroll();
            return;
        }
        const currentExtra = parseFloat(root.style.getPropertyValue("--reader-end-overscroll")) || 0;
        const naturalMax = Math.max(0, scroller.scrollHeight - currentExtra - scroller.clientHeight);
        const needed = Math.max(0, targetScrollTop - naturalMax);
        if (needed > 0.5) {
            const nextExtra = Math.ceil(needed + 1);
            root.style.setProperty("--reader-end-overscroll", `${nextExtra}px`);
        } else {
            clearTxtEndOverscroll();
        }
    }

    function releaseTxtEndOverscrollIfSafe() {
        if (continuousTxtActive || continuousEpubActive) {
            return;
        }
        const scroller = getScroller();
        const extra = parseFloat(root.style.getPropertyValue("--reader-end-overscroll")) || 0;
        if (!scroller || extra <= 0) {
            return;
        }
        const naturalMax = Math.max(0, scroller.scrollHeight - extra - scroller.clientHeight);
        if (scroller.scrollTop <= naturalMax + 0.5) {
            clearTxtEndOverscroll();
        }
    }

    function scrollToParagraph(index, offset) {
        const scroller = getScroller();
        if (!scroller) {
            return;
        }

        suppressScrollReporting();
        if (!Number.isInteger(index) || index < 0) {
            clearTxtEndOverscroll();
            scroller.scrollTop = 0;
            window.requestAnimationFrame(updateOverlayScrollbar);
            return;
        }

        const node = document.querySelector(`#reader-content [data-index="${index}"]`);
        if (!node) {
            clearTxtEndOverscroll();
            scroller.scrollTop = 0;
            window.requestAnimationFrame(updateOverlayScrollbar);
            return;
        }

        const hasSavedOffset = Number.isFinite(offset);
        if (!hasSavedOffset && index === 0) {
            clearTxtEndOverscroll();
            scroller.scrollTop = 0;
            window.requestAnimationFrame(updateOverlayScrollbar);
            return;
        }

        const scrollerTop = scroller.getBoundingClientRect().top;
        const nodeTop = node.getBoundingClientRect().top;
        const targetOffset = hasSavedOffset ? offset : 12;
        const targetScrollTop = Math.max(0, scroller.scrollTop + nodeTop - scrollerTop - targetOffset);
        setTxtEndOverscroll(targetScrollTop);
        scroller.scrollTop = targetScrollTop;
        window.requestAnimationFrame(updateOverlayScrollbar);
    }

    function scrollToEnd() {
        const scroller = getScroller();
        if (!scroller) {
            return;
        }

        suppressScrollReporting();
        scroller.scrollTop = scroller.scrollHeight;
        updateOverlayScrollbar();
        window.requestAnimationFrame(updateOverlayScrollbar);
        window.setTimeout(function () {
            scheduleLocationReport();
        }, 240);
    }

    function scrollContinuousTextToPosition(info) {
        const scroller = getScroller();
        if (!scroller || !info ||
            !Number.isInteger(info.chapterIndex) ||
            !Number.isInteger(info.index)) {
            return;
        }
        const section = findContinuousChapterSection(info.chapterIndex);
        const node = section ? section.querySelector(`[data-index="${info.index}"]`) : null;
        if (!node) {
            return;
        }

        suppressScrollReporting();
        const scrollerTop = scroller.getBoundingClientRect().top;
        const nodeTop = node.getBoundingClientRect().top;
        const targetOffset = Number.isFinite(info.offset) ? info.offset : 12;
        scroller.scrollTop = Math.max(0, scroller.scrollTop + nodeTop - scrollerTop - targetOffset);
        updateOverlayScrollbar();
        window.requestAnimationFrame(updateOverlayScrollbar);
        window.setTimeout(scheduleLocationReport, 240);
    }

    function resetContinuousTxtState() {
        continuousTxtActive = false;
        continuousTxtMin = -1;
        continuousTxtMax = -1;
        continuousTxtHasMoreBefore = false;
        continuousTxtHasMoreAfter = false;
        continuousTxtPendingBefore = false;
        continuousTxtPendingAfter = false;
    }

    function findContinuousChapterSection(chapterIndex) {
        const content = document.getElementById("reader-content");
        if (!content) {
            return null;
        }
        return content.querySelector(`[data-chapter-index="${chapterIndex}"]`);
    }

    function setContinuousContent(chapters, currentChapterIndex, startParagraphIndex, startOffset, hasMoreBefore, hasMoreAfter) {
        epubStagingToken++;
        epubStagingMode = null;
        hideEpubContinuous();
        const single = document.getElementById("epub-frame");
        if (single) {
            single.classList.remove("visible");
            single.removeAttribute("src");
        }
        const scroller = getScroller();
        const content = document.getElementById("reader-content");
        if (!scroller || !content) {
            return;
        }

        clearTxtEndOverscroll();
        scroller.classList.remove("hidden");
        content.classList.remove("hidden");
        content.classList.add("continuous");
        content.innerHTML = (chapters || []).map(function (chapter) {
            return chapter && typeof chapter.html === "string" ? chapter.html : "";
        }).join("");

        resetContinuousTxtState();
        continuousTxtActive = true;
        let minChapter = Number.MAX_SAFE_INTEGER;
        let maxChapter = -1;
        (chapters || []).forEach(function (chapter) {
            if (chapter && Number.isInteger(chapter.chapterIndex)) {
                minChapter = Math.min(minChapter, chapter.chapterIndex);
                maxChapter = Math.max(maxChapter, chapter.chapterIndex);
            }
        });
        continuousTxtMin = maxChapter >= 0 ? minChapter : -1;
        continuousTxtMax = maxChapter;
        continuousTxtHasMoreBefore = hasMoreBefore === true;
        continuousTxtHasMoreAfter = hasMoreAfter === true;
        boundaryWheelDirection = 0;
        boundaryWheelAt = 0;

        suppressScrollReporting();
        const section = findContinuousChapterSection(currentChapterIndex);
        const node = section && Number.isInteger(startParagraphIndex) && startParagraphIndex >= 0
            ? section.querySelector(`[data-index="${startParagraphIndex}"]`)
            : null;
        const hasSavedOffset = Number.isFinite(startOffset);
        if (node && (hasSavedOffset || startParagraphIndex > 0)) {
            const scrollerTop = scroller.getBoundingClientRect().top;
            const nodeTop = node.getBoundingClientRect().top;
            const targetOffset = hasSavedOffset ? startOffset : 12;
            scroller.scrollTop = Math.max(0, scroller.scrollTop + nodeTop - scrollerTop - targetOffset);
        } else if (section) {
            const scrollerTop = scroller.getBoundingClientRect().top;
            const sectionTop = section.getBoundingClientRect().top;
            scroller.scrollTop = Math.max(0, scroller.scrollTop + sectionTop - scrollerTop);
        } else {
            scroller.scrollTop = 0;
        }
        updateOverlayScrollbar();
        window.requestAnimationFrame(updateOverlayScrollbar);
        window.setTimeout(checkContinuousTxtPrefetch, 60);
        window.setTimeout(scheduleLocationReport, 240);
    }

    function appendContinuousChapter(chapterIndex, html, hasMoreAfter) {
        if (!continuousTxtActive) {
            return;
        }
        const scroller = getScroller();
        const content = document.getElementById("reader-content");
        if (!scroller || !content) {
            return;
        }
        if (findContinuousChapterSection(chapterIndex)) {
            continuousTxtHasMoreAfter = hasMoreAfter === true;
            continuousTxtPendingAfter = false;
            return;
        }

        content.insertAdjacentHTML("beforeend", html || "");
        continuousTxtMax = Math.max(continuousTxtMax, chapterIndex);
        if (continuousTxtMin < 0) {
            continuousTxtMin = chapterIndex;
        }
        continuousTxtHasMoreAfter = hasMoreAfter === true;
        continuousTxtPendingAfter = false;
        updateOverlayScrollbar();
        window.requestAnimationFrame(updateOverlayScrollbar);
        window.setTimeout(checkContinuousTxtPrefetch, 30);
    }

    function prependContinuousChapter(chapterIndex, html, hasMoreBefore) {
        if (!continuousTxtActive) {
            return;
        }
        const scroller = getScroller();
        const content = document.getElementById("reader-content");
        if (!scroller || !content) {
            return;
        }
        if (findContinuousChapterSection(chapterIndex)) {
            continuousTxtHasMoreBefore = hasMoreBefore === true;
            continuousTxtPendingBefore = false;
            return;
        }

        const oldHeight = scroller.scrollHeight;
        content.insertAdjacentHTML("afterbegin", html || "");
        const delta = scroller.scrollHeight - oldHeight;
        if (delta > 0) {
            scroller.scrollTop += delta;
        }
        continuousTxtMin = continuousTxtMin < 0 ? chapterIndex : Math.min(continuousTxtMin, chapterIndex);
        continuousTxtHasMoreBefore = hasMoreBefore === true;
        continuousTxtPendingBefore = false;
        updateOverlayScrollbar();
        window.requestAnimationFrame(updateOverlayScrollbar);
        window.setTimeout(checkContinuousTxtPrefetch, 30);
    }

    function checkContinuousTxtPrefetch() {
        if (!continuousTxtActive) {
            return;
        }
        const scroller = getScroller();
        if (!scroller) {
            return;
        }

        const threshold = Math.max(300, scroller.clientHeight * 0.9);
        const remaining = scroller.scrollHeight - scroller.scrollTop - scroller.clientHeight;
        if (continuousTxtHasMoreAfter && !continuousTxtPendingAfter && remaining <= threshold) {
            continuousTxtPendingAfter = true;
            post({ type: "continuous-txt-chapter-request", direction: 1, edgeChapterIndex: continuousTxtMax });
        }
        if (continuousTxtHasMoreBefore && !continuousTxtPendingBefore && scroller.scrollTop <= threshold) {
            continuousTxtPendingBefore = true;
            post({ type: "continuous-txt-chapter-request", direction: -1, edgeChapterIndex: continuousTxtMin });
        }
    }

    function markContinuousTxtEdgeUnavailable(direction) {
        if (direction > 0) {
            continuousTxtHasMoreAfter = false;
            continuousTxtPendingAfter = false;
        } else {
            continuousTxtHasMoreBefore = false;
            continuousTxtPendingBefore = false;
        }
    }

    function resetContinuousEpubState() {
        continuousEpubActive = false;
        continuousEpubFrames = new Map();
        continuousEpubHasMoreBefore = false;
        continuousEpubHasMoreAfter = false;
        continuousEpubPendingBefore = false;
        continuousEpubPendingAfter = false;
        window.clearTimeout(continuousEpubPositionTimer);
        continuousEpubPositionTimer = 0;
        continuousEpubSuppressUntil = 0;
        continuousEpubPendingScrollTop = null;
        continuousEpubFinishWhenRestored = false;
    }

    function getEpubContinuousContainer() {
        return document.getElementById("epub-continuous");
    }

    function hideEpubContinuous() {
        const container = getEpubContinuousContainer();
        if (container) {
            container.classList.remove("visible");
            container.innerHTML = "";
        }
        resetContinuousEpubState();
    }

    function createEpubContinuousFrame(chapterIndex, url) {
        const frame = document.createElement("iframe");
        frame.setAttribute("name", `epub-continuous-${chapterIndex}`);
        frame.setAttribute("data-chapter-index", String(chapterIndex));
        frame.setAttribute("sandbox", "allow-same-origin allow-scripts");
        frame.setAttribute("title", "EPUB");
        frame.style.height = "0px";
        frame.setAttribute("src", url);
        return frame;
    }

    function startEpubContinuousChapter(chapterIndex, url, hasMoreBefore, hasMoreAfter, staged) {
        epubStagingToken++;
        epubStagingMode = staged ? "continuous" : null;
        const single = document.getElementById("epub-frame");
        if (!staged && single) {
            single.classList.remove("visible");
            single.classList.remove("staging");
            single.removeAttribute("src");
        }
        const scroller = getScroller();
        const content = document.getElementById("reader-content");
        const container = getEpubContinuousContainer();
        if (!scroller || !content || !container) {
            return;
        }

        hideEpubContinuous();
        resetContinuousTxtState();
        clearTxtEndOverscroll();
        if (staged) {
            scroller.classList.remove("hidden");
            scroller.classList.add("staging");
        } else {
            scroller.classList.remove("hidden");
            scroller.classList.remove("staging");
        }
        content.classList.add("hidden");
        container.classList.add("visible");
        const frame = createEpubContinuousFrame(chapterIndex, url);
        container.appendChild(frame);
        continuousEpubFrames.set(chapterIndex, frame);
        continuousEpubActive = true;
        continuousEpubHasMoreBefore = hasMoreBefore === true;
        continuousEpubHasMoreAfter = hasMoreAfter === true;
        scroller.scrollTop = 0;
        updateOverlayScrollbar();
        window.requestAnimationFrame(updateOverlayScrollbar);
    }

    function showEpubContinuousChapter(chapterIndex, url, hasMoreBefore, hasMoreAfter) {
        startEpubContinuousChapter(chapterIndex, url, hasMoreBefore, hasMoreAfter, false);
    }

    function prepareEpubContinuousChapter(chapterIndex, url, hasMoreBefore, hasMoreAfter) {
        startEpubContinuousChapter(chapterIndex, url, hasMoreBefore, hasMoreAfter, true);
    }

    function revealEpubContinuousTransition() {
        const token = epubStagingToken;
        const scroller = getScroller();
        const single = document.getElementById("epub-frame");
        if (scroller) {
            scroller.classList.remove("staging");
            scroller.classList.remove("hidden");
        }
        updateOverlayScrollbar();
        window.requestAnimationFrame(function () {
            window.requestAnimationFrame(function () {
                if (token !== epubStagingToken) {
                    return;
                }
                epubStagingMode = null;
                if (single) {
                    single.classList.remove("visible");
                    single.classList.remove("staging");
                    single.removeAttribute("src");
                }
            });
        });
        window.requestAnimationFrame(updateOverlayScrollbar);
        window.setTimeout(checkContinuousEpubPrefetch, 40);
    }

    function tryApplyContinuousEpubPendingScrollTop() {
        if (continuousEpubPendingScrollTop === null) {
            return true;
        }
        const scroller = getScroller();
        if (!scroller) {
            return false;
        }
        const maxScroll = Math.max(0, scroller.scrollHeight - scroller.clientHeight);
        if (continuousEpubPendingScrollTop > maxScroll + 0.5) {
            return false;
        }
        const target = continuousEpubPendingScrollTop;
        continuousEpubPendingScrollTop = null;
        scroller.scrollTop = target;
        if (continuousEpubFinishWhenRestored) {
            continuousEpubFinishWhenRestored = false;
            revealEpubContinuousTransition();
        } else {
            updateOverlayScrollbar();
            window.requestAnimationFrame(updateOverlayScrollbar);
        }
        return true;
    }

    function finishEpubContinuousTransition() {
        if (!continuousEpubActive) {
            return false;
        }
        if (continuousEpubPendingScrollTop !== null) {
            continuousEpubFinishWhenRestored = true;
            if (!tryApplyContinuousEpubPendingScrollTop()) {
                window.setTimeout(checkContinuousEpubPrefetch, 0);
                return true;
            }
        }
        revealEpubContinuousTransition();
        return true;
    }

    function prepareEpubSingleChapter(url) {
        const frame = document.getElementById("epub-frame");
        const scroller = getScroller();
        if (!frame || !scroller) {
            return false;
        }
        epubStagingToken++;
        epubStagingMode = "single";
        frame.classList.remove("visible");
        frame.classList.add("staging");
        frame.setAttribute("src", url);
        return true;
    }

    function finishEpubSingleTransition() {
        const token = epubStagingToken;
        const frame = document.getElementById("epub-frame");
        const scroller = getScroller();
        if (!frame || !scroller) {
            return false;
        }
        frame.classList.remove("staging");
        frame.classList.add("visible");
        window.requestAnimationFrame(function () {
            window.requestAnimationFrame(function () {
                if (token !== epubStagingToken) {
                    return;
                }
                epubStagingMode = null;
                scroller.classList.remove("staging");
                scroller.classList.add("hidden");
                const content = document.getElementById("reader-content");
                if (content) {
                    content.classList.remove("hidden");
                }
                hideEpubContinuous();
            });
        });
        return true;
    }

    function cancelEpubStaging() {
        epubStagingToken++;
        const mode = epubStagingMode;
        epubStagingMode = null;
        const scroller = getScroller();
        const frame = document.getElementById("epub-frame");
        if (mode === "single") {
            if (frame) {
                frame.classList.remove("staging");
                frame.classList.remove("visible");
                frame.removeAttribute("src");
            }
            if (scroller) {
                scroller.classList.remove("staging");
                scroller.classList.remove("hidden");
            }
            return;
        }
        if (mode === "continuous") {
            hideEpubContinuous();
            if (scroller) {
                scroller.classList.remove("staging");
                scroller.classList.add("hidden");
            }
            if (frame) {
                frame.classList.remove("staging");
            }
            const content = document.getElementById("reader-content");
            if (content) {
                content.classList.remove("hidden");
            }
            return;
        }
        if (frame && frame.classList.contains("staging")) {
            frame.classList.remove("staging");
            frame.classList.remove("visible");
            frame.removeAttribute("src");
            if (scroller) {
                scroller.classList.remove("staging");
                scroller.classList.remove("hidden");
            }
            return;
        }
        if (scroller && scroller.classList.contains("staging")) {
            hideEpubContinuous();
            scroller.classList.remove("staging");
            scroller.classList.add("hidden");
            const content = document.getElementById("reader-content");
            if (content) {
                content.classList.remove("hidden");
            }
        }
    }

    function prependEpubContinuousChapter(chapterIndex, url, hasMoreBefore) {
        if (!continuousEpubActive) {
            return;
        }
        const container = getEpubContinuousContainer();
        if (!container || continuousEpubFrames.has(chapterIndex)) {
            continuousEpubHasMoreBefore = hasMoreBefore === true;
            const existing = continuousEpubFrames.get(chapterIndex);
            if (!existing || !existing.hasAttribute("data-pending-direction")) {
                continuousEpubPendingBefore = false;
            }
            return;
        }

        const frame = createEpubContinuousFrame(chapterIndex, url);
        frame.setAttribute("data-adjust", "1");
        frame.setAttribute("data-pending-direction", "before");
        container.insertBefore(frame, container.firstChild);
        continuousEpubFrames.set(chapterIndex, frame);
        continuousEpubHasMoreBefore = hasMoreBefore === true;
        updateOverlayScrollbar();
        window.requestAnimationFrame(updateOverlayScrollbar);
    }

    function appendEpubContinuousChapter(chapterIndex, url, hasMoreAfter) {
        if (!continuousEpubActive) {
            return;
        }
        const container = getEpubContinuousContainer();
        if (!container || continuousEpubFrames.has(chapterIndex)) {
            continuousEpubHasMoreAfter = hasMoreAfter === true;
            const existing = continuousEpubFrames.get(chapterIndex);
            if (!existing || !existing.hasAttribute("data-pending-direction")) {
                continuousEpubPendingAfter = false;
            }
            return;
        }

        const frame = createEpubContinuousFrame(chapterIndex, url);
        frame.setAttribute("data-pending-direction", "after");
        container.appendChild(frame);
        continuousEpubFrames.set(chapterIndex, frame);
        continuousEpubHasMoreAfter = hasMoreAfter === true;
        updateOverlayScrollbar();
        window.requestAnimationFrame(updateOverlayScrollbar);
    }

    function getEpubFrameAbsoluteTop(frame) {
        const scroller = getScroller();
        if (!scroller || !frame) {
            return 0;
        }
        const scrollerRect = scroller.getBoundingClientRect();
        return frame.getBoundingClientRect().top - scrollerRect.top + scroller.scrollTop;
    }

    function getTopVisibleEpubFrame() {
        const scroller = getScroller();
        const container = getEpubContinuousContainer();
        if (!scroller || !container) {
            return null;
        }
        const frames = container.querySelectorAll("iframe");
        if (frames.length === 0) {
            return null;
        }

        const scrollTop = scroller.scrollTop;
        let visible = frames[0];
        for (let i = 0; i < frames.length; i++) {
            const frame = frames[i];
            const top = getEpubFrameAbsoluteTop(frame);
            const height = frame.getBoundingClientRect().height;
            if (height <= 0.5) {
                continue;
            }
            if (top <= scrollTop + 1) {
                visible = frame;
                if (scrollTop + 1 < top + height) {
                    break;
                }
            } else {
                break;
            }
        }
        return visible;
    }

    function clearEpubPendingDirection(frame) {
        const pendingDirection = frame.getAttribute("data-pending-direction");
        if (!pendingDirection) {
            return;
        }
        frame.removeAttribute("data-pending-direction");
        if (pendingDirection === "before") {
            continuousEpubPendingBefore = false;
        } else if (pendingDirection === "after") {
            continuousEpubPendingAfter = false;
        }
    }

    function snapCssHeight(value) {
        const ratio = window.devicePixelRatio || 1;
        return Math.ceil(value * ratio - 0.001) / ratio;
    }

    function updateEpubContinuousFrameHeight(chapterIndex, height) {
        const scroller = getScroller();
        const frame = continuousEpubFrames.get(chapterIndex);
        if (!scroller || !frame) {
            return;
        }
        const reportedHeight = Math.max(0, Number(height) || 0);
        const existingContentHeight = parseFloat(frame.getAttribute("data-content-height"));
        let contentHeight = reportedHeight;
        if (Number.isFinite(existingContentHeight) &&
            existingContentHeight < reportedHeight &&
            Math.abs(reportedHeight - scroller.clientHeight) < 0.5) {
            contentHeight = existingContentHeight;
        }
        frame.setAttribute("data-content-height", String(contentHeight));
        const newHeight = snapCssHeight(Math.max(scroller.clientHeight, contentHeight));
        const oldHeight = parseFloat(frame.style.height) || 0;
        if (Math.abs(newHeight - oldHeight) < 0.5) {
            if (frame.hasAttribute("data-pending-direction")) {
                clearEpubPendingDirection(frame);
                window.setTimeout(checkContinuousEpubPrefetch, 40);
            }
            return;
        }

        frame.style.height = `${newHeight}px`;
        if (frame.getAttribute("data-adjust") === "1") {
            scroller.scrollTop += newHeight - oldHeight;
        }
        clearEpubPendingDirection(frame);
        tryApplyContinuousEpubPendingScrollTop();
        updateOverlayScrollbar();
        window.requestAnimationFrame(updateOverlayScrollbar);
        window.setTimeout(checkContinuousEpubPrefetch, 40);
    }

    function syncContinuousEpubFrameHeights() {
        if (!continuousEpubActive) {
            return;
        }
        const scroller = getScroller();
        if (!scroller) {
            return;
        }

        let changed = false;
        continuousEpubFrames.forEach(function (frame) {
            const contentHeight = parseFloat(frame.getAttribute("data-content-height"));
            if (!Number.isFinite(contentHeight)) {
                return;
            }
            const newHeight = snapCssHeight(Math.max(scroller.clientHeight, contentHeight));
            const oldHeight = parseFloat(frame.style.height) || 0;
            if (Math.abs(newHeight - oldHeight) < 0.5) {
                return;
            }
            frame.style.height = `${newHeight}px`;
            if (frame.getAttribute("data-adjust") === "1") {
                scroller.scrollTop += newHeight - oldHeight;
            }
            changed = true;
        });
        if (changed) {
            updateOverlayScrollbar();
            window.requestAnimationFrame(updateOverlayScrollbar);
            window.setTimeout(checkContinuousEpubPrefetch, 40);
        }
    }

    function scrollEpubContinuousToChapter(chapterIndex, localTop, ratio) {
        const scroller = getScroller();
        const frame = continuousEpubFrames.get(chapterIndex);
        if (!scroller || !frame) {
            return;
        }
        const top = getEpubFrameAbsoluteTop(frame);
        let offset = 0;
        if (Number.isFinite(localTop)) {
            offset = localTop;
        } else if (Number.isFinite(ratio) && ratio > 0) {
            const frameHeight = parseFloat(frame.style.height) || frame.getBoundingClientRect().height;
            offset = ratio * Math.max(0, frameHeight - scroller.clientHeight);
        }
        continuousEpubSuppressUntil = performance.now() + 350;
        const desiredScrollTop = Math.max(0, top + offset);
        continuousEpubPendingScrollTop = desiredScrollTop;
        if (!tryApplyContinuousEpubPendingScrollTop()) {
            scroller.scrollTop = Math.max(0, scroller.scrollHeight - scroller.clientHeight);
        }
        updateOverlayScrollbar();
        window.requestAnimationFrame(updateOverlayScrollbar);
        window.setTimeout(checkContinuousEpubPrefetch, 80);
        window.setTimeout(tryApplyContinuousEpubPendingScrollTop, 400);
        window.setTimeout(scheduleContinuousEpubPositionReport, 400);
    }

    function reportContinuousEpubPosition() {
        if (!continuousEpubActive || continuousEpubPendingScrollTop !== null) {
            return;
        }
        const wait = continuousEpubSuppressUntil - performance.now();
        if (wait > 0) {
            window.clearTimeout(continuousEpubPositionTimer);
            continuousEpubPositionTimer = window.setTimeout(reportContinuousEpubPosition, Math.ceil(wait) + 20);
            return;
        }
        const scroller = getScroller();
        const frame = getTopVisibleEpubFrame();
        if (!scroller || !frame) {
            return;
        }
        const chapterIndex = Number(frame.getAttribute("data-chapter-index"));
        if (!Number.isFinite(chapterIndex)) {
            return;
        }
        const localTop = Math.max(0, scroller.scrollTop - getEpubFrameAbsoluteTop(frame));
        const chapterHeight = frame.getBoundingClientRect().height;
        const viewportHeight = scroller.clientHeight;
        const ratio = Math.max(0, Math.min(1, localTop / Math.max(1, chapterHeight - viewportHeight)));
        post({
            type: "epub-continuous-position",
            chapterIndex: chapterIndex,
            localTop: localTop,
            ratio: ratio
        });
    }

    function scheduleContinuousEpubPositionReport() {
        if (!continuousEpubActive) {
            return;
        }
        window.clearTimeout(continuousEpubPositionTimer);
        continuousEpubPositionTimer = window.setTimeout(reportContinuousEpubPosition, 150);
    }

    function getContinuousEpubPosition() {
        if (!continuousEpubActive) {
            return null;
        }
        const scroller = getScroller();
        const frame = getTopVisibleEpubFrame();
        if (!scroller || !frame) {
            return null;
        }
        const chapterIndex = Number(frame.getAttribute("data-chapter-index"));
        if (!Number.isFinite(chapterIndex)) {
            return null;
        }
        const localTop = Math.max(0, scroller.scrollTop - getEpubFrameAbsoluteTop(frame));
        const chapterHeight = frame.getBoundingClientRect().height;
        const viewportHeight = scroller.clientHeight;
        const ratio = Math.max(0, Math.min(1, localTop / Math.max(1, chapterHeight - viewportHeight)));
        return {
            chapterIndex: chapterIndex,
            localTop: localTop,
            ratio: ratio
        };
    }

    function checkContinuousEpubPrefetch() {
        if (!continuousEpubActive) {
            return;
        }
        const scroller = getScroller();
        const container = getEpubContinuousContainer();
        if (!scroller || !container) {
            return;
        }
        const frames = container.querySelectorAll("iframe");
        if (frames.length === 0) {
            return;
        }

        let minChapter = Number.MAX_SAFE_INTEGER;
        let maxChapter = -1;
        frames.forEach(function (frame) {
            const index = Number(frame.getAttribute("data-chapter-index"));
            if (Number.isFinite(index)) {
                minChapter = Math.min(minChapter, index);
                maxChapter = Math.max(maxChapter, index);
            }
        });

        const threshold = Math.max(300, scroller.clientHeight * 0.9);
        const remaining = scroller.scrollHeight - scroller.scrollTop - scroller.clientHeight;
        if (continuousEpubHasMoreAfter && !continuousEpubPendingAfter && remaining <= threshold) {
            continuousEpubPendingAfter = true;
            post({ type: "epub-continuous-chapter-request", direction: 1, edgeChapterIndex: maxChapter });
        }
        if (continuousEpubHasMoreBefore && !continuousEpubPendingBefore && scroller.scrollTop <= threshold) {
            continuousEpubPendingBefore = true;
            post({ type: "epub-continuous-chapter-request", direction: -1, edgeChapterIndex: minChapter });
        }
    }

    function hideEpubFrame() {
        epubStagingToken++;
        epubStagingMode = null;
        hideEpubContinuous();
        const frame = document.getElementById("epub-frame");
        if (frame) {
            frame.classList.remove("visible");
            frame.classList.remove("staging");
            frame.removeAttribute("src");
        }

        const rootElement = getScroller();
        if (rootElement) {
            rootElement.classList.remove("hidden");
            rootElement.classList.remove("staging");
        }
        const content = document.getElementById("reader-content");
        if (content) {
            content.classList.remove("hidden");
        }
        window.requestAnimationFrame(updateOverlayScrollbar);
    }

    function showEpubChapter(url) {
        const frame = document.getElementById("epub-frame");
        const rootElement = getScroller();
        if (!frame || !rootElement) {
            return;
        }

        epubStagingToken++;
        epubStagingMode = null;
        hideEpubContinuous();
        resetContinuousTxtState();
        const content = document.getElementById("reader-content");
        if (content) {
            content.classList.remove("hidden");
        }
        const scrollbar = getScrollbar();
        if (scrollbar) {
            scrollbar.classList.remove("visible");
        }
        rootElement.classList.remove("staging");
        rootElement.classList.add("hidden");
        frame.classList.remove("staging");
        frame.classList.add("visible");
        frame.setAttribute("src", url);
    }

    function showEpubError(message) {
        epubStagingToken++;
        epubStagingMode = null;
        hideEpubContinuous();
        resetContinuousTxtState();
        const frame = document.getElementById("epub-frame");
        if (frame) {
            frame.classList.remove("visible");
            frame.classList.remove("staging");
            frame.removeAttribute("src");
        }

        const rootElement = getScroller();
        if (rootElement) {
            rootElement.classList.remove("hidden");
            rootElement.classList.remove("staging");
        }

        const content = document.getElementById("reader-content");
        if (content) {
            content.classList.remove("hidden");
            content.innerHTML = "";
            const paragraph = document.createElement("p");
            paragraph.className = "reader-error";
            paragraph.textContent = message || "EPUB 章节加载失败";
            content.appendChild(paragraph);
        }
        window.requestAnimationFrame(updateOverlayScrollbar);
    }

    function setContent(html, startParagraphIndex, startOffset, startAtEnd) {
        resetContinuousTxtState();
        clearTxtEndOverscroll();
        epubStagingToken++;
        epubStagingMode = null;
        hideEpubFrame();
        const single = document.getElementById("epub-frame");
        if (single) {
            single.classList.remove("staging");
        }
        const scrollerRoot = getScroller();
        if (scrollerRoot) {
            scrollerRoot.classList.remove("staging");
        }
        const content = document.getElementById("reader-content");
        if (content) {
            content.classList.remove("hidden");
            content.classList.remove("continuous");
            content.innerHTML = html || "";
        }

        const scroller = getScroller();
        if (!scroller) {
            return;
        }

        boundaryWheelDirection = 0;
        boundaryWheelAt = 0;
        if (startAtEnd === true) {
            scrollToEnd();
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
        scroller.addEventListener("wheel", function (event) {
            if (event.ctrlKey || continuousTxtActive || continuousEpubActive) {
                return;
            }
            const deltaX = event.deltaX || 0;
            const deltaY = event.deltaY || 0;
            if (deltaY === 0 || Math.abs(deltaX) > Math.abs(deltaY)) {
                return;
            }

            const direction = deltaY > 0 ? 1 : -1;
            const atBottom = scroller.scrollTop + scroller.clientHeight >= scroller.scrollHeight - 1;
            const atTop = scroller.scrollTop <= 1;
            if ((direction > 0 && atBottom) || (direction < 0 && atTop)) {
                const now = performance.now();
                if (boundaryWheelDirection !== direction || now - boundaryWheelAt > 400) {
                    boundaryWheelDirection = direction;
                    boundaryWheelAt = now;
                    post({ type: "chapter-boundary", direction: direction });
                }
            } else {
                boundaryWheelDirection = 0;
            }
        }, { passive: true });

        scroller.addEventListener("scroll", function () {
            updateOverlayScrollbar();
            showOverlayScrollbar();
            if (continuousEpubActive) {
                const topFrame = getTopVisibleEpubFrame();
                if (topFrame && topFrame.getAttribute("data-adjust") === "1") {
                    topFrame.removeAttribute("data-adjust");
                }
                scheduleContinuousEpubPositionReport();
                checkContinuousEpubPrefetch();
            } else if (continuousTxtActive) {
                scheduleLocationReport();
                checkContinuousTxtPrefetch();
            } else {
                releaseTxtEndOverscrollIfSafe();
                scheduleLocationReport();
            }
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

    window.addEventListener("resize", function () {
        updateOverlayScrollbar();
        syncContinuousEpubFrameHeights();
    }, { passive: true });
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
        showEpubError,
        setContinuousContent,
        appendContinuousChapter,
        prependContinuousChapter,
        markContinuousTxtEdgeUnavailable,
        showEpubContinuousChapter,
        prepareEpubContinuousChapter,
        finishEpubContinuousTransition,
        prepareEpubSingleChapter,
        finishEpubSingleTransition,
        cancelEpubStaging,
        getContinuousEpubPosition,
        prependEpubContinuousChapter,
        appendEpubContinuousChapter,
        updateEpubContinuousFrameHeight,
        scrollEpubContinuousToChapter
    };

    post({ type: "ready" });
})();
