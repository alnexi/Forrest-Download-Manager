const extApi = globalThis.browser ?? globalThis.chrome;

const NATIVE_HOST_ID = "com.alnexi.forrest_dm";
const MAX_STREAMS_PER_TAB = 30;
const MIN_DIRECT_MEDIA_BYTES = 256 * 1024;
const ALT_BYPASS_MS = 2200;

const DEFAULT_SETTINGS = Object.freeze({
  interceptEnabled: true,
  floatingPillEnabled: true,
  minFileSizeBytes: 1024 * 1024,
  interceptExtensions: [
    "zip", "rar", "7z", "gz", "tar", "bz2", "xz", "iso",
    "exe", "msi", "msix", "apk", "dmg",
    "mp4", "mkv", "avi", "mov", "webm",
    "mp3", "flac", "wav", "m4a",
    "pdf", "doc", "docx", "ppt", "pptx", "xls", "xlsx"
  ],
  excludedDomains: []
});

const IGNORE_STREAM_EXTENSIONS = new Set(["ts", "m4s", "vtt", "srt", "key", "png", "jpg", "jpeg", "gif", "webp", "svg", "css", "js", "woff", "woff2"]);
const HLS_MIME_HINTS = ["application/vnd.apple.mpegurl", "application/x-mpegurl", "audio/mpegurl", "audio/x-mpegurl"];
const DASH_MIME_HINTS = ["application/dash+xml"];
const DIRECT_MEDIA_EXTENSIONS = new Set(["mp4", "webm", "mkv", "mp3", "m4a", "flac"]);

const pendingRequestHeaders = new Map();
const tabStreamsCache = new Map();
const altBypassByTab = new Map();
let lastGlobalAltBypassUntil = 0;

function isSupportedDownloadScheme(url) {
  if (typeof url !== "string" || !url) return false;
  try {
    const parsed = new URL(url);
    return parsed.protocol === "http:" || parsed.protocol === "https:" || parsed.protocol === "ftp:";
  } catch {
    return false;
  }
}

function isHttpUrl(url) {
  if (typeof url !== "string" || !url) return false;
  try {
    const parsed = new URL(url);
    return parsed.protocol === "http:" || parsed.protocol === "https:";
  } catch {
    return false;
  }
}

function getHostname(url) {
  try {
    return new URL(url).hostname.toLowerCase();
  } catch {
    return "";
  }
}

function extractExtension(url, suggestedFileName = "") {
  const candidates = [];
  if (suggestedFileName) {
    candidates.push(suggestedFileName);
  }
  try {
    const parsed = new URL(url);
    candidates.push(decodeURIComponent(parsed.pathname));
  } catch {
    candidates.push(url);
  }

  for (const candidate of candidates) {
    const base = candidate.split(/[\\/]/).pop() || "";
    const dotIdx = base.lastIndexOf(".");
    if (dotIdx > 0 && dotIdx < base.length - 1) {
      const ext = base.slice(dotIdx + 1).toLowerCase().replace(/[^a-z0-9]/g, "");
      if (ext) return ext;
    }
  }
  return "";
}

function extractFileName(url, fallbackName = "") {
  if (fallbackName) {
    const cleaned = fallbackName.split(/[\\/]/).pop();
    if (cleaned) return cleaned;
  }
  try {
    const parsed = new URL(url);
    const segment = decodeURIComponent(parsed.pathname.split("/").filter(Boolean).pop() || "");
    if (segment) return segment;
  } catch {
    // Fallback below
  }
  return "download";
}

function isDomainExcluded(url, excludedDomains) {
  const host = getHostname(url);
  if (!host || !Array.isArray(excludedDomains) || excludedDomains.length === 0) return false;
  return excludedDomains.some((entry) => {
    const d = String(entry || "").trim().toLowerCase();
    return d && (host === d || host.endsWith(`.${d}`));
  });
}

async function getSettings() {
  const stored = await extApi.storage.local.get(DEFAULT_SETTINGS);
  return {
    interceptEnabled: typeof stored.interceptEnabled === "boolean" ? stored.interceptEnabled : DEFAULT_SETTINGS.interceptEnabled,
    floatingPillEnabled: typeof stored.floatingPillEnabled === "boolean" ? stored.floatingPillEnabled : DEFAULT_SETTINGS.floatingPillEnabled,
    minFileSizeBytes: typeof stored.minFileSizeBytes === "number" ? stored.minFileSizeBytes : DEFAULT_SETTINGS.minFileSizeBytes,
    interceptExtensions: Array.isArray(stored.interceptExtensions) ? stored.interceptExtensions : [...DEFAULT_SETTINGS.interceptExtensions],
    excludedDomains: Array.isArray(stored.excludedDomains) ? stored.excludedDomains : []
  };
}

