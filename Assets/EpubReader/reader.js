/* EPUB 阅读器：epubjs 渲染 + 目录/搜索/书签/朗读/进度/主题 */
(function () {
  "use strict";

  if (!window.ePub) {
    var failEl = document.getElementById("statusText");
    if (failEl) failEl.textContent = "加载 EPUB 引擎失败";
    return;
  }

  // ---- URL / 书籍标识 ----
  var params = new URLSearchParams(location.search);
  var fileParam = params.get("file") || "book.epub";
  var fileName = fileParam.split("/").pop() || "book.epub";
  // EdgeHTML 始终以虚拟名 book.epub 加载，真实缓存名经 cache 参数传入；
  // 进度/书签按 cache 区分，避免不同 EPUB 互相覆盖。
  var cacheParam = params.get("cache") || "";
  var storageName = cacheParam.split("/").pop() || fileName;

  // ---- DOM ----
  var statusText = document.getElementById("statusText");
  var percentText = document.getElementById("percentText");
  var tocPanel = document.getElementById("tocPanel");
  var searchPanel = document.getElementById("searchPanel");
  var bookmarksPanel = document.getElementById("bookmarksPanel");
  var settingsPanel = document.getElementById("settingsPanel");
  var tocBtn = document.getElementById("tocBtn");
  var searchBtn = document.getElementById("searchBtn");
  var bookmarkBtn = document.getElementById("bookmarkBtn");
  var settingsBtn = document.getElementById("settingsBtn");
  var prevBtn = document.getElementById("prevBtn");
  var nextBtn = document.getElementById("nextBtn");
  var immersiveBtn = document.getElementById("immersiveBtn");
  var immersiveExit = document.getElementById("immersiveExit");
  var bookTitleEl = document.getElementById("bookTitle");
  var searchInput = document.getElementById("searchInput");
  var searchClear = document.getElementById("searchClear");
  var searchResultsEl = document.getElementById("searchResults");
  var searchCountEl = document.getElementById("searchCount");
  var searchPrev = document.getElementById("searchPrev");
  var searchNext = document.getElementById("searchNext");
  var dotsRow = document.getElementById("dotsRow");
  var progressBar = document.getElementById("progressBar");
  var progressFill = document.getElementById("progressFill");
  var progressThumb = document.getElementById("progressThumb");
  var stage = document.getElementById("stage");
  var viewer = document.getElementById("viewer");
  var ttsBtn = document.getElementById("ttsBtn");

  // ---- 持久化 ----
  var GLOBAL_SETTINGS_KEY = "er_settings_global";

  function readJson(key) {
    try { return JSON.parse(localStorage.getItem(key)); } catch (e) { return null; }
  }
  function writeJson(key, value) {
    try { localStorage.setItem(key, JSON.stringify(value)); } catch (e) { }
  }
  function perBookKey(base) {
    return base + "_" + storageName;
  }

  // ---- 主题 ----
  var THEMES = {
    light: {
      color: "#333333", bg: "#ffffff", viewerBg: "#e6e6e6",
      heading: "#222222", link: "#0067b8", quoteBorder: "#d0d0d0",
      quoteText: "#444444", rule: "#dddddd"
    },
    sepia: {
      color: "#5b4636", bg: "#f4ecd8", viewerBg: "#e2d6bf",
      heading: "#4a3828", link: "#8a5a2b", quoteBorder: "#cdbb9a",
      quoteText: "#5b4636", rule: "#d6c7a8"
    },
    gray: {
      color: "#2f2f2f", bg: "#f2f2f2", viewerBg: "#d9d9d9",
      heading: "#222222", link: "#0067b8", quoteBorder: "#c8c8c8",
      quoteText: "#444444", rule: "#d5d5d5"
    },
    dark: {
      color: "#d6d6d6", bg: "#1e1e1e", viewerBg: "#101010",
      heading: "#ededed", link: "#7cbcff", quoteBorder: "#555555",
      quoteText: "#d0d0d0", rule: "#444444"
    }
  };
  var THEME_CLASSES = ["theme-light", "theme-sepia", "theme-gray", "theme-dark"];
  var SERIF_FONT = "Georgia, 'Times New Roman', 'Songti SC', serif";
  var SANS_FONT = "'Segoe UI', 'Microsoft YaHei', sans-serif";

  // 书籍自带样式通常会直接指定标题、链接和引用块颜色，优先级高于 body 的
  // 继承色。这里单独注入一份阅读器样式，保证四种主题下文字始终可读。
  function contentThemeCss(theme) {
    var th = THEMES[theme] || THEMES.light;
    return "h1, h2, h3, h4, h5, h6 { color: " + th.heading + " !important; border-color: " + th.rule + " !important; }\n" +
      "a { color: " + th.link + " !important; }\n" +
      "blockquote { color: " + th.quoteText + " !important; border-color: " + th.quoteBorder + " !important; }\n" +
      "hr { border-color: " + th.rule + " !important; }\n";
  }

  function injectContentTheme(contents) {
    if (!contents || typeof contents.addStylesheetCss !== "function") return;
    try {
      contents.addStylesheetCss(contentThemeCss(settings.theme), "er-reader-theme");
    } catch (e) { }
  }

  function applyContentTheme() {
    if (!rendition || typeof rendition.getContents !== "function") return;
    var contents;
    try { contents = rendition.getContents(); } catch (e) { return; }
    if (!contents) return;
    for (var i = 0; i < contents.length; i++) injectContentTheme(contents[i]);
  }

  function normalizeSettings(raw) {
    var s = raw || {};
    var fs = parseInt(String(s.fontSize), 10);
    if (!isFinite(fs)) fs = 100;
    if (fs < 70) fs = 70;
    if (fs > 200) fs = 200;
    var font = s.font;
    if (font !== "serif" && font !== "sans") font = "book";
    var lh = s.lineHeight;
    if (lh !== "book" && lh !== "1.4" && lh !== "1.6" && lh !== "1.9") lh = "1.6";
    var theme = THEMES[s.theme] ? s.theme : "light";
    var spread = s.spread;
    if (spread !== "single" && spread !== "double") spread = "auto";
    return {
      fontSize: fs,
      font: font,
      lineHeight: lh,
      theme: theme,
      spread: spread,
      textSpacing: !!s.textSpacing
    };
  }

  function loadSettings() {
    var stored = readJson(GLOBAL_SETTINGS_KEY);
    if (!stored) {
      // 迁移旧版按书保存的阅读设置
      stored = readJson(perBookKey("er_settings"));
      if (stored) writeJson(GLOBAL_SETTINGS_KEY, stored);
    }
    return normalizeSettings(stored);
  }

  function saveSettings() {
    writeJson(GLOBAL_SETTINGS_KEY, settings);
  }

  var settings = loadSettings();
  var bookmarks = readJson(perBookKey("er_bookmarks"));
  if (!bookmarks || typeof bookmarks.length !== "number") bookmarks = [];
  var savedProgress = readJson(perBookKey("er_progress")) || null;

  function setSelected(id, attr, value) {
    var root = document.getElementById(id);
    if (!root) return;
    var buttons = root.querySelectorAll("button");
    for (var i = 0; i < buttons.length; i++) {
      var selected = buttons[i].getAttribute("data-" + attr) === value;
      buttons[i].classList.toggle("sel", selected);
      buttons[i].setAttribute("aria-pressed", selected ? "true" : "false");
    }
  }

  function applyThemeClass() {
    for (var i = 0; i < THEME_CLASSES.length; i++) document.body.classList.remove(THEME_CLASSES[i]);
    document.body.classList.add("theme-" + settings.theme);
  }

  function updateSettingsUi() {
    var sizeEl = document.getElementById("fontSizeValue");
    if (sizeEl) sizeEl.textContent = settings.fontSize + "%";
    var fontSelect = document.getElementById("fontSelect");
    if (fontSelect) fontSelect.value = settings.font;
    setSelected("lhOpts", "lh", settings.lineHeight);
    setSelected("spreadOpts", "spread", settings.spread);
    setSelected("themeOpts", "theme", settings.theme);
    var spacingToggle = document.getElementById("spacingToggle");
    var spacingState = document.getElementById("spacingState");
    if (spacingToggle) {
      spacingToggle.classList.toggle("on", !!settings.textSpacing);
      spacingToggle.setAttribute("aria-checked", settings.textSpacing ? "true" : "false");
    }
    if (spacingState) spacingState.textContent = settings.textSpacing ? "开" : "关";
  }

  function applySettings() {
    applyThemeClass();
    updateSettingsUi();
    if (rendition && rendition.themes) {
      var th = THEMES[settings.theme] || THEMES.light;
      var themes = rendition.themes;
      themes.fontSize(settings.fontSize + "%");
      if (settings.font === "book") {
        if (typeof themes.removeOverride === "function") themes.removeOverride("font-family");
      } else {
        themes.font(settings.font === "serif" ? SERIF_FONT : SANS_FONT);
      }
      if (settings.lineHeight === "book") {
        if (typeof themes.removeOverride === "function") themes.removeOverride("line-height");
      } else {
        themes.override("line-height", settings.lineHeight);
      }
      if (settings.textSpacing) {
        themes.override("letter-spacing", "0.02em");
        themes.override("word-spacing", "0.08em");
      } else if (typeof themes.removeOverride === "function") {
        themes.removeOverride("letter-spacing");
        themes.removeOverride("word-spacing");
      }
      themes.override("color", th.color);
      themes.override("background-color", th.bg);
    }
    applyContentTheme();
    refreshSearchAnnotation();
    var layoutSig = flowLayoutSignature();
    if (flowAppliedLayoutSig === null) {
      flowAppliedLayoutSig = layoutSig;
    } else if (layoutSig !== flowAppliedLayoutSig) {
      flowAppliedLayoutSig = layoutSig;
      scheduleFlowRelayout();
    }
  }

  // ---- 状态栏 ----
  var statusTimer = null;
  var statusSticky = false;
  var currentCfi = null;
  var currentHref = null;

  function setStatus(text, holdMs) {
    if (statusTimer) {
      clearTimeout(statusTimer);
      statusTimer = null;
    }
    statusSticky = (holdMs === 0);
    statusText.textContent = text;
    statusText.title = text;
    if (holdMs !== 0) {
      var ms = typeof holdMs === "number" ? holdMs : 2500;
      statusTimer = setTimeout(function () {
        statusTimer = null;
        updateStatusChapter();
      }, ms);
    }
  }

  function resumeStatus() {
    statusSticky = false;
    if (statusTimer) {
      clearTimeout(statusTimer);
      statusTimer = null;
    }
    updateStatusChapter();
  }

  function updateStatusChapter() {
    if (statusSticky || statusTimer) return;
    var label = currentHref ? chapterLabelFor(currentHref) : "";
    if (!label) label = "正在打开电子书…";
    statusText.textContent = label;
    statusText.title = label;
  }

  // ---- 目录 / href 匹配 ----
  var tocItems = [];
  var tocEntries = [];
  var fullSpine = [];
  var spineSections = [];
  var fullHrefIndex = {};
  var dotItems = [];
  var book, rendition;
  var locationsReady = false;
  var lastPercent = 0;
  var lastSpread = "none";
  var flowStitchGen = 0;
  var flowTurnBusy = false;
  var flowTurnPending = false;
  var flowPendingDir = "next";
  var flowPrefetchBusy = false;
  var flowPrefetchSuspended = false;
  var flowPrefetchScroll = -1;
  var flowPrefetchRetries = 0;
  var flowRelayoutTimer = null;
  var flowAppliedLayoutSig = null;

  function stripHash(href) {
    if (!href) return "";
    var s = String(href);
    var i = s.indexOf("#");
    return i >= 0 ? s.substring(0, i) : s;
  }

  function safeDecode(text) {
    try { return decodeURIComponent(text); } catch (e) { return text; }
  }

  function baseName(href) {
    var s = stripHash(href);
    var i = s.lastIndexOf("/");
    return i >= 0 ? s.substring(i + 1) : s;
  }

  function hrefScore(a, b) {
    if (!a || !b) return 0;
    var aa = stripHash(a);
    var bb = stripHash(b);
    if (aa === bb) return 3;
    var ad = safeDecode(aa);
    var bd = safeDecode(bb);
    if (ad === bd) return 3;
    if (aa.length > bb.length && aa.substring(aa.length - bb.length - 1) === "/" + bb) return 2;
    if (bb.length > aa.length && bb.substring(bb.length - aa.length - 1) === "/" + aa) return 2;
    var ab = baseName(aa);
    var bbase = baseName(bb);
    if (ab && bbase && (ab === bbase || safeDecode(ab) === safeDecode(bbase))) return 1;
    return 0;
  }

  function prettyHref(href) {
    var s = stripHash(href || "");
    var b = baseName(s);
    try { b = safeDecode(b); } catch (e) { }
    b = b.replace(/\.(xhtml|html|htm)$/i, "");
    return b || "阅读中";
  }

  function findTocEntry(href) {
    if (!href || !tocEntries.length) return null;
    var best = null;
    var bestScore = 0;
    var bestDepth = -1;
    for (var i = 0; i < tocEntries.length; i++) {
      var entry = tocEntries[i];
      var score = hrefScore(href, entry.item.href);
      if (score > bestScore || (score === bestScore && score > 0 && entry.depth > bestDepth)) {
        best = entry;
        bestScore = score;
        bestDepth = entry.depth;
      }
    }
    return best;
  }

  function chapterLabelFor(href) {
    var entry = findTocEntry(href);
    if (entry && entry.item.label) return entry.item.label;
    return prettyHref(href);
  }

  function spineIndexForHref(href) {
    if (!href) return null;
    var key = stripHash(href);
    if (fullHrefIndex[key] != null) return fullHrefIndex[key];
    var decoded = safeDecode(key);
    if (fullHrefIndex[decoded] != null) return fullHrefIndex[decoded];
    for (var i = 0; i < fullSpine.length; i++) {
      if (hrefScore(href, fullSpine[i]) > 0) return i;
    }
    return null;
  }

  function sectionForHref(href) {
    var idx = spineIndexForHref(href);
    if (idx != null && spineSections[idx]) return spineSections[idx];
    try { return book && book.spine ? book.spine.get(href) : null; } catch (e) { return null; }
  }

  function tocPercentFor(item) {
    if (!item || !item.href) return null;
    var section = sectionForHref(item.href);
    if (locationsReady && section && section.cfiBase && book && book.locations) {
      try {
        var pct = book.locations.percentageFromCfi(section.cfiBase);
        if (isFinite(pct)) return Math.max(0, Math.min(100, Math.round(pct * 100)));
      } catch (e) { }
    }
    var idx = spineIndexForHref(item.href);
    if (idx != null && fullSpine.length > 1) {
      return Math.max(0, Math.min(100, Math.round(idx / (fullSpine.length - 1) * 100)));
    }
    return null;
  }

  function renderToc() {
    var listEl = document.getElementById("tocList");
    listEl.innerHTML = "";
    tocEntries = [];
    if (!tocItems.length) {
      var empty = document.createElement("div");
      empty.className = "empty-tip";
      empty.textContent = "本书没有可用的目录";
      listEl.appendChild(empty);
      return;
    }
    listEl.appendChild(buildTocList(tocItems, 0));
    updateTocPercents();
    updateTocActive(currentHref, false);
  }

  function buildTocList(items, depth) {
    var ul = document.createElement("ul");
    for (var i = 0; i < items.length; i++) {
      var item = items[i];
      if (!item || !item.label) continue;
      var li = document.createElement("li");
      var btn = document.createElement("button");
      btn.type = "button";
      btn.className = "toc-item";
      btn.title = item.label;
      btn.setAttribute("data-href", item.href || "");
      btn.style.paddingLeft = (8 + depth * 14) + "px";

      var label = document.createElement("span");
      label.className = "toc-label";
      label.textContent = item.label;
      var pct = document.createElement("span");
      pct.className = "toc-pct";
      btn.appendChild(label);
      btn.appendChild(pct);

      (function (tocItem) {
        btn.addEventListener("click", function () {
          closePanels(true);
          goToHref(tocItem.href);
        });
      })(item);

      li.appendChild(btn);
      tocEntries.push({ item: item, btn: btn, pctEl: pct, depth: depth });
      if (item.subitems && item.subitems.length) {
        li.appendChild(buildTocList(item.subitems, depth + 1));
      }
      ul.appendChild(li);
    }
    return ul;
  }

  function updateTocPercents() {
    for (var i = 0; i < tocEntries.length; i++) {
      var entry = tocEntries[i];
      var pct = tocPercentFor(entry.item);
      entry.pctEl.textContent = pct != null ? pct + "%" : "";
    }
  }

  function updateTocActive(href, scroll) {
    if (!tocEntries.length) return;
    var entry = findTocEntry(href);
    for (var i = 0; i < tocEntries.length; i++) {
      var active = tocEntries[i] === entry;
      tocEntries[i].btn.classList.toggle("active", active);
      if (active) tocEntries[i].btn.setAttribute("aria-current", "true");
      else tocEntries[i].btn.removeAttribute("aria-current");
    }
    if (scroll && entry) scrollPanelTo(entry.btn, tocPanel);
  }

  function scrollPanelTo(el, panel) {
    if (!el || !panel || panel.classList.contains("hidden")) return;
    try {
      var er = el.getBoundingClientRect();
      var pr = panel.getBoundingClientRect();
      if (er.top < pr.top + 28) panel.scrollTop -= (pr.top + 28 - er.top);
      else if (er.bottom > pr.bottom - 10) panel.scrollTop += (er.bottom - (pr.bottom - 10));
    } catch (e) { }
  }

  // ---- 章节圆点 ----
  function buildDots() {
    dotItems = [];
    var source = tocEntries;
    if (source.length >= 2) {
      var step = source.length > 24 ? Math.ceil(source.length / 24) : 1;
      for (var i = 0; i < source.length; i += step) {
        var entry = source[i];
        dotItems.push({
          href: entry.item.href,
          label: entry.item.label || "章节",
          index: spineIndexForHref(entry.item.href),
          pct: tocPercentFor(entry.item),
          entry: entry
        });
      }
    } else if (fullSpine.length) {
      var n = fullSpine.length;
      var step2 = n > 24 ? Math.ceil(n / 24) : 1;
      for (var j = 0; j < n; j += step2) {
        dotItems.push({
          href: fullSpine[j],
          label: "位置 " + (j + 1) + " / " + n,
          index: j,
          pct: n > 1 ? Math.round(j / (n - 1) * 100) : 0,
          entry: null
        });
      }
    }
    renderDots();
  }

  function dotTitle(item) {
    if (!item) return "";
    return item.label + (item.pct != null ? " · " + item.pct + "%" : "");
  }

  function renderDots() {
    dotsRow.innerHTML = "";
    for (var i = 0; i < dotItems.length; i++) {
      (function (item) {
        var dot = document.createElement("button");
        dot.type = "button";
        dot.className = "chapter-dot";
        dot.title = dotTitle(item);
        dot.setAttribute("aria-label", dotTitle(item));
        dot.addEventListener("click", function () {
          goToHref(item.href);
        });
        dotsRow.appendChild(dot);
      })(dotItems[i]);
    }
    updateDots(currentHref);
  }

  function updateDotTitles() {
    var dots = dotsRow.querySelectorAll(".chapter-dot");
    for (var i = 0; i < dotItems.length && i < dots.length; i++) {
      if (dotItems[i].entry) dotItems[i].pct = tocPercentFor(dotItems[i].entry.item);
      dots[i].title = dotTitle(dotItems[i]);
      dots[i].setAttribute("aria-label", dotTitle(dotItems[i]));
    }
  }

  function updateDots(href) {
    var dots = dotsRow.querySelectorAll(".chapter-dot");
    for (var i = 0; i < dots.length; i++) dots[i].classList.remove("active");
    if (!dotItems.length || !href) return;
    var curIdx = spineIndexForHref(href);
    var best = -1;
    if (curIdx != null) {
      for (var j = 0; j < dotItems.length; j++) {
        if (dotItems[j].index != null && dotItems[j].index >= 0 && dotItems[j].index <= curIdx) best = j;
        else if (dotItems[j].index != null && dotItems[j].index > curIdx) break;
      }
    } else {
      for (var k = 0; k < dotItems.length; k++) {
        if (hrefScore(href, dotItems[k].href) > 0) { best = k; break; }
      }
    }
    if (best >= 0 && dots[best]) dots[best].classList.add("active");
  }

  // ---- 进度 ----
  function clampPct(pct) {
    if (!isFinite(pct)) return 0;
    return Math.max(0, Math.min(100, Math.round(pct)));
  }

  function updateProgress(pct) {
    var value = clampPct(pct);
    lastPercent = value;
    progressFill.style.width = value + "%";
    progressThumb.style.left = value + "%";
    percentText.textContent = value + "%";
    progressBar.setAttribute("aria-valuenow", String(value));
    progressBar.setAttribute("aria-valuetext", value + "%");
  }

  function estimatePercentForHref(href) {
    var idx = spineIndexForHref(href);
    if (idx == null || fullSpine.length <= 1) return 0;
    return Math.round(idx / (fullSpine.length - 1) * 100);
  }

  function syncProgressFromCfi() {
    if (!locationsReady || !currentCfi || !book || !book.locations) return;
    try {
      var pct = book.locations.percentageFromCfi(currentCfi);
      if (isFinite(pct)) updateProgress(pct * 100);
    } catch (e) { }
  }

  var saveProgressTimer = null;

  function saveProgressNow() {
    if (!currentCfi) return;
    var prog = {
      cfi: currentCfi,
      href: currentHref,
      percent: lastPercent / 100,
      updated: Date.now()
    };
    writeJson(perBookKey("er_progress"), prog);
  }

  function saveProgress() {
    if (saveProgressTimer) clearTimeout(saveProgressTimer);
    saveProgressTimer = setTimeout(function () {
      saveProgressTimer = null;
      saveProgressNow();
    }, 600);
  }

  function buildLocations() {
    if (!book || !book.locations) return;
    book.locations.generate().then(function () {
      locationsReady = true;
      updateTocPercents();
      updateDotTitles();
      if (currentCfi) syncProgressFromCfi();
    }).catch(function () { });
  }

  function chapterAtPercent(pct) {
    if (!fullSpine.length) return "阅读中";
    var idx = Math.floor(clampPct(pct) / 100 * fullSpine.length);
    if (idx >= fullSpine.length) idx = fullSpine.length - 1;
    return chapterLabelFor(fullSpine[idx]);
  }

  var pendingPct = 0;

  function previewProgress(e) {
    var rect = progressBar.getBoundingClientRect();
    if (!rect.width) return;
    var x = Math.max(0, Math.min(rect.width, e.clientX - rect.left));
    pendingPct = x / rect.width * 100;
    updateProgress(pendingPct);
    setStatus("跳转到：" + chapterAtPercent(pendingPct) + " · " + Math.round(pendingPct) + "%", 0);
  }

  function commitProgress() {
    if (dragging) {
      dragging = false;
      progressBar.classList.remove("dragging");
    }
    if (!rendition) {
      resumeStatus();
      return;
    }
    var pct = clampPct(pendingPct);
    if (locationsReady) {
      try {
        var cfi = book.locations.cfiFromPercentage(pct / 100);
        if (cfi) {
          resumeStatus();
          rendition.display(cfi).catch(function () { setStatus("无法跳转到该位置", 3000); });
          return;
        }
      } catch (e) { }
    }
    if (fullSpine.length) {
      var idx = Math.floor(pct / 100 * fullSpine.length);
      if (idx >= fullSpine.length) idx = fullSpine.length - 1;
      resumeStatus();
      rendition.display(fullSpine[idx]).catch(function () { setStatus("无法跳转到该位置", 3000); });
      return;
    }
    resumeStatus();
  }

  var dragging = false;

  // ---- 书签 ----
  function formatTime(ts) {
    var d = new Date(ts);
    if (!isFinite(d.getTime())) return "";
    var h = d.getHours();
    var m = d.getMinutes();
    return (h < 10 ? "0" + h : h) + ":" + (m < 10 ? "0" + m : m);
  }

  function updateBookmarkBtn() {
    var active = false;
    for (var i = 0; i < bookmarks.length; i++) {
      if (bookmarks[i].cfi === currentCfi) { active = true; break; }
    }
    bookmarkBtn.classList.toggle("active", active);
    bookmarkBtn.setAttribute("aria-pressed", active ? "true" : "false");
    var rows = document.querySelectorAll("#bookmarksList .bookmark-row");
    for (var j = 0; j < rows.length; j++) {
      rows[j].classList.toggle("active", !!currentCfi && rows[j].getAttribute("data-cfi") === currentCfi);
    }
  }

  function addCurrentBookmark() {
    if (!currentCfi) return;
    for (var i = 0; i < bookmarks.length; i++) {
      if (bookmarks[i].cfi === currentCfi) {
        setStatus("当前页已在书签中", 2500);
        return;
      }
    }
    var label = chapterLabelFor(currentHref);
    var bm = {
      cfi: currentCfi,
      href: currentHref,
      label: label,
      chapter: label,
      created: Date.now()
    };
    if (locationsReady && book && book.locations) {
      try { bm.percent = book.locations.percentageFromCfi(currentCfi); } catch (e) { }
    }
    bookmarks.unshift(bm);
    writeJson(perBookKey("er_bookmarks"), bookmarks);
    updateBookmarkBtn();
    renderBookmarks();
    setStatus("已添加书签", 2000);
  }

  function renderBookmarks() {
    var listEl = document.getElementById("bookmarksList");
    listEl.innerHTML = "";
    if (!bookmarks.length) {
      var empty = document.createElement("div");
      empty.className = "bookmark-empty";
      var emptyIcon = document.createElement("span");
      emptyIcon.className = "bookmark-empty-icon";
      emptyIcon.setAttribute("aria-hidden", "true");
      emptyIcon.innerHTML = "&#xE8A5;";
      var emptyText = document.createElement("div");
      emptyText.className = "bookmark-empty-text";
      emptyText.textContent = "你将会在这里找到你的书签。";
      empty.appendChild(emptyIcon);
      empty.appendChild(emptyText);
      listEl.appendChild(empty);
      return;
    }
    for (var i = 0; i < bookmarks.length; i++) {
      (function (bm, idx) {
        var row = document.createElement("div");
        row.className = "bookmark-row";
        row.setAttribute("role", "button");
        row.setAttribute("tabindex", "0");
        row.setAttribute("data-cfi", bm.cfi || "");
        row.title = bm.label || "";
        if (bm.cfi && bm.cfi === currentCfi) row.classList.add("active");

        var icon = document.createElement("span");
        icon.className = "bookmark-icon";
        icon.setAttribute("aria-hidden", "true");
        icon.innerHTML = "&#xE8A5;";

        var info = document.createElement("div");
        info.className = "bookmark-info";
        var label = document.createElement("div");
        label.className = "bookmark-label";
        label.textContent = bm.label || bm.chapter || "书签";
        var sub = document.createElement("div");
        sub.className = "bookmark-sub";
        sub.textContent = formatTime(bm.created);
        info.appendChild(label);
        info.appendChild(sub);

        var pctEl = document.createElement("span");
        pctEl.className = "bookmark-pct";
        pctEl.textContent = bm.percent != null ? Math.round(bm.percent * 100) + "%" : "";

        var del = document.createElement("button");
        del.type = "button";
        del.className = "bookmark-del";
        del.innerHTML = "&#xE711;";
        del.title = "删除书签";
        del.setAttribute("aria-label", "删除书签：" + (bm.label || ""));
        del.addEventListener("click", function (e) {
          e.stopPropagation();
          bookmarks.splice(idx, 1);
          writeJson(perBookKey("er_bookmarks"), bookmarks);
          renderBookmarks();
          updateBookmarkBtn();
          setStatus("已删除书签", 1500);
        });

        row.appendChild(icon);
        row.appendChild(info);
        row.appendChild(pctEl);
        row.appendChild(del);
        row.addEventListener("click", function () {
          if (!rendition) return;
          closePanels(true);
          if (bm.cfi) rendition.display(bm.cfi).catch(function () { if (bm.href) rendition.display(bm.href); });
          else if (bm.href) goToHref(bm.href);
        });
        row.addEventListener("keydown", function (e) {
          if (e.target !== row) return;
          if (e.key === "Enter" || e.key === " ") {
            e.preventDefault();
            row.click();
          }
        });
        listEl.appendChild(row);
      })(bookmarks[i], i);
    }
  }

  // ---- 搜索 ----
  var SEARCH_RESULT_LIMIT = 300;
  var searchState = {
    generation: 0,
    query: "",
    results: [],
    active: -1,
    running: false,
    error: "",
    chapterCount: 0,
    truncated: false,
    annotationCfi: null
  };
  var searchTimer = null;
  var searchComposing = false;

  function setSearchCount(text) {
    if (searchCountEl) searchCountEl.textContent = text;
  }

  function setSearchNavEnabled(enabled) {
    if (searchPrev) searchPrev.disabled = !enabled;
    if (searchNext) searchNext.disabled = !enabled;
  }

  function htmlToText(html) {
    var tmp = document.createElement("div");
    tmp.innerHTML = String(html || "");
    var junk = tmp.querySelectorAll("script,style,noscript,head,svg");
    for (var i = 0; i < junk.length; i++) {
      if (junk[i].parentNode) junk[i].parentNode.removeChild(junk[i]);
    }
    return (tmp.textContent || "").replace(/\s+/g, " ").trim();
  }

  function resolveChapterText(href) {
    var p = null;
    try {
      var absolute = typeof book.resolve === "function" ? book.resolve(href) : href;
      if (book.archive && typeof book.archive.getText === "function") {
        p = book.archive.getText(absolute);
      }
    } catch (e) { }
    if (p !== null && p !== undefined) {
      if (typeof p.then === "function") {
        return p.then(function (v) { return String(v || ""); }, function () { return ""; });
      }
      return Promise.resolve(String(p || ""));
    }
    try {
      var r = book.request(href, "text");
      if (r && typeof r.then === "function") {
        return r.then(function (v) { return String(v || ""); }, function () { return ""; });
      }
      return Promise.resolve(String(r || ""));
    } catch (e2) {
      return Promise.resolve("");
    }
  }

  function cleanExcerpt(text) {
    var s = String(text || "").replace(/\s+/g, " ").trim();
    if (s.length > 160) s = s.substring(0, 157) + "…";
    return s;
  }

  function parseHtmlDocument(html) {
    if (!html || typeof DOMParser === "undefined") return null;
    var doc = null;
    try {
      doc = new DOMParser().parseFromString(String(html), "application/xhtml+xml");
    } catch (e) { }
    if (!doc || !doc.documentElement ||
        String(doc.documentElement.nodeName).toLowerCase() === "parsererror") {
      try { doc = new DOMParser().parseFromString(String(html), "text/html"); } catch (e2) { doc = null; }
    }
    if (!doc || !doc.documentElement) return null;
    return doc;
  }

  var SEARCH_MATCH_LIMIT_PER_CHAPTER = 120;
  var SEARCH_SKIP_TAGS = {
    SCRIPT: 1, STYLE: 1, NOSCRIPT: 1, TEXTAREA: 1, INPUT: 1,
    SELECT: 1, OPTION: 1, SVG: 1, TITLE: 1
  };
  var SEARCH_BLOCK_TAGS = {
    P: 1, DIV: 1, LI: 1, TD: 1, TH: 1, BLOCKQUOTE: 1, PRE: 1,
    DD: 1, DT: 1, SECTION: 1, ARTICLE: 1, FIGCAPTION: 1,
    H1: 1, H2: 1, H3: 1, H4: 1, H5: 1, H6: 1
  };

  function excerptAround(text, index, queryLength) {
    var start = Math.max(0, index - 60);
    var end = Math.min(text.length, index + queryLength + 100);
    var s = String(text || "").substring(start, end).replace(/\s+/g, " ").trim();
    if (start > 0) s = "…" + s;
    if (end < text.length) s += "…";
    return s;
  }

  function searchExcerpt(text, index, queryLength, query, parent) {
    var local = excerptAround(text, index, queryLength);
    if (local.length >= 48 || !parent) return local;
    var block = parent;
    for (var depth = 0; block && block.nodeType === 1 && depth < 5; depth++) {
      var tag = String(block.nodeName || "").toUpperCase();
      if (SEARCH_BLOCK_TAGS[tag]) break;
      block = block.parentNode;
    }
    if (!block || block.nodeType !== 1) return local;
    var full = String(block.textContent || "");
    if (full.length <= text.length) return local;
    var at = full.toLowerCase().indexOf(String(query || "").toLowerCase());
    if (at < 0) return local;
    var expanded = excerptAround(full, at, queryLength);
    return expanded.length > local.length ? expanded : local;
  }

  // 逐文本节点查找，用 section.cfiFromRange 生成 CFI。
  // 不用 Section.search：它按 10 个文本节点一个窗口只取第一处，
  // 且会遍历 head/style，可能把 CSS 里的词当成正文命中。
  function searchDocument(doc, query, section) {
    var matches = [];
    var q = String(query || "").toLowerCase();
    if (!doc || !q || !section || typeof section.cfiFromRange !== "function") return matches;
    var root = doc.body || doc.documentElement;
    if (!root) return matches;
    var walker;
    try { walker = doc.createTreeWalker(root, 4, null, false); } catch (e) { return matches; }
    var node;
    while ((node = walker.nextNode())) {
      if (matches.length >= SEARCH_MATCH_LIMIT_PER_CHAPTER) break;
      var text = node.nodeValue;
      if (!text) continue;
      var parent = node.parentNode;
      var tag = parent && parent.nodeName ? String(parent.nodeName).toUpperCase() : "";
      if (SEARCH_SKIP_TAGS[tag]) continue;
      var lower = text.toLowerCase();
      var pos = 0;
      var idx;
      while ((idx = lower.indexOf(q, pos)) >= 0) {
        try {
          var range = doc.createRange();
          range.setStart(node, idx);
          range.setEnd(node, idx + q.length);
          matches.push({
            cfi: section.cfiFromRange(range),
            excerpt: searchExcerpt(text, idx, q.length, query, parent)
          });
        } catch (e2) { }
        pos = idx + Math.max(1, q.length);
        if (matches.length >= SEARCH_MATCH_LIMIT_PER_CHAPTER) break;
      }
    }
    return matches;
  }

  function searchSection(section, query) {
    if (!section || typeof section.cfiFromRange !== "function") return Promise.resolve([]);
    if (section.document) {
      try { return Promise.resolve(searchDocument(section.document, query, section)); }
      catch (e) { return Promise.resolve([]); }
    }
    return resolveChapterText(section.href).then(function (html) {
      var doc = parseHtmlDocument(html);
      return doc ? searchDocument(doc, query, section) : [];
    }, function () { return []; });
  }

  function mapLimit(items, limit, worker) {
    return new Promise(function (resolve, reject) {
      var results = new Array(items.length);
      var next = 0;
      var active = 0;
      var done = 0;
      var failed = false;
      if (!items.length) { resolve(results); return; }
      function launch() {
        if (failed) return;
        while (active < limit && next < items.length) {
          (function (index) {
            active++;
            worker(items[index], index).then(function (value) {
              results[index] = value;
              active--;
              done++;
              if (done === items.length) resolve(results);
              else launch();
            }, function (err) {
              failed = true;
              reject(err);
            });
          })(next++);
        }
      }
      launch();
    });
  }

  function appendHighlightedText(el, text, query) {
    if (!query) {
      el.appendChild(document.createTextNode(text));
      return;
    }
    var lower = text.toLowerCase();
    var q = query.toLowerCase();
    var pos = 0;
    var idx;
    while ((idx = lower.indexOf(q, pos)) >= 0) {
      if (idx > pos) el.appendChild(document.createTextNode(text.substring(pos, idx)));
      var mark = document.createElement("mark");
      mark.textContent = text.substring(idx, idx + q.length);
      el.appendChild(mark);
      pos = idx + q.length;
    }
    if (pos < text.length) el.appendChild(document.createTextNode(text.substring(pos)));
  }

  function searchBook(query) {
    query = String(query || "").trim();
    var generation = ++searchState.generation;
    searchState.query = query;
    searchState.results = [];
    searchState.active = -1;
    searchState.running = false;
    searchState.error = "";
    searchState.chapterCount = 0;
    searchState.truncated = false;
    clearSearchAnnotation();
    if (!query) {
      renderSearchResults();
      setSearchCount("输入关键词开始搜索");
      setSearchNavEnabled(false);
      resumeStatus();
      return;
    }
    if (!book || !book.loaded || !book.loaded.spine) {
      searchState.error = "书籍尚未加载完成";
      renderSearchResults();
      setSearchCount("书籍尚未加载完成");
      setSearchNavEnabled(false);
      setStatus("书籍尚未加载完成", 2500);
      return;
    }
    searchState.running = true;
    renderSearchResults();
    setSearchCount("搜索中…");
    setSearchNavEnabled(false);
    setStatus("正在搜索全书…", 0);

    book.loaded.spine.then(function (spine) {
      var n = spineLength(spine);
      var items = [];
      for (var i = 0; i < n; i++) {
        items.push({ index: i, section: spine.get(i) });
      }
      return mapLimit(items, 3, function (item) {
        if (!item.section) return Promise.resolve(null);
        return searchSection(item.section, query).then(function (matches) {
          return { index: item.index, href: item.section.href, matches: matches || [] };
        });
      });
    }).then(function (list) {
      if (generation !== searchState.generation) return;
      var results = [];
      var chapterSet = {};
      var chapterCount = 0;
      var chapterTotals = {};
      var truncated = false;
      var order = 0;
      for (var i = 0; i < list.length; i++) {
        var chapter = list[i];
        if (!chapter || !chapter.matches.length) continue;
        if (!chapterSet[chapter.index]) {
          chapterSet[chapter.index] = true;
          chapterCount++;
        }
        chapterTotals[chapter.index] = chapter.matches.length;
        var label = chapterLabelFor(chapter.href) || ("第 " + (chapter.index + 1) + " 个位置");
        for (var j = 0; j < chapter.matches.length; j++) {
          if (results.length >= SEARCH_RESULT_LIMIT) {
            truncated = true;
            continue;
          }
          var match = chapter.matches[j];
          if (!match || !match.cfi) continue;
          results.push({
            spineIndex: chapter.index,
            href: chapter.href,
            label: label,
            cfi: match.cfi,
            excerpt: cleanExcerpt(match.excerpt),
            chapterTotal: chapterTotals[chapter.index],
            order: order++
          });
        }
      }
      results.sort(function (a, b) {
        return a.spineIndex - b.spineIndex || a.order - b.order;
      });
      searchState.results = results;
      searchState.chapterCount = chapterCount;
      searchState.truncated = truncated;
      searchState.running = false;
      searchState.active = -1;
      renderSearchResults();
      if (!results.length) {
        setSearchCount("没有找到匹配内容");
        setSearchNavEnabled(false);
        setStatus("搜索完成，无匹配", 2500);
      } else {
        setSearchNavEnabled(true);
        setSearchSummary();
        setStatus("找到 " + results.length + (truncated ? "+" : "") + " 处匹配", 2500);
      }
    }).catch(function () {
      if (generation !== searchState.generation) return;
      searchState.running = false;
      searchState.error = "搜索失败，请重试";
      searchState.results = [];
      searchState.active = -1;
      renderSearchResults();
      setSearchCount("搜索失败");
      setSearchNavEnabled(false);
      setStatus("搜索失败", 3000);
    });
  }

  function renderSearchResults() {
    searchResultsEl.innerHTML = "";
    if (!searchState.query) return;
    if (searchState.running) {
      var tip = document.createElement("div");
      tip.className = "empty-tip";
      tip.textContent = "正在搜索…";
      searchResultsEl.appendChild(tip);
      return;
    }
    if (searchState.error) {
      var failed = document.createElement("div");
      failed.className = "empty-tip";
      failed.textContent = searchState.error;
      searchResultsEl.appendChild(failed);
      return;
    }
    if (!searchState.results.length) {
      var empty = document.createElement("div");
      empty.className = "empty-tip";
      empty.textContent = "没有找到匹配内容";
      searchResultsEl.appendChild(empty);
      return;
    }
    for (var i = 0; i < searchState.results.length; i++) {
      (function (result, index) {
        var chapterStart = index === 0 ||
          searchState.results[index - 1].spineIndex !== result.spineIndex;
        var row = document.createElement("div");
        row.className = "search-result" +
          (chapterStart ? " chapter-start" : "") +
          (index === searchState.active ? " active" : "");
        row.setAttribute("role", "button");
        row.setAttribute("tabindex", "0");
        row.setAttribute("aria-label", "定位到 " + result.label + " 第 " + (index + 1) + " 处");
        row.title = result.label + (result.excerpt ? " · " + result.excerpt : "");

        if (chapterStart) {
          var label = document.createElement("div");
          label.className = "search-label";
          label.appendChild(document.createTextNode(result.label));
          var count = document.createElement("span");
          count.className = "search-count";
          count.textContent = " · " + result.chapterTotal + " 处";
          label.appendChild(count);
          row.appendChild(label);
        }

        var snippet = document.createElement("div");
        snippet.className = "search-snippet";
        appendHighlightedText(snippet, result.excerpt || result.label, searchState.query);
        row.appendChild(snippet);

        row.addEventListener("click", function () { jumpToSearchResult(index); });
        row.addEventListener("keydown", function (e) {
          if (e.key === "Enter" || e.key === " ") {
            e.preventDefault();
            jumpToSearchResult(index);
          }
        });
        searchResultsEl.appendChild(row);
      })(searchState.results[i], i);
    }
  }

  function setSearchSummary() {
    if (!searchState.results.length) {
      setSearchCount("没有找到匹配内容");
      return;
    }
    if (searchState.truncated) {
      setSearchCount("共 " + searchState.results.length + " 处 · 仅显示前 " +
        SEARCH_RESULT_LIMIT + " 处");
    } else {
      setSearchCount("共 " + searchState.results.length + " 处 · " +
        searchState.chapterCount + " 章");
    }
  }

  function updateSearchActive(scroll) {
    var rows = searchResultsEl.querySelectorAll(".search-result");
    for (var i = 0; i < rows.length; i++) {
      rows[i].classList.toggle("active", i === searchState.active);
    }
    if (searchState.active >= 0 && searchState.active < rows.length) {
      var suffix = searchState.truncated
        ? " · 仅显示前 " + SEARCH_RESULT_LIMIT + " 处"
        : " · 共 " + searchState.chapterCount + " 章";
      setSearchCount("第 " + (searchState.active + 1) + " / " +
        searchState.results.length + " 处" + suffix);
      if (scroll) scrollPanelTo(rows[searchState.active], searchPanel);
    }
  }

  function jumpToSearchResult(index) {
    if (!searchState.results.length || !rendition) return;
    if (index < 0) index = searchState.results.length - 1;
    if (index >= searchState.results.length) index = 0;
    searchState.active = index;
    updateSearchActive(true);
    var result = searchState.results[index];
    var generation = searchState.generation;
    var target = result.cfi || result.href;

    function finish() {
      if (generation !== searchState.generation ||
          searchState.results[searchState.active] !== result) return;
      applySearchAnnotation(result);
      setStatus("已定位：" + result.label + " · 第 " + (index + 1) +
        " / " + searchState.results.length + " 处", 2600);
    }

    function fail() {
      if (generation !== searchState.generation) return;
      setStatus("定位失败", 3000);
    }

    setStatus("正在定位：" + result.label + " · 第 " + (index + 1) + " 处", 0);
    if (!target) {
      fail();
      return;
    }
    rendition.display(target).then(finish, function () {
      if (target !== result.href && result.href) {
        rendition.display(result.href).then(finish, fail);
      } else {
        fail();
      }
    });
  }

  // ---- 搜索高亮：用 epub.js annotation 覆盖层，避免改动正文 DOM 影响 CFI ----
  function clearSearchAnnotation() {
    var cfi = searchState.annotationCfi;
    searchState.annotationCfi = null;
    if (!cfi || !rendition || !rendition.annotations) return;
    try { rendition.annotations.remove(cfi, "highlight"); } catch (e) { }
  }

  function applySearchAnnotation(result) {
    clearSearchAnnotation();
    if (!result || !result.cfi || !rendition || !rendition.annotations) return;
    var dark = settings.theme === "dark";
    try {
      rendition.annotations.highlight(result.cfi, { source: "search" }, null, "epub-search-hit", {
        "fill": dark ? "#1f5f9e" : "#ffd54f",
        "fill-opacity": dark ? "0.55" : "0.45"
      });
      searchState.annotationCfi = result.cfi;
    } catch (e) {
      searchState.annotationCfi = null;
    }
  }

  function refreshSearchAnnotation() {
    if (typeof searchState === "undefined" || !searchState) return;
    if (!rendition || searchState.active < 0 || !searchState.results.length) return;
    applySearchAnnotation(searchState.results[searchState.active]);
  }

  // ---- 朗读 ----
  ttsBtn.addEventListener("click", function () {
    var href = currentHref;
    if (!href) return;
    setStatus("朗读准备中…", 0);
    window.__ttsAcked = false;
    var finished = false;
    var timer = setTimeout(function () {
      if (finished) return;
      finished = true;
      setStatus("朗读准备超时：无法读取本章内容", 3500);
    }, 4000);
    resolveChapterText(href).then(function (html) {
      if (finished) return;
      var text = htmlToText(html);
      if (!text) {
        finished = true;
        clearTimeout(timer);
        setStatus("本章无可朗读内容", 3000);
        return;
      }
      finished = true;
      clearTimeout(timer);
      text = text.substring(0, 6000);
      var send = window.chrome && window.chrome.webview && window.chrome.webview.postMessage;
      if (!send) {
        try {
          window.__edgTtsMarker = "tts:" + text;
          setStatus("已交给朗读：本章前 6000 字", 3000);
        } catch (e2) {
          setStatus("朗读不可用：当前引擎不支持", 3500);
        }
        return;
      }
      try {
        window.chrome.webview.postMessage("tts:" + text);
        setStatus("已交给朗读：本章前 6000 字", 3000);
      } catch (e3) {
        setStatus("朗读不可用：当前引擎不支持", 3500);
        return;
      }
      setTimeout(function () {
        if (!window.__ttsAcked) setStatus("朗读未响应：请检查系统语音设置", 3500);
      }, 1500);
    }, function () {
      if (finished) return;
      finished = true;
      clearTimeout(timer);
      setStatus("读取本章内容失败", 3000);
    });
  });

  // ---- 面板 ----
  var activePanel = null;
  var activeTrigger = null;
  var panels = [
    { el: tocPanel, trigger: tocBtn },
    { el: searchPanel, trigger: searchBtn },
    { el: bookmarksPanel, trigger: bookmarkBtn },
    { el: settingsPanel, trigger: settingsBtn }
  ];

  function closePanels(restoreFocus) {
    for (var i = 0; i < panels.length; i++) {
      panels[i].el.classList.add("hidden");
      panels[i].el.setAttribute("aria-hidden", "true");
    }
    if (restoreFocus) {
      var target = isImmersive() ? immersiveExit : activeTrigger;
      if (target) {
        try { target.focus(); } catch (e) { }
      }
    }
    activePanel = null;
    activeTrigger = null;
    scheduleRenditionResize();
  }

  function openPanel(panel, trigger) {
    closePanels(false);
    panel.classList.remove("hidden");
    panel.setAttribute("aria-hidden", "false");
    activePanel = panel;
    activeTrigger = trigger || null;
    if (panel === searchPanel) {
      try {
        searchInput.focus();
        searchInput.select();
      } catch (e) { }
    } else if (panel === tocPanel) {
      updateTocActive(currentHref, true);
      var active = tocPanel.querySelector(".toc-item.active") || tocPanel.querySelector(".toc-item");
      if (active) {
        try { active.focus(); } catch (e2) { }
      } else {
        var tocClose = tocPanel.querySelector(".panel-close");
        if (tocClose) { try { tocClose.focus(); } catch (e5) { } }
      }
    } else if (panel === bookmarksPanel) {
      renderBookmarks();
      var addBtn = document.getElementById("addBookmarkBtn");
      if (addBtn) { try { addBtn.focus(); } catch (e3) { } }
    } else if (panel === settingsPanel) {
      var fontMinus = document.getElementById("fontMinus");
      if (fontMinus) { try { fontMinus.focus(); } catch (e4) { } }
    }
    scheduleRenditionResize();
  }

  function togglePanel(panel, trigger) {
    if (!panel.classList.contains("hidden")) closePanels(true);
    else openPanel(panel, trigger);
  }

  var closeButtons = document.querySelectorAll(".panel-close");
  for (var ci = 0; ci < closeButtons.length; ci++) {
    closeButtons[ci].addEventListener("click", function () {
      closePanels(true);
    });
  }

  // ---- 翻页 / 沉浸 ----
  function goToHref(href) {
    if (!href || !rendition) return;
    rendition.display(href).catch(function () { setStatus("无法打开该章节", 3000); });
  }

  function isImmersive() {
    return document.body.classList.contains("immersive");
  }

  function toggleImmersive(force) {
    var on = typeof force === "boolean" ? force : !isImmersive();
    if (on) closePanels(false);
    if (on) document.body.classList.add("immersive");
    else document.body.classList.remove("immersive");
    immersiveBtn.classList.toggle("active", on);
    immersiveBtn.setAttribute("aria-pressed", on ? "true" : "false");
    immersiveBtn.title = on ? "退出沉浸阅读 (Esc)" : "沉浸阅读（隐藏阅读栏）";
    immersiveBtn.setAttribute("aria-label", on ? "退出沉浸阅读" : "沉浸阅读");
    scheduleRenditionResize();
    try {
      if (on) immersiveExit.focus();
      else immersiveBtn.focus();
    } catch (e) { }
  }

  // ---- 渲染 / 版式 ----
  function currentSpread() {
    if (settings.spread === "single") return "none";
    if (settings.spread === "double") return "both";
    return window.innerWidth >= 1100 ? "both" : "none";
  }

  var renditionResizeTimer = null;

  // 侧栏/沉浸模式会改变阅读区尺寸，需要让 epub.js 重新分页并保持当前位置。
  function scheduleRenditionResize() {
    if (renditionResizeTimer) clearTimeout(renditionResizeTimer);
    renditionResizeTimer = setTimeout(function () {
      renditionResizeTimer = null;
      if (!rendition) return;
      // 尺寸变化会清空所有 view，旧的拼接状态和待执行翻页必须一并作废。
      resetFlowTurnState();
      try { rendition.resize("100%", "100%"); } catch (e) { }
    }, 80);
  }

  function createRendition() {
    var spread = currentSpread();
    lastSpread = spread;
    if (spread === "both") document.body.classList.add("reader-both");
    else document.body.classList.remove("reader-both");
    rendition = book.renderTo("viewer", {
      width: "100%",
      height: "100%",
      flow: "paginated",
      spread: spread
    });
    flowAppliedLayoutSig = null;
    installFlowDisplayGuard(rendition);
    if (rendition.hooks && rendition.hooks.content && typeof rendition.hooks.content.register === "function") {
      rendition.hooks.content.register(injectContentTheme);
    }
    rendition.on("relocated", onRelocated);
    rendition.on("rendered", function () {
      bindContentKeys();
      scheduleFlowPrefetch();
    });
  }

  function rebuildRendition() {
    if (!book) return;
    if (renditionResizeTimer) {
      clearTimeout(renditionResizeTimer);
      renditionResizeTimer = null;
    }
    var cfi = currentCfi || (savedProgress && savedProgress.cfi) || null;
    clearSearchAnnotation();
    if (rendition) {
      try { rendition.destroy(); } catch (e) { }
      rendition = null;
    }
    setStatus("正在切换版式…", 0);
    try {
      createRendition();
    } catch (e2) {
      setStatus("切换版式失败", 3000);
      return;
    }
    var promise = cfi ? rendition.display(cfi) : rendition.display();
    promise.then(function () {
      applySettings();
      updateBookmarkBtn();
      updateDots(currentHref);
      updateTocActive(currentHref, false);
      resumeStatus();
    }).catch(function () {
      try { rendition.display(); } catch (e3) { }
      applySettings();
      resumeStatus();
    });
  }

  function onRelocated(location) {
    if (!location || !location.start) return;
    currentCfi = location.start.cfi;
    currentHref = location.start.href;
    updateDots(currentHref);
    updateTocActive(currentHref, false);
    updateBookmarkBtn();
    if (locationsReady) syncProgressFromCfi();
    else updateProgress(estimatePercentForHref(currentHref));
    updateStatusChapter();
    saveProgress();
    bindContentKeys();
    scheduleFlowPrefetch();
  }

  // 键盘事件在 iframe 内不会冒泡到父页面，需要逐个 content 绑定
  function bindContentKeys() {
    if (!rendition || typeof rendition.getContents !== "function") return;
    var contents;
    try { contents = rendition.getContents(); } catch (e) { return; }
    if (!contents) return;
    for (var i = 0; i < contents.length; i++) {
      var doc = contents[i].document;
      if (!doc || doc.__epubKeysBound) continue;
      doc.__epubKeysBound = true;
      doc.addEventListener("keydown", function (e) { handleShortcut(e, true); });
    }
  }

  // ---- 跨章节双页拼页 ----
  // epub.js 的 spread 只在单个 section 内生效；章节末尾由 forceEvenPages
  // 补出的空白页会重置拼页。这里把相邻 section 的 view 追加到同一个滚动
  // 容器，并用一页的负 margin 消掉空白，让“上一章末页 + 下一章首页”连续。
  var FLOW_MAX_VIEWS = 6;

  function canStitchFlow() {
    if (!rendition || !rendition.manager || !settings) return false;
    var m = rendition.manager;
    if (!document.body.classList.contains("reader-both")) return false;
    if (!m.layout || m.layout.name !== "reflowable") return false;
    if (!m.settings || m.settings.axis !== "horizontal") return false;
    if (m.settings.direction === "rtl") return false;
    if (!m.views || !m.views.length) return false;
    if (!(m.layout.pageWidth > 0) || !(m.layout.delta > 0)) return false;
    return m.layout.divisor > 1;
  }

  // EdgeHTML 下 flex 子项的 offsetLeft 不一定会像 Chromium 那样及时更新，
  // 用相对滚动容器的 rect 计算内容坐标，两个引擎得到的值一致。
  function flowViewLeft(view) {
    var m = rendition && rendition.manager;
    if (!m || !m.container || !view || !view.element) return 0;
    var cr = m.container.getBoundingClientRect();
    var vr = view.element.getBoundingClientRect();
    return vr.left - cr.left - (m.container.clientLeft || 0) + m.container.scrollLeft;
  }

  // 等两帧，让 EdgeHTML 先完成 flex 重排再读取几何；rAF 不触发时用定时器兜底。
  function flowLayoutTick(timeoutMs) {
    return new Promise(function (resolve) {
      var done = false;
      var timer = null;
      function finish() {
        if (done) return;
        done = true;
        if (timer) clearTimeout(timer);
        resolve();
      }
      timer = setTimeout(finish, timeoutMs || 120);
      try {
        if (window.requestAnimationFrame) {
          window.requestAnimationFrame(function () {
            window.requestAnimationFrame(finish);
          });
        }
      } catch (e) { }
    });
  }

  // EdgeHTML 对整段正文取 Range 时，forceEvenPages 补出的空白列也会被算进
  // textWidth，导致单页章节被误判成两页，下一章被推到屏幕外。单个文本节点
  // 的 Range 只落在实际排版的列中，用它定位最后一个有内容的页更可靠。
  function flowContentPages(view) {
    var m = rendition && rendition.manager;
    if (!m || !m.layout || !view || !view.contents) return 0;
    var pw = m.layout.pageWidth;
    if (!(pw > 0)) return 0;
    var doc;
    try { doc = view.contents.document; } catch (e) { return 0; }
    if (!doc || !doc.body) return 0;
    var maxLeft = -1;

    function consider(node) {
      var range = null;
      try {
        range = doc.createRange();
        range.selectNodeContents(node);
        var rects = range.getClientRects ? range.getClientRects() : null;
        if (rects && rects.length) {
          for (var i = 0; i < rects.length; i++) {
            var rect = rects[i];
            if (rect && rect.width > 0.5 && rect.left > maxLeft) maxLeft = rect.left;
          }
        } else {
          var box = range.getBoundingClientRect();
          if (box && box.width > 0.5 && box.left > maxLeft) maxLeft = box.left;
        }
      } catch (e) { }
      try { if (range && range.detach) range.detach(); } catch (e2) { }
    }

    function considerElement(el) {
      try {
        var rects = el.getClientRects ? el.getClientRects() : null;
        if (rects && rects.length) {
          for (var i = 0; i < rects.length; i++) {
            var rect = rects[i];
            if (rect && rect.width > 0.5 && rect.left > maxLeft) maxLeft = rect.left;
          }
        } else {
          var box = el.getBoundingClientRect();
          if (box && box.width > 0.5 && box.left > maxLeft) maxLeft = box.left;
        }
      } catch (e) { }
    }

    try {
      var walker = doc.createTreeWalker(doc.body, 4, null, false);
      var lastText = null;
      var node;
      while ((node = walker.nextNode())) {
        if (node.nodeValue && /\S/.test(node.nodeValue)) lastText = node;
      }
      if (lastText) consider(lastText);
      var media = doc.querySelectorAll("img,svg,video,canvas,object,embed");
      for (var j = 0; j < media.length; j++) considerElement(media[j]);
    } catch (e3) { }

    if (!(maxLeft >= 0)) return 0;
    return Math.max(1, Math.floor(maxLeft / pw) + 1);
  }

  function flowPageGeometry(view) {
    var m = rendition && rendition.manager;
    if (!m || !m.layout || !view || !view.contents) return null;
    var pw = m.layout.pageWidth;
    if (!(pw > 0)) return null;
    var contentPages = flowContentPages(view);
    if (contentPages > 0) {
      return { pw: pw, pages: contentPages, lastX: flowViewLeft(view) + (contentPages - 1) * pw };
    }
    var tw = 0;
    try { tw = view.contents.textWidth(); } catch (e) { }
    // 排版尚未完成时不要用 1 页兜底，否则会把多页章节裁成一页。
    if (!(tw > 0)) return null;
    var pages = Math.max(1, Math.ceil(tw / pw - 1e-6));
    return { pw: pw, pages: pages, lastX: flowViewLeft(view) + (pages - 1) * pw };
  }

  // 书的最后一节若从右页开始且正文是偶数页，最后一页会落在左半页；
  // 补一页空白，避免 epub.js 因为“右侧不足一整屏”而回退不到最后一页。
  // 新追加的 view 在 iframe 完成排版前宽度仍是单页宽，必须等 resized
  // 事件后再判断，否则会把补白算成三页。
  function padFlowEnd(view) {
    if (!view || !view.element || !view.section) return true;
    if (view.section.next()) return true;
    if (view.__flowEndPadded) return true;
    var g = flowPageGeometry(view);
    if (!g) return false;
    var width = view.width();
    if (width + 1 < g.pages * g.pw) return false;
    var trailing = width - g.pages * g.pw;
    if (trailing >= g.pw - 0.5) {
      view.__flowEndPadded = true;
      return true;
    }
    var startParity = Math.round(flowViewLeft(view) / g.pw);
    var lastSide = (startParity + g.pages - 1) % 2;
    if (lastSide !== 0) {
      view.__flowEndPadded = true;
      return true;
    }
    view.element.style.boxSizing = "content-box";
    view.element.style.paddingRight = (g.pw - trailing) + "px";
    view.__flowEndPadded = true;
    return true;
  }

  function ensureFlowEndPadding(view) {
    if (!view || !view.element) return;
    if (padFlowEnd(view)) return;
    if (view.__flowPadHooked) return;
    view.__flowPadHooked = true;
    try {
      view.on("resized", function () {
        if (view.displayed) padFlowEnd(view);
      });
    } catch (e) { }
  }

  function setFlowViewWidth(view, width) {
    if (!view || !view.element) return;
    view.element.style.width = width + "px";
    // 不能改 View 内部的 _width：contents 触发 expand() 时会把宽度重新
    // 补齐到偶数页，反而把裁掉的空白页加回来。这里只裁 DOM 宽度。
  }

  // 把新追加的 view 拉到上一章正文末尾，消掉 forceEvenPages 留下的空白页。
  // 几何尚未就绪时返回 false，由调用方在 resized 事件里再试。
  function alignFlowView(last, view, gen) {
    if (!last || !view || gen !== flowStitchGen) return false;
    var m = rendition && rendition.manager;
    if (!m || !m.views) return false;
    var li = m.views.indexOf(last);
    var vi = m.views.indexOf(view);
    // 视图已被裁掉或不再相邻时无需再对齐，避免用失效的 rect 破坏布局。
    if (li < 0 || vi < 0) return true;
    if (vi !== li + 1) return true;
    if (!last.displayed || !view.displayed) return false;
    var gl = flowPageGeometry(last);
    if (!gl) return false;
    var desired = flowViewLeft(last) + gl.pages * gl.pw;
    var actual = flowViewLeft(view);
    var delta = actual - desired;
    if (Math.abs(delta) > 0.5) view.element.style.marginLeft = (-delta) + "px";
    else view.element.style.marginLeft = "";
    return true;
  }

  function retryAlignFlowView(last, view, gen, tries) {
    if (gen !== flowStitchGen || !rendition || !view) return;
    var left = tries == null ? 6 : tries;
    if (left <= 0) return;
    setTimeout(function () {
      if (gen !== flowStitchGen) return;
      if (alignFlowView(last, view, gen)) return;
      retryAlignFlowView(last, view, gen, left - 1);
    }, 250);
  }

  function appendFlowView(last, nextSection) {
    var m = rendition && rendition.manager;
    if (!m || !last || !nextSection) return Promise.resolve(null);
    var gen = flowStitchGen;
    var g = flowPageGeometry(last);
    if (!g) return Promise.resolve(null);
    // 先把上一章章末由 forceEvenPages 补出的空白页裁掉，再追加下一章。
    // 这样新 view 在 EdgeHTML 下也会直接落在正文末尾，不依赖负 margin 补偿。
    if (last.width() > g.pages * g.pw + 0.5) {
      setFlowViewWidth(last, g.pages * g.pw);
      last.element.style.overflow = "hidden";
    }
    return flowLayoutTick(120).then(function () {
      if (gen !== flowStitchGen) return null;
      var g2 = flowPageGeometry(last);
      if (!g2) return null;
      return m.add(nextSection).then(function (view) {
        if (gen !== flowStitchGen || !rendition || rendition.manager !== m) return null;
        if (!view || !view.displayed || m.views.indexOf(view) < 0) return null;
        // epub.js 的 add 只渲染不显示；不调用 show 时新 view 的 iframe 一直是
        // visibility:hidden，滚动过去只会看到空白页。
        try { view.show(); } catch (e) { }
        return waitFlowViewWidth(view, gen).then(function () {
          return flowLayoutTick(160);
        }).then(function () {
          if (gen !== flowStitchGen) return null;
          if (!alignFlowView(last, view, gen)) {
            // EdgeHTML 下 iframe 可能还没排版完，等 resized 后再对齐。
            try {
              view.on("resized", function () {
                if (alignFlowView(last, view, gen)) return;
              });
            } catch (e) { }
            retryAlignFlowView(last, view, gen);
          }
          ensureFlowEndPadding(view);
          pruneFlowViews();
          return view;
        });
      }, function () { return null; });
    });
  }

  function waitFlowViewWidth(view, gen) {
    return new Promise(function (resolve) {
      var done = false;
      var timer = null;
      function finish() {
        if (done) return;
        done = true;
        if (timer) clearTimeout(timer);
        try { view.off("resized", check); } catch (e) { }
        resolve(view);
      }
      function check() {
        if (gen !== flowStitchGen) { finish(); return; }
        var g = flowPageGeometry(view);
        // EdgeHTML 的 textWidth 在 iframe 排版完成前可能为 0，继续等 resized，
        // 不要提前结束，否则后续对齐全都会因为拿不到几何而失败。
        if (!g) return;
        if (view.width() + 1 >= g.pages * g.pw) finish();
      }
      timer = setTimeout(finish, 1600);
      try { view.on("resized", check); } catch (e) { }
      check();
    });
  }

  // 从当前最左侧的 view 往前补章节，直到左侧内容至少补进 minInsert 像素。
  // 补进来的 section 末尾可能带 forceEvenPages 的空白页，要裁掉，否则会和
  // 下一节重叠。
  function prependFlowChain(first, section, gen, minInsert) {
    var m = rendition && rendition.manager;
    if (!m || !first || !section) return Promise.resolve(false);
    return m.prepend(section).then(function (view) {
      if (gen !== flowStitchGen || !view) return false;
      // 同 append：先显示，确保 EdgeHTML 会为 iframe 排版，再测量宽度。
      try { view.show(); } catch (e) { }
      return waitFlowViewWidth(view, gen).then(function () {
        if (gen !== flowStitchGen) return false;
        var g = flowPageGeometry(view);
        if (g) {
          var textW = g.pages * g.pw;
          if (view.width() > textW + 0.5) {
            setFlowViewWidth(view, textW);
            view.element.style.overflow = "hidden";
          }
        }
        try { m.views.show(); } catch (e) { }
        return flowLayoutTick(120).then(function () {
          if (gen !== flowStitchGen) return false;
          if (flowViewLeft(first) + 0.5 < minInsert) {
            var prev = view.section.prev();
            if (prev) return prependFlowChain(first, prev, gen, minInsert);
          }
          return true;
        });
      });
    }, function () { return false; });
  }

  function trimFlowForward() {
    var m = rendition && rendition.manager;
    if (!m || !m.views || !m.layout) return;
    var scroll = m.container.scrollLeft;
    var delta = m.layout.delta;
    while (m.views.length > 1) {
      var last = m.views.last();
      if (!last) return;
      if (flowViewLeft(last) < scroll + delta - 1) return;
      try { m.views.remove(last); } catch (e) { return; }
    }
  }

  function pruneFlowViews() {
    var m = rendition && rendition.manager;
    if (!m || !m.views) return;
    while (m.views.length > FLOW_MAX_VIEWS) {
      var first = m.views.first();
      var second = m.views.get(1);
      if (!first || !second) return;
      var scroll = m.container.scrollLeft;
      var firstLeft = flowViewLeft(first);
      if (firstLeft + first.width() > scroll + 1) return;
      var before = flowViewLeft(second);
      try { m.views.remove(first); } catch (e) { return; }
      var nowFirst = m.views.first();
      if (!nowFirst) return;
      var delta = before - flowViewLeft(nowFirst);
      if (delta > 0) {
        var target = Math.max(0, scroll - delta);
        try { m.scrollTo(target, 0, true); } catch (e2) { m.container.scrollLeft = target; }
        if (flowPrefetchSuspended) flowPrefetchScroll = Math.max(0, flowPrefetchScroll - delta);
      }
    }
  }

  function maybePrefetchFlow() {
    if (!canStitchFlow() || flowPrefetchBusy || flowTurnBusy) return;
    if (flowRelayoutTimer) return;
    var m = rendition.manager;
    var last = m.views.last();
    if (!last || !last.displayed) return;
    ensureFlowEndPadding(last);
    var g = flowPageGeometry(last);
    if (!g) {
      // EdgeHTML 刚完成首次排版时 textWidth 可能还是 0，稍后再试几次；
      // rendered 事件还会再次触发，慢设备上也能补上预取。
      if (flowPrefetchRetries < 10) {
        flowPrefetchRetries++;
        setTimeout(maybePrefetchFlow, 250);
      }
      return;
    }
    flowPrefetchRetries = 0;
    var scroll = m.container.scrollLeft;
    if (flowPrefetchSuspended) {
      if (Math.abs(scroll - flowPrefetchScroll) < 2) return;
      flowPrefetchSuspended = false;
    }
    if (g.lastX < scroll - 2 || g.lastX > scroll + m.layout.delta + 2) return;
    var next = last.section.next();
    if (!next) return;
    flowPrefetchBusy = true;
    appendFlowView(last, next).then(function (view) {
      if (view) {
        flowPrefetchSuspended = true;
        flowPrefetchScroll = m.container.scrollLeft;
      }
    }).catch(function () { }).then(function () {
      flowPrefetchBusy = false;
      takePendingFlowTurn();
    });
  }

  function scheduleFlowPrefetch() {
    if (!canStitchFlow()) return;
    setTimeout(maybePrefetchFlow, 60);
  }

  function takePendingFlowTurn() {
    if (!flowTurnPending) return;
    flowTurnPending = false;
    var dir = flowPendingDir;
    var gen = flowStitchGen;
    setTimeout(function () {
      if (gen !== flowStitchGen) return;
      if (dir === "prev") flowPrev();
      else flowNext();
    }, 0);
  }

  function flowNext() {
    if (!rendition) return;
    if (flowPrefetchBusy || flowTurnBusy) {
      flowTurnPending = true;
      flowPendingDir = "next";
      return;
    }
    if (!canStitchFlow()) { rendition.next(); return; }
    flowTurnBusy = true;
    var gen = flowStitchGen;
    var m = rendition.manager;
    var work;
    try {
      var last = m.views.last();
      work = Promise.resolve("advance");
      if (last && last.displayed) {
        var g = flowPageGeometry(last);
        if (g) {
          var scroll = m.container.scrollLeft;
          var delta = m.layout.delta;
          var leftOfCurrent = Math.abs(g.lastX - scroll) <= 2;
          if (g.lastX >= scroll - 2 && g.lastX <= scroll + delta + 2) {
            var next = last.section.next();
            if (next) {
              work = appendFlowView(last, next).then(function (view) {
                return (view && leftOfCurrent) ? "boundary" : "advance";
              });
            }
          }
        }
      }
    } catch (e) {
      // 拼接过程中任何同步异常都退回 epub.js 原生翻页，不能让按钮卡死。
      flowTurnBusy = false;
      try { rendition.next(); } catch (e2) { }
      return;
    }
    work.then(function (action) {
      if (gen !== flowStitchGen) return null;
      if (action === "boundary") {
        flowPrefetchSuspended = true;
        flowPrefetchScroll = m.container.scrollLeft;
        return null;
      }
      return rendition && rendition.next();
    }).catch(function () { }).then(function () {
      if (gen !== flowStitchGen) return;
      flowTurnBusy = false;
      if (!flowPrefetchSuspended) {
        scheduleFlowPrefetch();
      }
      takePendingFlowTurn();
    });
  }

  function flowPrev() {
    if (!rendition) return;
    if (flowPrefetchBusy || flowTurnBusy) {
      flowTurnPending = true;
      flowPendingDir = "prev";
      return;
    }
    if (!canStitchFlow()) { rendition.prev(); return; }
    flowTurnBusy = true;
    var gen = flowStitchGen;
    var m = rendition.manager;
    var scroll, delta, work;
    try {
      scroll = m.container.scrollLeft;
      delta = m.layout.delta;
      if (scroll >= delta - 0.5) {
        m.scrollTo(scroll - delta, 0, true);
        work = Promise.resolve(true);
      } else {
        var first = m.views.first();
        var prev = first && first.section.prev();
        if (!prev) {
          if (scroll > 0.5) {
            m.scrollTo(0, 0, true);
            work = Promise.resolve(true);
          } else {
            work = Promise.resolve(false);
          }
        } else {
          var minInsert = delta - scroll;
          work = prependFlowChain(first, prev, gen, minInsert).then(function (ok) {
            if (gen !== flowStitchGen || !ok) return false;
            var target = Math.max(0, scroll + flowViewLeft(first) - delta);
            m.scrollTo(target, 0, true);
            try { m.views.show(); } catch (e) { }
            trimFlowForward();
            return true;
          });
        }
      }
    } catch (e) {
      flowTurnBusy = false;
      try { rendition.prev(); } catch (e2) { }
      return;
    }
    work.then(function (moved) {
      if (gen !== flowStitchGen || !moved) return;
      try {
        if (rendition && typeof rendition.reportLocation === "function") {
          rendition.reportLocation();
        }
      } catch (e) { }
      scheduleFlowPrefetch();
    }).catch(function () { }).then(function () {
      if (gen !== flowStitchGen) return;
      flowTurnBusy = false;
      takePendingFlowTurn();
    });
  }

  function resetFlowTurnState() {
    flowStitchGen++;
    flowTurnBusy = false;
    flowTurnPending = false;
    flowPendingDir = "next";
    flowPrefetchBusy = false;
    flowPrefetchSuspended = false;
    flowPrefetchScroll = -1;
    flowPrefetchRetries = 0;
  }

  // 供 Chromium 回归脚本和 EdgeHTML 现场排查使用；Ctrl+Shift+D 会把结果
  // 临时显示在状态栏，不依赖开发者工具。
  window.__erFlowDebug = function () {
    var m = rendition && rendition.manager;
    if (!m) return "no-rendition";
    var v = m.views && m.views.last();
    var out = {
      body: document.body.className,
      can: canStitchFlow(),
      divisor: m.layout ? m.layout.divisor : 0,
      pw: m.layout ? Math.round(m.layout.pageWidth) : 0,
      delta: m.layout ? Math.round(m.layout.delta) : 0,
      views: m.views ? m.views.length : 0,
      scroll: m.container ? Math.round(m.container.scrollLeft) : 0,
      sw: m.container ? m.container.scrollWidth : 0,
      busy: (flowTurnBusy ? 1 : 0) + (flowPrefetchBusy ? 2 : 0) + (flowTurnPending ? 4 : 0),
      retries: flowPrefetchRetries
    };
    if (v) {
      out.w = Math.round(v.width());
      out.cp = flowContentPages(v);
      try { out.tw = Math.round(v.contents.textWidth()); } catch (e) { out.tw = -1; }
      var g = flowPageGeometry(v);
      out.pages = g ? g.pages : 0;
      out.lastX = g ? Math.round(g.lastX) : -1;
    }
    return JSON.stringify(out);
  };

  function resetFlowStitching() {
    resetFlowTurnState();
    if (flowRelayoutTimer) {
      clearTimeout(flowRelayoutTimer);
      flowRelayoutTimer = null;
    }
    if (rendition && rendition.manager && rendition.manager.views) {
      try { rendition.manager.clear(); } catch (e) { }
    }
  }

  // 目录/搜索/书签/进度跳转都应回到“单节重新铺页”，否则会落在被负
  // margin 拉动的拼接 view 上。这里统一包住 rendition.display。
  function installFlowDisplayGuard(r) {
    if (!r || r.__flowDisplayGuarded) return;
    r.__flowDisplayGuarded = true;
    var originalDisplay = r.display;
    r.display = function (target) {
      resetFlowStitching();
      return originalDisplay.call(r, target);
    };
  }

  function flowLayoutSignature() {
    return [settings.fontSize, settings.font, settings.lineHeight, settings.textSpacing].join("|");
  }

  function scheduleFlowRelayout() {
    if (!rendition || !canStitchFlow()) return;
    if (flowRelayoutTimer) clearTimeout(flowRelayoutTimer);
    flowRelayoutTimer = setTimeout(function () {
      flowRelayoutTimer = null;
      if (!rendition) return;
      try {
        if (currentCfi) rendition.display(currentCfi);
        else rendition.display();
      } catch (e) { }
    }, 180);
  }

  function spineLength(spine) {
    var n = typeof spine.length === "number" ? spine.length : 0;
    if (n) return n;
    var i = 0;
    try {
      while (spine.get(i)) {
        i++;
        if (i > 10000) break;
      }
    } catch (e) { }
    return i;
  }

  function fillSpine(spine) {
    fullSpine = [];
    spineSections = [];
    fullHrefIndex = {};
    var n = spineLength(spine);
    for (var i = 0; i < n; i++) {
      var section = spine.get(i);
      if (!section || !section.href) continue;
      fullSpine.push(section.href);
      spineSections.push(section);
      var idx = fullSpine.length - 1;
      fullHrefIndex[stripHash(section.href)] = idx;
      fullHrefIndex[safeDecode(stripHash(section.href))] = idx;
    }
  }

  function loadStructure() {
    book.loaded.spine.then(function (spine) {
      fillSpine(spine);
      book.loaded.navigation.then(function (nav) {
        tocItems = nav.toc || [];
        renderToc();
        buildDots();
        updateStatusChapter();
      }).catch(function () {
        tocItems = [];
        renderToc();
        buildDots();
        updateStatusChapter();
      });
    }).catch(function () {
      book.loaded.navigation.then(function (nav) {
        tocItems = nav.toc || [];
        renderToc();
        buildDots();
        updateStatusChapter();
      }).catch(function () { });
    });
  }

  function initBook(data) {
    try {
      book = ePub(data);
    } catch (e) {
      setStatus("打开失败：" + (e && e.message ? e.message : e), 0);
      return;
    }

    book.loaded.metadata.then(function (meta) {
      var title = (meta && meta.title) || "EPUB 阅读器";
      bookTitleEl.textContent = title;
      bookTitleEl.title = title + (meta && meta.creator ? " · " + meta.creator : "");
      document.title = title + " - EPUB 阅读器";
    }).catch(function () { });

    try {
      createRendition();
    } catch (e2) {
      setStatus("打开失败：" + (e2 && e2.message ? e2.message : e2), 0);
      return;
    }

    loadStructure();

    var start = savedProgress && savedProgress.cfi;
    var promise;
    if (start) {
      promise = rendition.display(start).catch(function () {
        return rendition.display();
      });
    } else {
      promise = rendition.display();
    }

    promise.then(function () {
      applySettings();
      renderBookmarks();
      updateSettingsUi();
      bindContentKeys();
      buildLocations();
      if (!currentHref) updateStatusChapter();
    }).catch(function (err) {
      setStatus("打开失败：" + (err && err.message ? err.message : err), 0);
    });
  }

  // ---- 快捷键 ----
  function isEditableTarget(target) {
    if (!target) return false;
    var tag = target.tagName ? target.tagName.toUpperCase() : "";
    if (tag === "INPUT" || tag === "TEXTAREA" || tag === "SELECT") return true;
    return !!target.isContentEditable;
  }

  function handleShortcut(e, fromContent) {
    if (!e) return;
    var key = e.key;
    if (isEditableTarget(e.target)) {
      if (key === "Escape") {
        e.preventDefault();
        closePanels(true);
      }
      return;
    }
    if (!fromContent && activePanel && activePanel.contains && activePanel.contains(e.target)) {
      if (key === "Escape") {
        e.preventDefault();
        closePanels(true);
      }
      return;
    }

    if ((e.ctrlKey || e.metaKey) && (key === "f" || key === "F")) {
      e.preventDefault();
      if (searchPanel.classList.contains("hidden")) openPanel(searchPanel, searchBtn);
      else {
        try { searchInput.focus(); searchInput.select(); } catch (err) { }
      }
      return;
    }
    if ((e.ctrlKey || e.metaKey) && key === "0") {
      e.preventDefault();
      settings.fontSize = 100;
      saveSettings();
      applySettings();
      setStatus("字号已恢复 100%", 1500);
      return;
    }
    if (key === "Escape") {
      if (activePanel) {
        e.preventDefault();
        closePanels(true);
      } else if (isImmersive()) {
        e.preventDefault();
        toggleImmersive(false);
      }
      return;
    }
    if ((e.ctrlKey || e.metaKey) && e.shiftKey && (key === "d" || key === "D")) {
      e.preventDefault();
      try {
        var rawFlowDebug = window.__erFlowDebug();
        try {
          var flowInfo = JSON.parse(rawFlowDebug);
          setStatus("拼页 can=" + (flowInfo.can ? 1 : 0) +
            " v=" + flowInfo.views + " cp=" + flowInfo.cp +
            " tw=" + flowInfo.tw + " pg=" + (flowInfo.pages || 0) +
            " sc=" + flowInfo.scroll + " busy=" + flowInfo.busy +
            " r=" + flowInfo.retries, 15000);
        } catch (parseErr) {
          setStatus(rawFlowDebug, 15000);
        }
      } catch (err) { }
      return;
    }
    if (e.ctrlKey || e.altKey || e.metaKey) return;
    if (!rendition) return;

    if (key === "ArrowLeft" || key === "PageUp") {
      e.preventDefault();
      flowPrev();
      return;
    }
    if (key === "ArrowRight" || key === "PageDown") {
      e.preventDefault();
      flowNext();
      return;
    }
    if (key === "Home") {
      e.preventDefault();
      if (fullSpine.length) goToHref(fullSpine[0]);
      else rendition.display();
      return;
    }
    if (key === "End") {
      e.preventDefault();
      if (fullSpine.length) goToHref(fullSpine[fullSpine.length - 1]);
      return;
    }
    if (key === "+" || key === "=" || key === "Add") {
      e.preventDefault();
      adjustFontSize(10);
      return;
    }
    if (key === "-" || key === "Subtract") {
      e.preventDefault();
      adjustFontSize(-10);
      return;
    }
  }

  function adjustFontSize(delta) {
    settings.fontSize = Math.max(70, Math.min(200, settings.fontSize + delta));
    saveSettings();
    applySettings();
    setStatus("字号 " + settings.fontSize + "%", 1500);
  }

  // ---- UI 事件 ----
  tocBtn.addEventListener("click", function () { togglePanel(tocPanel, tocBtn); });
  searchBtn.addEventListener("click", function () { togglePanel(searchPanel, searchBtn); });
  bookmarkBtn.addEventListener("click", function () { togglePanel(bookmarksPanel, bookmarkBtn); });
  settingsBtn.addEventListener("click", function () { togglePanel(settingsPanel, settingsBtn); });
  immersiveBtn.addEventListener("click", function () { toggleImmersive(); });
  immersiveExit.addEventListener("click", function () { toggleImmersive(false); });
  prevBtn.addEventListener("click", function () { if (rendition) flowPrev(); });
  nextBtn.addEventListener("click", function () { if (rendition) flowNext(); });
  document.getElementById("addBookmarkBtn").addEventListener("click", addCurrentBookmark);

  stage.addEventListener("click", function (e) {
    if (e.target !== stage || !rendition) return;
    var rect = stage.getBoundingClientRect();
    if (e.clientX - rect.left < rect.width / 2) flowPrev();
    else flowNext();
  });

  // 字号
  document.getElementById("fontMinus").addEventListener("click", function () { adjustFontSize(-10); });
  document.getElementById("fontPlus").addEventListener("click", function () { adjustFontSize(10); });

  // 设置分组
  function bindGroup(id, attr, apply) {
    var root = document.getElementById(id);
    if (!root) return;
    var buttons = root.querySelectorAll("button");
    for (var i = 0; i < buttons.length; i++) {
      (function (btn) {
        btn.addEventListener("click", function () {
          apply(btn.getAttribute("data-" + attr));
          saveSettings();
          applySettings();
        });
      })(buttons[i]);
    }
  }

  var fontSelect = document.getElementById("fontSelect");
  if (fontSelect) {
    fontSelect.addEventListener("change", function () {
      settings.font = fontSelect.value;
      saveSettings();
      applySettings();
    });
  }
  bindGroup("lhOpts", "lh", function (v) { settings.lineHeight = v; });
  bindGroup("themeOpts", "theme", function (v) { settings.theme = v; });
  bindGroup("spreadOpts", "spread", function (v) {
    settings.spread = v;
    saveSettings();
    updateSettingsUi();
    rebuildRendition();
  });

  document.getElementById("spacingToggle").addEventListener("click", function () {
    settings.textSpacing = !settings.textSpacing;
    saveSettings();
    applySettings();
  });

  document.getElementById("resetSettingsBtn").addEventListener("click", function () {
    settings.fontSize = 100;
    settings.font = "book";
    settings.lineHeight = "1.6";
    settings.theme = "light";
    settings.textSpacing = false;
    var spreadChanged = settings.spread !== "auto";
    settings.spread = "auto";
    saveSettings();
    applySettings();
    if (spreadChanged) rebuildRendition();
    setStatus("已恢复默认阅读设置", 2500);
  });

  // 进度条
  progressBar.addEventListener("pointerdown", function (e) {
    if (!rendition) return;
    dragging = true;
    progressBar.classList.add("dragging");
    try { progressBar.setPointerCapture(e.pointerId); } catch (err) { }
    try { progressBar.focus(); } catch (err2) { }
    previewProgress(e);
    e.preventDefault();
  });
  progressBar.addEventListener("pointermove", function (e) {
    if (dragging) previewProgress(e);
  });
  progressBar.addEventListener("pointerup", function () {
    if (dragging) commitProgress();
  });
  progressBar.addEventListener("pointercancel", function () {
    if (!dragging) return;
    dragging = false;
    progressBar.classList.remove("dragging");
    if (locationsReady) syncProgressFromCfi();
    else updateProgress(estimatePercentForHref(currentHref));
    resumeStatus();
  });
  progressBar.addEventListener("lostpointercapture", function () {
    if (dragging) commitProgress();
  });
  progressBar.addEventListener("keydown", function (e) {
    var key = e.key;
    var handled = true;
    if (key === "ArrowLeft" || key === "ArrowDown") pendingPct = lastPercent - 1;
    else if (key === "ArrowRight" || key === "ArrowUp") pendingPct = lastPercent + 1;
    else if (key === "Home") pendingPct = 0;
    else if (key === "End") pendingPct = 100;
    else if (key === "Enter" || key === " ") pendingPct = lastPercent;
    else handled = false;
    if (!handled) return;
    e.preventDefault();
    e.stopPropagation();
    updateProgress(pendingPct);
    commitProgress();
  });

  // 搜索输入
  searchInput.addEventListener("compositionstart", function () { searchComposing = true; });
  searchInput.addEventListener("compositionend", function () {
    searchComposing = false;
    if (searchTimer) clearTimeout(searchTimer);
    searchTimer = setTimeout(function () { searchBook(searchInput.value); }, 300);
  });
  searchInput.addEventListener("input", function () {
    if (searchComposing) return;
    if (searchTimer) clearTimeout(searchTimer);
    searchTimer = setTimeout(function () { searchBook(searchInput.value); }, 450);
  });
  searchInput.addEventListener("keydown", function (e) {
    if (searchComposing || e.isComposing || e.keyCode === 229) return;
    if (e.key === "Enter") {
      e.preventDefault();
      if (searchTimer) { clearTimeout(searchTimer); searchTimer = null; }
      var query = searchInput.value;
      if (String(query || "").trim() !== searchState.query) {
        searchBook(query);
        return;
      }
      if (searchState.running) return;
      if (!searchState.results.length) {
        searchBook(query);
        return;
      }
      if (e.shiftKey) jumpToSearchResult(searchState.active - 1);
      else jumpToSearchResult(searchState.active + 1);
    } else if (e.key === "Escape") {
      e.preventDefault();
      closePanels(true);
    }
  });
  searchClear.addEventListener("click", function () {
    searchInput.value = "";
    searchBook("");
    try { searchInput.focus(); } catch (e) { }
  });
  searchPrev.addEventListener("click", function () { jumpToSearchResult(searchState.active - 1); });
  searchNext.addEventListener("click", function () { jumpToSearchResult(searchState.active + 1); });

  document.addEventListener("keydown", function (e) { handleShortcut(e, false); });

  window.addEventListener("pagehide", function () {
    if (saveProgressTimer) {
      clearTimeout(saveProgressTimer);
      saveProgressTimer = null;
    }
    saveProgressNow();
  });
  document.addEventListener("visibilitychange", function () {
    if (document.hidden) saveProgressNow();
  });

  var resizeTimer = null;
  window.addEventListener("resize", function () {
    if (settings.spread !== "auto" || !book || !rendition) return;
    if (resizeTimer) clearTimeout(resizeTimer);
    resizeTimer = setTimeout(function () {
      resizeTimer = null;
      if (currentSpread() !== lastSpread) rebuildRendition();
    }, 300);
  });

  // ---- 启动 ----
  applyThemeClass();
  updateSettingsUi();
  renderBookmarks();

  if (fileParam.indexOf("ms-appdata:") === 0) {
    var bookXhr = new XMLHttpRequest();
    bookXhr.open("GET", fileParam, true);
    bookXhr.responseType = "arraybuffer";
    bookXhr.onreadystatechange = function () {
      if (bookXhr.readyState !== 4) return;
      if ((bookXhr.status === 200 || bookXhr.status === 0) &&
          bookXhr.response && bookXhr.response.byteLength > 0) {
        initBook(bookXhr.response);
      } else {
        setStatus("打开失败：无法读取电子书 (" + bookXhr.status + ")", 0);
      }
    };
    bookXhr.onerror = function () {
      setStatus("打开失败：无法读取电子书", 0);
    };
    bookXhr.send();
  } else {
    initBook(fileParam);
  }
})();
