(function () {
  "use strict";

  window.addEventListener("message", function (e) {
    if (e.source !== window || e.origin !== location.origin || !e.data) return;
    var kind = e.data.__sill;
    if (kind === "media" || kind === "lyrics" || kind === "lyrics-idx" || kind === "ytm-fallback" || kind === "spotify-auth") {
      try { chrome.runtime.sendMessage({ type: kind, data: e.data.data }); } catch (_) {}
    } else if (kind === "close") {
      try { chrome.runtime.sendMessage({ type: "close" }); } catch (_) {}
    }
  });

  chrome.runtime.onMessage.addListener(function (msg) {
    if (msg && msg.type === "cmd" && msg.action) {
      window.postMessage({ __sill: "cmd", action: msg.action }, location.origin);
    }
  });
})();