async function updateSettings(patch) {
  const current = await getSettings();
  const next = { ...current, ...patch };
  await extApi.storage.local.set(next);
  return next;
}

async function collectCookiesDict(url) {
  if (!extApi.cookies || !isHttpUrl(url)) return null;
  try {
    const cookies = await extApi.cookies.getAll({ url });
    if (!Array.isArray(cookies) || cookies.length === 0) return null;
    const dict = {};
    for (const c of cookies) {
      if (c?.name) {
        dict[c.name] = c.value ?? "";
      }
    }
    return Object.keys(dict).length > 0 ? dict : null;
  } catch {
    return null;
  }
}

async function sendNativeCommand(payload) {
  try {
    const response = await extApi.runtime.sendNativeMessage(NATIVE_HOST_ID, payload);
    if (!response || typeof response !== "object") {
      return { ok: false, hostMissing: false, error: "Empty response from native host." };
    }
    return response;
  } catch (err) {
    const message = err?.message || String(err);
    const hostMissing = /not found|forbidden|specified native messaging host/i.test(message);
    return { ok: false, hostMissing, error: message };
  }
}

function getSessionStorage() {
  return extApi.storage?.session ?? null;
}

function getTabStorageKey(tabId) {
  return `forrest_tab_streams_${tabId}`;
}

async function getTabStreams(tabId) {
  if (typeof tabId !== "number" || tabId < 0) return [];
  if (tabStreamsCache.has(tabId)) {
    return tabStreamsCache.get(tabId);
  }
  const session = getSessionStorage();
  if (session) {
    try {
      const key = getTabStorageKey(tabId);
      const data = await session.get(key);
      if (Array.isArray(data?.[key])) {
        tabStreamsCache.set(tabId, data[key]);
        return data[key];
      }
    } catch {
      // Ignore storage.session failures
    }
  }
  return [];
}

async function setTabStreams(tabId, streams) {
  if (typeof tabId !== "number" || tabId < 0) return;
  tabStreamsCache.set(tabId, streams);
  const session = getSessionStorage();
  if (session) {
    try {
      await session.set({ [getTabStorageKey(tabId)]: streams });
    } catch {
      // Ignore storage.session failures
    }
  }
}

async function updateTabBadgeAndNotify(tabId, streams) {
  if (typeof tabId !== "number" || tabId < 0) return;
  const count = streams.length;
  try {
    await extApi.action.setBadgeText({ tabId, text: count > 0 ? String(count) : "" });
    if (count > 0) {
      await extApi.action.setBadgeBackgroundColor({ tabId, color: "#2ED59B" });
      if (typeof extApi.action.setBadgeTextColor === "function") {
        await extApi.action.setBadgeTextColor({ tabId, color: "#000000" });
      }
    }
  } catch {
    // Tab may already be closed
  }

  try {
    const settings = await getSettings();
    await extApi.tabs.sendMessage(tabId, {
      type: "forrest:mediaUpdated",
      streams,
      floatingPillEnabled: settings.floatingPillEnabled
    });
  } catch {
    // Content script unavailable on restricted pages or closed tabs
  }
}

async function clearTabStreams(tabId) {
  if (typeof tabId !== "number" || tabId < 0) return;
  tabStreamsCache.delete(tabId);
  const session = getSessionStorage();
  if (session) {
    try {
      await session.remove(getTabStorageKey(tabId));
    } catch {
      // Ignore
    }
  }
  await updateTabBadgeAndNotify(tabId, []);
}

function isAltBypassActive(tabId) {
  const now = Date.now();
  if (typeof tabId === "number" && tabId >= 0) {
    const tabExp = altBypassByTab.get(tabId) || 0;
    if (tabExp > now) return true;
  }
  return lastGlobalAltBypassUntil > now;
}

