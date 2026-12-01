const extApi = globalThis.browser ?? globalThis.chrome;

let activeTabId = -1;
let activeTabUrl = "";
let activeHostname = "";

function formatBytes(bytes) {
  if (typeof bytes !== "number" || !Number.isFinite(bytes) || bytes <= 0) return "";
  const units = ["B", "KB", "MB", "GB"];
  let val = bytes;
  let idx = 0;
  while (val >= 1024 && idx < units.length - 1) {
    val /= 1024;
    idx++;
  }
  return `${val >= 10 || idx === 0 ? val.toFixed(0) : val.toFixed(1)} ${units[idx]}`;
}

async function sendBgMessage(payload) {
  if (globalThis.browser?.runtime?.sendMessage) {
    try {
      return (await globalThis.browser.runtime.sendMessage(payload)) || { ok: false };
    } catch (err) {
      return { ok: false, error: err?.message || String(err) };
    }
  }
  return new Promise((resolve) => {
    globalThis.chrome.runtime.sendMessage(payload, (res) => {
      if (globalThis.chrome.runtime?.lastError) {
        resolve({ ok: false, error: globalThis.chrome.runtime.lastError.message });
        return;
      }
      resolve(res || { ok: false });
    });
  });
}

function renderConnectionStatus(pingResult) {
  const pill = document.getElementById("status-pill");
  const label = document.getElementById("status-label");
  pill.classList.remove("status-checking", "status-connected", "status-standby", "status-unregistered");

  if (pingResult?.ok && pingResult.desktopRunning) {
    pill.classList.add("status-connected");
    label.textContent = "Connected to Forrest";
  } else if (pingResult?.ok && !pingResult.desktopRunning) {
    pill.classList.add("status-standby");
    label.textContent = "Desktop Standby";
  } else if (pingResult?.hostMissing) {
    pill.classList.add("status-unregistered");
    label.textContent = "Host Not Registered";
  } else {
    pill.classList.add("status-standby");
    label.textContent = "Desktop Standby";
  }
}

function renderMediaList(streams) {
  const listEl = document.getElementById("media-list");
  const countEl = document.getElementById("media-count");
  countEl.textContent = String(streams.length);
  listEl.innerHTML = "";

  if (!streams.length) {
    const empty = document.createElement("p");
    empty.className = "empty-state";
    empty.textContent = "No media streams detected on this page yet.";
    listEl.appendChild(empty);
    return;
  }

  for (const stream of streams) {
    const row = document.createElement("div");
    row.className = "media-item";

    const badge = document.createElement("span");
    badge.className = "format-pill";
    badge.textContent = stream.format || "MEDIA";

    const info = document.createElement("div");
    info.className = "media-info";

    const name = document.createElement("div");
    name.className = "media-name";
    name.textContent = stream.fileName || stream.pageTitle || "Media Stream";
    name.title = stream.streamUrl;

    const meta = document.createElement("div");
    meta.className = "media-meta";
    const sizeText = formatBytes(stream.sizeBytes);
    meta.textContent = [stream.mimeType || stream.format, sizeText].filter(Boolean).join(" • ");

    info.appendChild(name);
    info.appendChild(meta);

    const btn = document.createElement("button");
    btn.className = "download-btn";
    btn.type = "button";
    btn.textContent = "Download";
    btn.addEventListener("click", async () => {
      btn.textContent = "Sending...";
      btn.disabled = true;
      const res = await sendBgMessage({ type: "forrest:downloadMediaStream", stream });
      btn.textContent = res?.ok ? "Sent!" : "Retry";
      btn.disabled = false;
      setTimeout(() => {
        btn.textContent = "Download";
      }, 1500);
    });

    row.appendChild(badge);
    row.appendChild(info);
    row.appendChild(btn);
    listEl.appendChild(row);
  }
}

async function initPopup() {
  const tabs = await extApi.tabs.query({ active: true, currentWindow: true });
  const activeTab = tabs?.[0];
  activeTabId = typeof activeTab?.id === "number" ? activeTab.id : -1;
  activeTabUrl = activeTab?.url || "";

  try {
    const parsed = new URL(activeTabUrl);
    if (parsed.protocol === "http:" || parsed.protocol === "https:") {
      activeHostname = parsed.hostname.toLowerCase();
    }
  } catch {
    activeHostname = "";
  }

  const hostHint = document.getElementById("current-host-hint");
  const pauseToggle = document.getElementById("toggle-site-pause");
  if (activeHostname) {
    hostHint.textContent = activeHostname;
    pauseToggle.disabled = false;
  } else {
    hostHint.textContent = "No web domain active";
    pauseToggle.disabled = true;
  }

  const [stateRes, pingRes] = await Promise.all([
    sendBgMessage({ type: "forrest:getTabState", tabId: activeTabId }),
    sendBgMessage({ type: "forrest:pingHost" })
  ]);

  renderConnectionStatus(pingRes);

  const settings = stateRes?.settings || {};
  const interceptToggle = document.getElementById("toggle-intercept");
  const pillToggle = document.getElementById("toggle-floating-pill");

  interceptToggle.checked = Boolean(settings.interceptEnabled);
  pillToggle.checked = Boolean(settings.floatingPillEnabled);

  const excluded = Array.isArray(settings.excludedDomains) ? settings.excludedDomains : [];
  pauseToggle.checked = Boolean(activeHostname && excluded.includes(activeHostname));

  renderMediaList(Array.isArray(stateRes?.streams) ? stateRes.streams : []);

  interceptToggle.addEventListener("change", () => {
    void sendBgMessage({
      type: "forrest:updateSettings",
      tabId: activeTabId,
      patch: { interceptEnabled: interceptToggle.checked }
    });
  });

  pillToggle.addEventListener("change", () => {
    void sendBgMessage({
      type: "forrest:updateSettings",
      tabId: activeTabId,
      patch: { floatingPillEnabled: pillToggle.checked }
    });
  });

  pauseToggle.addEventListener("change", () => {
    if (!activeHostname) return;
    void sendBgMessage({
      type: "forrest:toggleSitePause",
      hostname: activeHostname,
      paused: pauseToggle.checked
    });
  });

  const grabBtn = document.getElementById("btn-grab-all");
  const feedbackEl = document.getElementById("action-feedback");
  grabBtn.addEventListener("click", async () => {
    grabBtn.disabled = true;
    feedbackEl.textContent = "Collecting page links...";
    const res = await sendBgMessage({
      type: "forrest:grabAllLinks",
      tabId: activeTabId,
      pageUrl: activeTabUrl
    });
    grabBtn.disabled = false;
    feedbackEl.textContent = res?.ok
      ? `Sent ${res.count ?? "all"} links to Forrest.`
      : (res?.error || "Failed to send page links.");
  });
}

document.addEventListener("DOMContentLoaded", () => {
  void initPopup();
});
