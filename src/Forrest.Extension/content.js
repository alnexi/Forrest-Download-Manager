(() => {
  if (window.__forrestDmContentInitialized) return;
  window.__forrestDmContentInitialized = true;

  const extApi = globalThis.browser ?? globalThis.chrome;

  async function sendExtensionMessage(payload) {
    if (globalThis.browser?.runtime?.sendMessage) {
      return await globalThis.browser.runtime.sendMessage(payload);
    }
    return await new Promise((resolve) => {
      globalThis.chrome.runtime.sendMessage(payload, (res) => {
        if (globalThis.chrome.runtime?.lastError) {
          resolve({ ok: false, error: globalThis.chrome.runtime.lastError.message });
          return;
        }
        resolve(res || { ok: false });
      });
    });
  }

  let hostElement = null;
  let shadowRoot = null;
  let isExpanded = false;
  let isDismissedForPage = false;
  let floatingPillEnabled = true;
  let detectedStreams = [];
  let customPosition = null;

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

  function escapeHtml(text) {
    return String(text || "")
      .replace(/&/g, "&amp;")
      .replace(/</g, "&lt;")
      .replace(/>/g, "&gt;")
      .replace(/"/g, "&quot;");
  }

  function collectDocumentLinks(selectionOnly) {
    const urls = [];
    const seen = new Set();

    let scopeNodes = null;
    if (selectionOnly) {
      const sel = window.getSelection();
      if (sel && !sel.isCollapsed && sel.rangeCount > 0) {
        const frag = sel.getRangeAt(0).cloneContents();
        scopeNodes = frag.querySelectorAll("a[href], video[src], source[src], audio[src]");
      }
    }

    const elements = scopeNodes ?? document.querySelectorAll("a[href], video[src], source[src], audio[src]");
    for (const el of elements) {
      const raw = el.getAttribute("href") || el.getAttribute("src");
      if (!raw || raw.startsWith("#") || raw.startsWith("javascript:")) continue;
      try {
        const resolved = new URL(raw, window.location.href).href;
        if ((resolved.startsWith("http://") || resolved.startsWith("https://")) && !seen.has(resolved)) {
          seen.add(resolved);
          urls.push(resolved);
        }
      } catch {
        // Skip invalid URLs
      }
    }
    return urls;
  }

  function ensureMounted() {
    if (shadowRoot || !document.documentElement) return;

    hostElement = document.createElement("div");
    hostElement.id = "forrest-dm-media-host";
    hostElement.style.all = "initial";
    hostElement.style.position = "fixed";
    hostElement.style.top = "18px";
    hostElement.style.right = "18px";
    hostElement.style.zIndex = "2147483647";
    hostElement.style.pointerEvents = "none";

    shadowRoot = hostElement.attachShadow({ mode: "closed" });
    document.documentElement.appendChild(hostElement);
  }

  function render() {
    if (!floatingPillEnabled || isDismissedForPage || detectedStreams.length === 0) {
      if (hostElement && hostElement.parentNode) {
        hostElement.style.display = "none";
      }
      return;
    }

    ensureMounted();
    if (!shadowRoot || !hostElement) return;
    hostElement.style.display = "block";

    if (customPosition) {
      hostElement.style.left = `${customPosition.left}px`;
      hostElement.style.top = `${customPosition.top}px`;
      hostElement.style.right = "auto";
    }

    const streamRowsHtml = detectedStreams.map((stream, index) => {
      const title = escapeHtml(stream.fileName || stream.pageTitle || "Media Stream");
      const format = escapeHtml(stream.format || "MEDIA");
      const sizeText = formatBytes(stream.sizeBytes);
      const subtitle = escapeHtml([format, sizeText].filter(Boolean).join(" • "));

      return `
        <button class="stream-row" data-index="${index}" type="button" title="${escapeHtml(stream.streamUrl)}">
          <span class="format-badge">${format}</span>
          <span class="stream-meta">
            <span class="stream-title">${title}</span>
            <span class="stream-sub">${subtitle}</span>
          </span>
          <span class="stream-action">Download</span>
        </button>
      `;
    }).join("");

    shadowRoot.innerHTML = `
      <style>
        :host { all: initial; }
        * { box-sizing: border-box; font-family: "Segoe UI Variable", "Segoe UI", system-ui, sans-serif; }
        .shell {
          pointer-events: auto;
          display: flex;
          flex-direction: column;
          align-items: flex-end;
          gap: 8px;
          color: #FFFFFF;
          user-select: none;
        }
        .pill {
          display: flex;
          align-items: center;
          gap: 9px;
          padding: 7px 10px 7px 11px;
          background: rgba(0, 0, 0, 0.84);
          backdrop-filter: blur(20px);
          -webkit-backdrop-filter: blur(20px);
          border: 1px solid rgba(255, 255, 255, 0.16);
          border-radius: 999px;
          box-shadow: 0 10px 30px rgba(0, 0, 0, 0.55);
          cursor: grab;
          transition: border-color 140ms ease, box-shadow 140ms ease;
        }
        .pill:hover {
          border-color: rgba(46, 213, 155, 0.65);
          box-shadow: 0 10px 32px rgba(46, 213, 155, 0.18);
        }
        .pill:active { cursor: grabbing; }
        .pine { width: 15px; height: 15px; flex-shrink: 0; }
        .pill-label {
          font-size: 12px;
          font-weight: 600;
          letter-spacing: 0.1px;
          white-space: nowrap;
        }
        .count-badge {
          min-width: 18px;
          height: 18px;
          padding: 0 5px;
          border-radius: 999px;
          background: rgba(46, 213, 155, 0.18);
          border: 1px solid rgba(46, 213, 155, 0.55);
          color: #2ED59B;
          font-size: 11px;
          font-weight: 700;
          display: inline-flex;
          align-items: center;
          justify-content: center;
          font-variant-numeric: tabular-nums;
        }
        .dismiss-btn {
          border: none;
          background: transparent;
          color: rgba(255, 255, 255, 0.55);
          font-size: 14px;
          line-height: 1;
          padding: 2px 4px;
          border-radius: 999px;
          cursor: pointer;
        }
        .dismiss-btn:hover {
          color: #FFFFFF;
          background: rgba(255, 255, 255, 0.12);
        }
        .dropdown {
          width: 310px;
          max-height: 290px;
          overflow-y: auto;
          padding: 6px;
          background: rgba(9, 10, 12, 0.92);
          backdrop-filter: blur(22px);
          -webkit-backdrop-filter: blur(22px);
          border: 1px solid rgba(255, 255, 255, 0.16);
          border-radius: 14px;
          box-shadow: 0 18px 44px rgba(0, 0, 0, 0.72);
          display: ${isExpanded ? "flex" : "none"};
          flex-direction: column;
          gap: 5px;
        }
        .stream-row {
          width: 100%;
          border: 1px solid rgba(255, 255, 255, 0.08);
          background: rgba(255, 255, 255, 0.04);
          border-radius: 10px;
          padding: 8px 9px;
          display: flex;
          align-items: center;
          gap: 9px;
          color: #FFFFFF;
          cursor: pointer;
          text-align: left;
          transition: background 120ms ease, border-color 120ms ease;
        }
        .stream-row:hover {
          background: rgba(46, 213, 155, 0.12);
          border-color: rgba(46, 213, 155, 0.45);
        }
        .format-badge {
          font-size: 10px;
          font-weight: 700;
          letter-spacing: 0.4px;
          color: #2ED59B;
          background: rgba(46, 213, 155, 0.14);
          border: 1px solid rgba(46, 213, 155, 0.35);
          padding: 2px 6px;
          border-radius: 6px;
          flex-shrink: 0;
        }
        .stream-meta {
          flex: 1;
          min-width: 0;
          display: flex;
          flex-direction: column;
          gap: 2px;
        }
        .stream-title {
          font-size: 12px;
          font-weight: 600;
          white-space: nowrap;
          overflow: hidden;
          text-overflow: ellipsis;
        }
        .stream-sub {
          font-size: 11px;
          color: rgba(255, 255, 255, 0.62);
          font-variant-numeric: tabular-nums;
        }
        .stream-action {
          font-size: 11px;
          font-weight: 600;
          color: #2ED59B;
          flex-shrink: 0;
        }
      </style>
      <div class="shell">
        <div class="pill" id="forrest-pill">
          <svg class="pine" viewBox="0 0 24 24" fill="none" stroke="#FFFFFF" stroke-width="1.9" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true">
            <path d="M12 2.5L7.8 8.2h2.6L6.6 13.5h3.1L5.5 19h13l-4.2-5.5h3.1l-3.8-5.3h2.6L12 2.5z" />
            <path d="M12 19v3" />
          </svg>
          <span class="pill-label">Download Media</span>
          <span class="count-badge">${detectedStreams.length}</span>
          <button class="dismiss-btn" id="forrest-dismiss" type="button" title="Hide for this page" aria-label="Hide">&times;</button>
        </div>
        <div class="dropdown" id="forrest-dropdown">
          ${streamRowsHtml}
        </div>
      </div>
    `;

    wireEvents();
  }

  function wireEvents() {
    const pill = shadowRoot.getElementById("forrest-pill");
    const dismissBtn = shadowRoot.getElementById("forrest-dismiss");

    dismissBtn.addEventListener("click", (e) => {
      e.stopPropagation();
      isDismissedForPage = true;
      isExpanded = false;
      render();
    });

    let dragStartX = 0;
    let dragStartY = 0;
    let originLeft = 0;
    let originTop = 0;
    let dragging = false;
    let moved = false;

    pill.addEventListener("pointerdown", (e) => {
      if (e.target === dismissBtn || e.button !== 0) return;
      const rect = hostElement.getBoundingClientRect();
      dragging = true;
      moved = false;
      dragStartX = e.clientX;
      dragStartY = e.clientY;
      originLeft = rect.left;
      originTop = rect.top;
      pill.setPointerCapture(e.pointerId);
    });

    pill.addEventListener("pointermove", (e) => {
      if (!dragging) return;
      const dx = e.clientX - dragStartX;
      const dy = e.clientY - dragStartY;
      if (Math.abs(dx) > 4 || Math.abs(dy) > 4) {
        moved = true;
      }
      if (!moved) return;

      const maxLeft = Math.max(8, window.innerWidth - hostElement.offsetWidth - 8);
      const maxTop = Math.max(8, window.innerHeight - 44);
      customPosition = {
        left: Math.min(maxLeft, Math.max(8, originLeft + dx)),
        top: Math.min(maxTop, Math.max(8, originTop + dy))
      };
      hostElement.style.left = `${customPosition.left}px`;
      hostElement.style.top = `${customPosition.top}px`;
      hostElement.style.right = "auto";
    });

    pill.addEventListener("pointerup", (e) => {
      if (!dragging) return;
      dragging = false;
      if (pill.hasPointerCapture(e.pointerId)) {
        pill.releasePointerCapture(e.pointerId);
      }
      if (!moved && e.target !== dismissBtn) {
        isExpanded = !isExpanded;
        render();
      }
    });

    const rows = shadowRoot.querySelectorAll(".stream-row");
    for (const row of rows) {
      row.addEventListener("click", async () => {
        const idx = Number.parseInt(row.getAttribute("data-index") || "-1", 10);
        const stream = detectedStreams[idx];
        if (!stream) return;

        const actionEl = row.querySelector(".stream-action");
        if (actionEl) actionEl.textContent = "Sending...";

        const res = await sendExtensionMessage({ type: "forrest:downloadMediaStream", stream });
        if (!actionEl) return;
        actionEl.textContent = res?.ok ? "Sent to Forrest" : "Failed";
        setTimeout(() => {
          if (actionEl.isConnected) actionEl.textContent = "Download";
        }, 1800);
      });
    }
  }

  // Alt-key IDM-style bypass tracking
  let altActive = false;
  function sendAltState(active, graceMs = 0) {
    void sendExtensionMessage({ type: "forrest:altState", active, graceMs }).catch(() => {});
  }

  window.addEventListener("keydown", (e) => {
    if (e.key === "Alt" && !altActive) {
      altActive = true;
      sendAltState(true);
    }
  }, true);

  window.addEventListener("keyup", (e) => {
    if (e.key === "Alt" && altActive) {
      altActive = false;
      sendAltState(false);
    }
  }, true);

  window.addEventListener("mousedown", (e) => {
    if (e.altKey) {
      sendAltState(true, 2200);
    }
  }, true);

  window.addEventListener("blur", () => {
    if (altActive) {
      altActive = false;
      sendAltState(false);
    }
  });

  extApi.runtime.onMessage.addListener((msg, _sender, sendResponse) => {
    if (msg?.type === "forrest:mediaUpdated") {
      detectedStreams = Array.isArray(msg.streams) ? msg.streams : [];
      if (typeof msg.floatingPillEnabled === "boolean") {
        floatingPillEnabled = msg.floatingPillEnabled;
      }
      render();
      sendResponse({ ok: true });
      return false;
    }

    if (msg?.type === "forrest:collectLinks") {
      const urls = collectDocumentLinks(Boolean(msg.selectionOnly));
      sendResponse({ urls });
      return false;
    }

    return false;
  });

  // Sync initial detected state when injected cleanly
  void sendExtensionMessage({ type: "forrest:getTabState" })
    .then((res) => {
      if (!res?.ok) return;
      floatingPillEnabled = res.settings?.floatingPillEnabled ?? true;
      detectedStreams = Array.isArray(res.streams) ? res.streams : [];
      render();
    })
    .catch(() => {
      // Ignore on restricted frames
    });
})();