function classifyMediaRequest(url, responseHeaders) {
  if (!isHttpUrl(url)) return null;

  const ext = extractExtension(url);
  if (IGNORE_STREAM_EXTENSIONS.has(ext)) {
    return null;
  }

  let contentType = "";
  let contentLength = null;

  if (Array.isArray(responseHeaders)) {
    for (const h of responseHeaders) {
      const name = String(h?.name || "").toLowerCase();
      if (name === "content-type") {
        contentType = String(h.value || "").split(";")[0].trim().toLowerCase();
      } else if (name === "content-length") {
        const parsed = Number.parseInt(String(h.value || ""), 10);
        if (Number.isFinite(parsed) && parsed >= 0) {
          contentLength = parsed;
        }
      }
    }
  }

  if (ext === "m3u8" || HLS_MIME_HINTS.some((m) => contentType.includes(m))) {
    return { format: "HLS", mimeType: contentType || "application/vnd.apple.mpegurl", contentLength };
  }

  if (ext === "mpd" || DASH_MIME_HINTS.some((m) => contentType.includes(m))) {
    return { format: "DASH", mimeType: contentType || "application/dash+xml", contentLength };
  }

  const isDirectExt = DIRECT_MEDIA_EXTENSIONS.has(ext);
  const isMediaMime = contentType.startsWith("video/") || contentType.startsWith("audio/");
  if (!isDirectExt && !isMediaMime) {
    return null;
  }

  if (contentLength !== null && contentLength < MIN_DIRECT_MEDIA_BYTES) {
    return null;
  }

  let format = "VIDEO";
  if (ext === "mp3" || ext === "m4a" || ext === "flac" || ext === "wav" || contentType.startsWith("audio/")) {
    format = "AUDIO";
  } else if (ext === "mp4" || contentType === "video/mp4") {
    format = "MP4";
  } else if (ext === "webm" || contentType === "video/webm") {
    format = "WEBM";
  } else if (ext === "mkv" || contentType === "video/x-matroska") {
    format = "MKV";
  }

  return {
    format,
    mimeType: contentType || (format === "AUDIO" ? "audio/mpeg" : "video/mp4"),
    contentLength
  };
}

async function registerContextMenus() {
  if (!extApi.contextMenus) return;
  const createMenus = () => {
    extApi.contextMenus.create({
      id: "forrest-download-link",
      title: "Download with Forrest",
      contexts: ["link", "video", "audio", "image"]
    });
    extApi.contextMenus.create({
      id: "forrest-download-all",
      title: "Download all links with Forrest",
      contexts: ["page", "selection"]
    });
  };

  if (globalThis.browser?.contextMenus) {
    await globalThis.browser.contextMenus.removeAll();
    createMenus();
  } else {
    extApi.contextMenus.removeAll(() => {
      void extApi.runtime?.lastError;
      createMenus();
    });
  }
}

if (extApi.runtime?.onInstalled) {
  extApi.runtime.onInstalled.addListener(() => {
    void registerContextMenus();
  });
}

if (extApi.runtime?.onStartup) {
  extApi.runtime.onStartup.addListener(() => {
    void registerContextMenus();
  });
}

if (extApi.contextMenus?.onClicked) {
  extApi.contextMenus.onClicked.addListener(async (info, tab) => {
    if (info.menuItemId === "forrest-download-link") {
      const targetUrl = info.linkUrl || info.srcUrl;
      if (!isSupportedDownloadScheme(targetUrl)) return;

      const cookies = await collectCookiesDict(targetUrl);
      await sendNativeCommand({
        command: "interceptDownload",
        url: targetUrl,
        fileName: extractFileName(targetUrl),
        referer: info.pageUrl || tab?.url || null,
        cookies,
        userAgent: navigator.userAgent,
        autoStart: true
      });
    } else if (info.menuItemId === "forrest-download-all" && tab?.id >= 0) {
      await grabAllLinksFromTab(tab.id, tab.url || "", Boolean(info.selectionText));
    }
  });
}

async function grabAllLinksFromTab(tabId, pageUrl, selectionOnly = false) {
  let urls = [];
  try {
    const resp = await extApi.tabs.sendMessage(tabId, {
      type: "forrest:collectLinks",
      selectionOnly
    });
    if (Array.isArray(resp?.urls)) {
      urls = resp.urls.filter(isHttpUrl);
    }
  } catch (err) {
    return { ok: false, error: err?.message || "Unable to read links from this page." };
  }

  if (urls.length === 0) {
    return { ok: false, error: "No HTTP/HTTPS links found on this page." };
  }

  const cookies = await collectCookiesDict(pageUrl);
  const res = await sendNativeCommand({
    command: "addBatchDownloads",
    urls,
    referer: pageUrl || null,
    cookies,
    userAgent: navigator.userAgent,
    autoStart: true
  });

  return { ...res, count: urls.length };
}

