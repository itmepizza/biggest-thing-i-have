(function () {
  "use strict";

  var ENDPOINT = "http://127.0.0.1:47891";
  var TOKEN = "sill_3b93cb8df2ff6e54339d09a62f4ef2f1";
  var SP_TPL_KEY = "sillSpTemplateV1";
  var SP_NO_KEY = "sillSpNoColorV1";
  var SP_COLOR_TPL = "https://spclient.wg.spotify.com/color-lyrics/v2/track/{TRACK_ID}?format=json&vocalRemoval=false&market=from_token";
  var spTemplate = null;
  var spNoColor = {};

  function storageGet(key, cb) {
    try { chrome.storage.local.get([key], function (r) { cb(r || {}); }); }
    catch (_) { cb({}); }
  }
  storageGet(SP_TPL_KEY, function (r) { if (r[SP_TPL_KEY]) spTemplate = r[SP_TPL_KEY]; });
  storageGet(SP_NO_KEY, function (r) { if (r[SP_NO_KEY]) spNoColor = r[SP_NO_KEY] || {}; });

  function persistTemplate() {
    try { var o = {}; o[SP_TPL_KEY] = spTemplate; chrome.storage.local.set(o); } catch (_) {}
  }
  function persistNoColor() {
    try {
      var ks = Object.keys(spNoColor);
      if (ks.length > 200) { for (var i = 0; i < ks.length - 120; i++) delete spNoColor[ks[i]]; }
      var o = {}; o[SP_NO_KEY] = spNoColor; chrome.storage.local.set(o);
    } catch (_) {}
  }

  function post(path, obj) {
    var p = new URLSearchParams();
    for (var k in obj) {
      if (Object.prototype.hasOwnProperty.call(obj, k)) {
        p.append(k, String(obj[k]));
      }
    }
    return fetch(ENDPOINT + path, {
      method: "POST",
      headers: {
        "Content-Type": "application/x-www-form-urlencoded; charset=utf-8",
        "X-Sill-Token": TOKEN
      },
      body: p.toString()
    });
  }

  // ---- Spotify color-lyrics cho app desktop ----
  var SAFE_SP_HEADERS = ["authorization", "client-token", "app-platform", "spotify-app-version", "accept", "accept-language"];

  function safeHeaders(src, out) {
    if (!src) return;
    for (var i = 0; i < SAFE_SP_HEADERS.length; i++) {
      var k = SAFE_SP_HEADERS[i];
      if (src[k]) out[k] = String(src[k]);
    }
  }

  // Template den tu trang web nen khong tin duoc: chi gui token toi dung API loi bai hat cua Spotify.
  function safeTpl(tpl) {
    try {
      var s = String(tpl || "");
      var u = new URL(s);
      if (u.origin === "https://spclient.wg.spotify.com" &&
          u.pathname.indexOf("/color-lyrics/") === 0 &&
          s.indexOf("{TRACK_ID}") >= 0) return s;
    } catch (_) {}
    return SP_COLOR_TPL;
  }

  function isSpotifySender(sender) {
    try { return new URL(sender.url).origin === "https://open.spotify.com"; }
    catch (_) { return false; }
  }

  function saveSpotifyAuth(d) {
    if (!d || !d.headers || !d.headers.authorization) return;
    var h = {};
    safeHeaders(d.headers, h);
    if (!h.authorization) return;
    var tpl = safeTpl(d.tpl);
    if (spTemplate && tpl === SP_COLOR_TPL) tpl = safeTpl(spTemplate.tpl);
    spTemplate = { tpl: tpl, headers: h, credentials: d.credentials ? String(d.credentials) : "" };
    persistTemplate();
  }

  function refreshSpotifyToken() {
    return fetch("https://open.spotify.com/get_access_token?reason=transport&productType=web-player", {
      method: "GET",
      credentials: "include",
      headers: { "accept": "application/json" }
    }).then(function (r) {
      if (!r || !r.ok) return false;
      return r.json().then(function (j) {
        if (!j || !j.accessToken) return false;
        if (!spTemplate) spTemplate = { tpl: SP_COLOR_TPL, headers: {}, credentials: "include" };
        if (!spTemplate.headers) spTemplate.headers = {};
        spTemplate.headers.authorization = "Bearer " + j.accessToken;
        persistTemplate();
        return true;
      });
    }).catch(function () { return false; });
  }

  function spotifyFetch(url, retried) {
    if (!spTemplate || !spTemplate.headers || !spTemplate.headers.authorization) return Promise.resolve(null);
    var hdrs = {};
    safeHeaders(spTemplate.headers, hdrs);
    if (!hdrs.accept) hdrs.accept = "application/json";
    var opts = { method: "GET", headers: hdrs };
    if (spTemplate.credentials) opts.credentials = spTemplate.credentials;
    return fetch(url, opts).then(function (resp) {
      if (!resp) return null;
      if ((resp.status === 401 || resp.status === 403) && !retried) {
        return refreshSpotifyToken().then(function (ok) {
          if (!ok) return resp;
          return spotifyFetch(url, true);
        });
      }
      return resp;
    }).catch(function () {
      if (retried) return null;
      // Thu lai khong kem credentials neu fetch loi (vd CORS voi credentials include)
      var h2 = {};
      safeHeaders(spTemplate.headers, h2);
      if (!h2.accept) h2.accept = "application/json";
      return fetch(url, { method: "GET", headers: h2 }).catch(function () { return null; });
    });
  }

  function normText(s) {
    return String(s || "").toLowerCase().replace(/[^a-z0-9\u00c0-\u024f\u1e00-\u1eff]+/g, "");
  }

  function titlesMatch(a, b) {
    var na = normText(a), nb = normText(b);
    if (!na || !nb) return false;
    if (na === nb) return true;
    if (na.length >= 5 && nb.length >= 5 && (na.indexOf(nb) >= 0 || nb.indexOf(na) >= 0)) return true;
    return false;
  }

  function artistsOverlap(a, b) {
    var la = String(a || "").toLowerCase().trim();
    var lb = String(b || "").toLowerCase().trim();
    if (!la || !lb) return true;
    if (la === lb || la.indexOf(lb) >= 0 || lb.indexOf(la) >= 0) return true;
    var pa = la.split(/[,;&]+/);
    var pb = lb.split(/[,;&]+/);
    for (var i = 0; i < pa.length; i++) {
      var ta = pa[i].trim();
      if (!ta) continue;
      for (var j = 0; j < pb.length; j++) {
        var tb = pb[j].trim();
        if (tb && (ta === tb || (ta.length >= 3 && tb.indexOf(ta) >= 0) || (tb.length >= 3 && ta.indexOf(tb) >= 0))) return true;
      }
    }
    return false;
  }

  function resolveSpotifyTrackId(title, artist, durMs) {
    var q = "track:" + title + (artist ? " artist:" + artist : "");
    var url = "https://api.spotify.com/v1/search?q=" + encodeURIComponent(q) + "&type=track&limit=10&market=from_token";
    return spotifyFetch(url, false).then(function (resp) {
      if (!resp || !resp.ok) return "";
      return resp.json().then(function (json) {
        var items = json && json.tracks && Array.isArray(json.tracks.items) ? json.tracks.items : [];
        var best = "", bestDiff = 1e9;
        for (var i = 0; i < items.length; i++) {
          var item = items[i];
          if (!item || !item.id || !titlesMatch(item.name, title)) continue;
          var ar = [];
          var arts = item.artists || [];
          for (var j = 0; j < arts.length && j < 6; j++) if (arts[j] && arts[j].name) ar.push(arts[j].name);
          if (artist && !artistsOverlap(ar.join(", "), artist)) continue;
          var diff = (durMs > 0 && item.duration_ms > 0) ? Math.abs(item.duration_ms - durMs) : 0;
          if (diff < bestDiff) { bestDiff = diff; best = item.id; }
        }
        if (!best) return "";
        if (durMs > 0 && bestDiff > 12000) return "";
        return best;
      }).catch(function () { return ""; });
    }).catch(function () { return ""; });
  }

  function parseColor(json) {
    var lyr = (json && json.lyrics) ? json.lyrics : json;
    if (!lyr || !Array.isArray(lyr.lines) || lyr.lines.length === 0) return { none: true };
    var isSynced = String(lyr.syncType || "").toUpperCase() === "LINE_SYNCED";
    var rows = [], plainRows = [];
    for (var i = 0; i < lyr.lines.length; i++) {
      var item = lyr.lines[i];
      var words = item && item.words ? String(item.words).replace(/[\r\n\t]+/g, " ").trim() : "";
      if (!words) words = "\u266a";
      if (words !== "\u266a") plainRows.push(words);
      if (isSynced) {
        var ms = parseInt(item.startTimeMs, 10);
        if (!isNaN(ms) && ms >= 0) rows.push(ms + "\t" + words);
      }
    }
    if (rows.length > 0) {
      var lines = rows.join("\n");
      return { synced: true, source: "spotify-color", lines: lines.length > 16000 ? lines.slice(0, 16000) : lines, plain: "" };
    }
    if (plainRows.length > 0) {
      var plain = plainRows.join("\n");
      return { synced: false, source: "spotify-color-plain", lines: "", plain: plain.length > 14000 ? plain.slice(0, 14000) : plain };
    }
    return { none: true };
  }

  function fetchColorForTrack(tid) {
    // Kiem tra lai o day vi template cu trong storage co the da bi ghi tu ban truoc
    var tpl = safeTpl(spTemplate && spTemplate.tpl);
    var url = tpl.replace("{TRACK_ID}", encodeURIComponent(tid));
    return spotifyFetch(url, false).then(function (resp) {
      if (!resp) return null;
      if (resp.status === 404) return { none: true };
      if (!resp.ok) return null;
      return resp.json().then(function (json) {
        return parseColor(json);
      }).catch(function () { return null; });
    }).catch(function () { return null; });
  }

  function handleDesktopLyrics(tabId, line) {
    var parts = String(line || "").split("\t");
    var title = (parts[1] || "").trim();
    var artist = (parts[2] || "").trim();
    var durMs = parseInt(parts[3], 10) || 0;
    if (!title) return;
    var nkey = normText(title) + "|" + normText(artist);
    var last = spNoColor[nkey] || 0;
    if (last && (Date.now() - last) < 3600000) return;
    if (!spTemplate || !spTemplate.headers || !spTemplate.headers.authorization) return;
    resolveSpotifyTrackId(title, artist, durMs).then(function (tid) {
      if (!tid) return;
      return fetchColorForTrack(tid).then(function (res) {
        if (!res) return;
        if (res.none) {
          spNoColor[nkey] = Date.now();
          persistNoColor();
          return;
        }
        post("/slyrics-result", {
          tabId: tabId,
          key: "Spotify|" + title + "|" + artist,
          hasLyrics: "1",
          synced: res.synced ? "1" : "0",
          source: res.source,
          lines: res.lines || "",
          plain: res.plain || ""
        }).catch(function () {});
      });
    }).catch(function () {});
  }

  chrome.runtime.onMessage.addListener(function (msg, sender) {
    if (!msg || !sender || !sender.tab) return;
    var tabId = sender.tab.id;

    if (msg.type === "close") {
      post("/close", { tabId: tabId }).catch(function () {});
      return;
    }

    if (msg.type === "spotify-auth") {
      if (isSpotifySender(sender)) saveSpotifyAuth(msg.data || null);
      return;
    }

    if (msg.type === "lyrics") {
      var ly = msg.data || {};
      post("/lyrics", {
        tabId: tabId,
        key: ly.key || "",
        hasLyrics: ly.hasLyrics ? "1" : "0",
        synced: ly.synced ? "1" : "0",
        source: ly.source || "",
        lines: ly.lines || "",
        plain: ly.plain || "",
        activeIdx: typeof ly.activeIdx === "number" ? ly.activeIdx : -1
      }).catch(function () {});
      return;
    }

    if (msg.type === "lyrics-idx") {
      var ix = msg.data || {};
      post("/lyrics-idx", {
        tabId: tabId,
        key: ix.key || "",
        activeIdx: typeof ix.activeIdx === "number" ? ix.activeIdx : -1
      }).catch(function () {});
      return;
    }

    if (msg.type === "ytm-fallback") {
      var fb = msg.data || {};
      post("/ytm-fallback", {
        tabId: tabId,
        key: fb.key || "",
        vid: fb.vid || "",
        browseId: fb.browseId || "",
        ytKey: fb.ytKey || "",
        ytVer: fb.ytVer || ""
      }).catch(function () {});
      return;
    }

    if (msg.type !== "media") return;
    var d = msg.data || {};
    post("/media", {
      tabId: tabId,
      title: d.title || "",
      artist: d.artist || "",
      art: d.art || "",
      app: d.app || "",
      playing: d.playing ? "1" : "0",
      pos: d.pos || 0,
      dur: d.dur || 0,
      vid: d.vid || ""
    }).then(function (r) {
      if (!r.ok) return "";
      return r.text();
    }).then(function (cmd) {
      cmd = (cmd || "").trim();
      if (!cmd) return;
      var lines = cmd.split("\n");
      var forward = [];
      for (var i = 0; i < lines.length; i++) {
        var line = String(lines[i] || "").trim();
        if (!line) continue;
        if (line.indexOf("slyrics\t") === 0) handleDesktopLyrics(tabId, line);
        else forward.push(line);
      }
      if (forward.length > 0) {
        chrome.tabs.sendMessage(tabId, { type: "cmd", action: forward.join("\n") }).catch(function () {});
      }
    }).catch(function () {});
  });

  chrome.tabs.onRemoved.addListener(function (tabId) {
    post("/close", { tabId: tabId }).catch(function () {});
  });
})();