if (extApi.downloads?.onCreated) {
  extApi.downloads.onCreated.addListener(async (downloadItem) => {
    const url = downloadItem?.finalUrl || downloadItem?.url;
    if (!url || downloadItem.byExtensionId || !isSupportedDownloadScheme(url)) {
      return;
    }

    const settings = await getSettings();
    if (!settings.interceptEnabled) return;
    if (isDomainExcluded(url, settings.excludedDomains)) return;
    if (isDomainExcluded(downloadItem.referrer || "", settings.excludedDomains)) return;
    if (isAltBypassActive(downloadItem.tabId)) return;

    const ext = extractExtension(url, downloadItem.filename || "");
    const byteSize = Math.max(
      typeof downloadItem.totalBytes === "number" ? downloadItem.totalBytes : -1,
      typeof downloadItem.fileSize === "number" ? downloadItem.fileSize : -1
    );

    const extMatched = ext && settings.interceptExtensions.some((e) => e.toLowerCase() === ext);
    const sizeMatched = byteSize >= settings.minFileSizeBytes;
    if (!extMatched && !sizeMatched) {
      return;
    }

    const cookies = await collectCookiesDict(url);
    const response = await sendNativeCommand({
      command: "interceptDownload",
      url,
      fileName: extractFileName(url, downloadItem.filename || ""),
      referer: downloadItem.referrer || null,
      cookies,
      userAgent: navigator.userAgent,
      autoStart: true
    });

    // Only cancel the browser download when desktop handoff explicitly succeeds
    if (response?.ok === true) {
      try {
        await extApi.downloads.cancel(downloadItem.id);
      } catch {
        // Download may have already finished
      }
      try {
        await extApi.downloads.erase({ id: downloadItem.id });
      } catch {
        // Non-fatal cleanup error
      }
    }
  });
}

if (extApi.webRequest?.onBeforeSendHeaders) {
  const filter = { urls: ["<all_urls>"] };
  const onSend = (details) => {
    if (details.tabId < 0 || !isHttpUrl(details.url)) return;
    const headers = {};
    for (const h of details.requestHeaders || []) {
      const name = String(h?.name || "").toLowerCase();
      if ((name === "referer" || name === "origin" || name === "user-agent") && h.value) {
        headers[h.name] = h.value;
      }
    }
    pendingRequestHeaders.set(details.requestId, headers);
    if (pendingRequestHeaders.size > 500) {
      const firstKey = pendingRequestHeaders.keys().next().value;
      if (firstKey !== undefined) pendingRequestHeaders.delete(firstKey);
    }
  };

  try {
    extApi.webRequest.onBeforeSendHeaders.addListener(onSend, filter, ["requestHeaders", "extraHeaders"]);
  } catch {
    extApi.webRequest.onBeforeSendHeaders.addListener(onSend, filter, ["requestHeaders"]);
  }
}

if (extApi.webRequest?.onHeadersReceived) {
  const filter = { urls: ["<all_urls>"] };
  const onHeaders = async (details) => {
    const capturedHeaders = pendingRequestHeaders.get(details.requestId) || null;
    pendingRequestHeaders.delete(details.requestId);

    if (details.tabId < 0 || details.statusCode < 200 || details.statusCode >= 400) {
      return;
    }

    const classification = classifyMediaRequest(details.url, details.responseHeaders);
    if (!classification) return;

    const existing = await getTabStreams(details.tabId);
    if (existing.some((s) => s.streamUrl === details.url)) {
      return;
    }

    let pageUrl = details.documentUrl || details.initiator || "";
    let pageTitle = "";
    try {
      const tab = await extApi.tabs.get(details.tabId);
      if (tab?.url) pageUrl = tab.url;
      if (tab?.title) pageTitle = tab.title;
    } catch {
      // Tab lookup failed; use fallback documentUrl
    }

    const entry = {
      streamUrl: details.url,
      fileName: extractFileName(details.url),
      format: classification.format,
      mimeType: classification.mimeType,
      sizeBytes: classification.contentLength,
      pageUrl: pageUrl || details.url,
      pageTitle: pageTitle || extractFileName(details.url),
      referer: capturedHeaders?.Referer || capturedHeaders?.referer || pageUrl || null,
      customHeaders: capturedHeaders || undefined,
      detectedAt: Date.now()
    };

    const updated = [entry, ...existing].slice(0, MAX_STREAMS_PER_TAB);
    await setTabStreams(details.tabId, updated);
    await updateTabBadgeAndNotify(details.tabId, updated);
  };

  try {
    extApi.webRequest.onHeadersReceived.addListener(onHeaders, filter, ["responseHeaders", "extraHeaders"]);
  } catch {
    extApi.webRequest.onHeadersReceived.addListener(onHeaders, filter, ["responseHeaders"]);
  }
}

if (extApi.webRequest?.onErrorOccurred) {
  extApi.webRequest.onErrorOccurred.addListener((details) => {
    pendingRequestHeaders.delete(details.requestId);
  }, { urls: ["<all_urls>"] });
}

if (extApi.tabs?.onUpdated) {
  extApi.tabs.onUpdated.addListener((tabId, changeInfo) => {
    if (changeInfo.url || changeInfo.status === "loading") {
      void clearTabStreams(tabId);
    }
  });
}

if (extApi.tabs?.onRemoved) {
  extApi.tabs.onRemoved.addListener((tabId) => {
    tabStreamsCache.delete(tabId);
    altBypassByTab.delete(tabId);
    const session = getSessionStorage();
    if (session) {
      void session.remove(getTabStorageKey(tabId));
    }
  });
}

async function handleRuntimeMessage(msg, sender) {
  const type = msg?.type;

  if (type === "forrest:altState") {
    const tabId = sender?.tab?.id;
    const active = Boolean(msg.active);
    const until = active ? Date.now() + ALT_BYPASS_MS : (msg.graceMs ? Date.now() + msg.graceMs : 0);
    if (typeof tabId === "number" && tabId >= 0) {
      if (until > 0) altBypassByTab.set(tabId, until);
      else altBypassByTab.delete(tabId);
    }
    lastGlobalAltBypassUntil = until;
    return { ok: true };
  }

  if (type === "forrest:getTabState") {
    const tabId = typeof msg.tabId === "number" ? msg.tabId : sender?.tab?.id;
    const settings = await getSettings();
    const streams = typeof tabId === "number" && tabId >= 0 ? await getTabStreams(tabId) : [];
    return { ok: true, settings, streams };
  }

  if (type === "forrest:pingHost") {
    return await sendNativeCommand({ command: "ping" });
  }

  if (type === "forrest:updateSettings") {
    const next = await updateSettings(msg.patch || {});
    if (typeof msg.tabId === "number" && msg.tabId >= 0) {
      const streams = await getTabStreams(msg.tabId);
      await updateTabBadgeAndNotify(msg.tabId, streams);
    }
    return { ok: true, settings: next };
  }

  if (type === "forrest:toggleSitePause") {
    const host = String(msg.hostname || "").trim().toLowerCase();
    const settings = await getSettings();
    const excluded = new Set(settings.excludedDomains.map((d) => String(d).toLowerCase()));
    if (msg.paused) excluded.add(host);
    else excluded.delete(host);
    const next = await updateSettings({ excludedDomains: Array.from(excluded) });
    return { ok: true, settings: next };
  }

  if (type === "forrest:downloadMediaStream") {
    const stream = msg.stream;
    if (!stream?.streamUrl) {
      return { ok: false, error: "Missing stream URL." };
    }
    const cookies = await collectCookiesDict(stream.streamUrl) || await collectCookiesDict(stream.pageUrl);
    return await sendNativeCommand({
      command: "downloadMediaStream",
      pageUrl: stream.pageUrl || stream.streamUrl,
      pageTitle: stream.pageTitle || stream.fileName || null,
      streamUrl: stream.streamUrl,
      mimeType: stream.mimeType || null,
      referer: stream.referer || stream.pageUrl || null,
      cookies,
      userAgent: navigator.userAgent,
      customHeaders: stream.customHeaders || null
    });
  }

  if (type === "forrest:grabAllLinks") {
    if (typeof msg.tabId !== "number" || msg.tabId < 0) {
      return { ok: false, error: "No active browser tab." };
    }
    return await grabAllLinksFromTab(msg.tabId, msg.pageUrl || "", false);
  }

  return { ok: false, error: `Unknown extension message '${type}'.` };
}

extApi.runtime.onMessage.addListener((msg, sender, sendResponse) => {
  handleRuntimeMessage(msg, sender).then(
    (result) => sendResponse(result),
    (err) => sendResponse({ ok: false, error: err?.message || String(err) })
  );
  return true;
});
