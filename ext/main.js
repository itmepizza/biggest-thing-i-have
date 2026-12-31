(function () {
  "use strict";

  var HOST = location.hostname;
  var IS_SPOTIFY = HOST.indexOf("spotify.com") >= 0;
  var IS_YTM = HOST.indexOf("music.youtube.com") >= 0;
  var IS_YT = HOST === "www.youtube.com";
  var IS_SC = HOST.indexOf("soundcloud.com") >= 0;

  var started = false;
  var lastKey = "";
  var lastSent = 0;
  var hadActive = false;
  var lastValidAt = 0;

  // ---- LYRIC STATE ----
  var lastLyricTrackKey = "";
  var lastLyricSentHash = "";
  var lastLyricSentAt = 0;
  var lastLyricActiveIdx = -1;
  var lastLyricAttemptAt = 0;
  var lastTrackChangedAt = 0;
  var lyricFetchSeq = 0;
  var lyricInFlight = false;
  var lyricCache = Object.create(null);    // trackKey -> { hasLyrics, synced, source, lines, plain }
  var ytmFallbackSent = Object.create(null); // trackKey|vid -> 1

  // ---- SPOTIFY COLOR-LYRICS (STRICT POST-PLAY, NO GUESSING) ----
  var spByTrackId = Object.create(null);     // spotifyTrackId -> { trackId, data, firstNorm, secondNorm, at }
  var spNoLyrics = Object.create(null);      // spotifyTrackId -> 1 (404 / không có lời)
  var spFetchFailAt = Object.create(null);   // spotifyTrackId -> timestamp lỗi tạm thời
  var spMetaByTrackKey = Object.create(null);// trackKey -> { trackId, firstNorm, secondNorm }
  var spTrackIndex = Object.create(null);    // normTitle -> [{ tid, title, artist, albumId, durMs }]
  var spTrackIndexCount = 0;
  var spActiveTrackHint = null;              // { tid, title, artist, albumId, durMs, at } từ connect-state / me/player
  var spAlbumFetchState = Object.create(null);// albumId -> { status: "pending"|"done"|"fail", at, code }
  var spGlobalAlbumCooldownUntil = 0;
  var spLastDomSig = { key: "", first: "", second: "" };
  var spLastDomTid = "";
  var spPrevTrackKey = "";
  var spPrevTrackId = "";
  var spStaleDomFirst = "";
  var spStaleDomSecond = "";
  var spPlayStartedAt = 0;
  var spSettleTimer = null;
  var spInFlightTid = "";
  var spOrigFetch = null;
  var SP_LYRIC_OFFSET_MS = -700;             // Âm = lyric chạy sớm (nhanh) hơn, dương = chậm hơn
  var spReqTemplate = null;                  // { tpl, headers, credentials, hasAuth }
  var SP_COLOR_TPL = "https://spclient.wg.spotify.com/color-lyrics/v2/track/{TRACK_ID}?format=json&vocalRemoval=false&market=from_token";
  var spAuthHeaders = {};                    // authorization/client-token moi nhat bat duoc
  var spLastSentAuth = "";
  var spDebug = {
    ver: "strict-v5",
    lyricOffsetMs: SP_LYRIC_OFFSET_MS,
    title: "", artist: "", playing: false, settled: false,
    playBtnLabel: "", msState: "",
    widgetSynced: false, tid: "", tidSource: "", prevTid: "",
    albumId: "", rawWidgetHrefs: [], indexSize: 0, activeHintTid: "",
    hasTemplate: false, hasAuth: false, hasClientToken: false,
    tplPath: "", colorHits: 0, lastColorTid: "", lastColorStatus: 0,
    lastParseNote: "", lastFetchStatus: 0, lastFetchErr: "",
    lastAlbumFetchStatus: 0, lastAlbumFetchErr: "",
    lastAction: "", capturedTids: [], noLyricTids: []
  };
  function updateSpDebugView() {
    if (!IS_SPOTIFY) return;
    try {
      spDebug.capturedTids = Object.keys(spByTrackId).slice(-10);
      spDebug.noLyricTids = Object.keys(spNoLyrics).slice(-10);
      spDebug.indexSize = spTrackIndexCount;
      spDebug.activeHintTid = spActiveTrackHint && spActiveTrackHint.tid ? spActiveTrackHint.tid : "";
      window.__sillSpDebug = spDebug;
    } catch (_) {}
  }
  updateSpDebugView();
  var lastSpPos = -1;
  var lastSpAdvanceAt = 0;
  function readSpotifyPlaying(curPos) {
    var now = Date.now();
    var btn = document.querySelector('[data-testid="control-button-playpause"]');
    var lblRaw = "";
    if (btn) {
      lblRaw = ((btn.getAttribute("aria-label") || "") + " " + (btn.getAttribute("title") || "")).trim();
      var lbl = lblRaw.toLowerCase();
      spDebug.playBtnLabel = lblRaw;
      if (lbl.indexOf("pause") >= 0 || lbl.indexOf("tạm dừng") >= 0) {
        lastSpPos = curPos; lastSpAdvanceAt = now;
        return true;
      }
      if (lbl.indexOf("play") >= 0 || lbl.indexOf("phát") >= 0) {
        lastSpPos = curPos; lastSpAdvanceAt = 0;
        return false;
      }
    } else {
      spDebug.playBtnLabel = "(no-btn)";
    }
    var ms = navigator.mediaSession;
    spDebug.msState = ms ? String(ms.playbackState || "") : "(none)";
    if (ms && ms.playbackState === "playing") {
      lastSpPos = curPos; lastSpAdvanceAt = now;
      return true;
    }
    if (curPos !== lastSpPos) {
      if (lastSpPos >= 0 && curPos > lastSpPos) lastSpAdvanceAt = now;
      lastSpPos = curPos;
    }
    if (lastSpAdvanceAt > 0 && (now - lastSpAdvanceAt) < 2600) return true;
    return false;
  }

  function post(type, payload) {
    window.postMessage({ __sill: type, data: payload || null }, location.origin);
  }

  function cleanLyricText(s) {
    return String(s || "").replace(/\r\n/g, "\n").replace(/\r/g, "\n").replace(/\u00a0/g, " ").trim();
  }

  function limitText(s, maxLen) {
    s = cleanLyricText(s);
    return s.length > maxLen ? s.slice(0, maxLen) : s;
  }

  function normLine(s) {
    return String(s || "").toLowerCase().replace(/[^a-z0-9\u00c0-\u024f\u1e00-\u1eff]+/g, "");
  }

  function makeTrackKey(st) {
    if (!st || !st.title) return "";
    return (st.app || "") + "|" + st.title.trim() + "|" + (st.artist || "").trim();
  }

  function parseTimeText(sel) {
    var el = document.querySelector(sel);
    if (!el) return 0;
    var txt = (el.textContent || "").trim();
    if (!txt) return 0;
    var parts = txt.split(":");
    if (parts.length < 2 || parts.length > 3) return 0;
    var sec = 0;
    for (var i = 0; i < parts.length; i++) {
      var v = parseInt(parts[i], 10);
      if (isNaN(v)) return 0;
      sec = sec * 60 + v;
    }
    return sec * 1000;
  }

  function pickArtwork(art) {
    if (!art || !art.length) return "";
    var bestLarge = "", bestLargeSize = Infinity;
    var fallback = "", fallbackSize = 0;
    for (var i = 0; i < art.length; i++) {
      var item = art[i];
      if (!item || !item.src || item.src.indexOf("https://") !== 0) continue;
      var sz = 0;
      if (item.sizes) {
        var m = /(\d+)\s*x\s*(\d+)/i.exec(item.sizes);
        if (m) sz = parseInt(m[1], 10) * parseInt(m[2], 10);
      }
      if (sz >= 240 * 240 && sz < bestLargeSize) {
        bestLarge = item.src;
        bestLargeSize = sz;
      }
      if (!fallback || sz >= fallbackSize) {
        fallback = item.src;
        fallbackSize = sz;
      }
    }
    return bestLarge || fallback;
  }

  function findMedia() {
    var mainVideo = document.querySelector("video.html5-main-video");
    if (mainVideo && mainVideo.readyState > 0) return mainVideo;

    var els = document.querySelectorAll("video, audio");
    for (var i = 0; i < els.length; i++) {
      if (!els[i].paused && els[i].readyState > 0) return els[i];
    }
    for (var j = 0; j < els.length; j++) {
      if (els[j].readyState > 0 && isFinite(els[j].duration) && els[j].duration > 0) return els[j];
    }
    return els.length ? els[0] : null;
  }

  function getAppName() {
    if (IS_SPOTIFY) return "Spotify Web";
    if (IS_YTM) return "YouTube Music";
    if (IS_YT) return "YouTube";
    if (IS_SC) return "SoundCloud";
    return HOST;
  }

  function textOf(sel) {
    var el = document.querySelector(sel);
    return el && el.textContent ? el.textContent.trim() : "";
  }

  function getYtVideoId() {
    if (!IS_YTM && !IS_YT) return "";
    try {
      var player = document.getElementById("movie_player");
      if (player && typeof player.getVideoData === "function") {
        var vd = player.getVideoData();
        if (vd && vd.video_id) return String(vd.video_id);
      }
    } catch (_) {}
    if (IS_YTM) {
      var link = document.querySelector('ytmusic-player-bar a[href*="watch?v="]');
      if (link) {
        var mm = /[?&]v=([a-zA-Z0-9_-]{6,})/.exec(link.getAttribute("href") || "");
        if (mm) return mm[1];
      }
    }
    try {
      var qv = new URLSearchParams(location.search).get("v");
      if (qv) return qv;
    } catch (_) {}
    var pm = /^\/(?:shorts|live)\/([a-zA-Z0-9_-]{6,})/.exec(location.pathname);
    return pm ? pm[1] : "";
  }

  function getYtCfg() {
    var cfg = window.ytcfg;
    var ctx = null, key = "", ver = "";
    try {
      if (cfg && typeof cfg.get === "function") {
        ctx = cfg.get("INNERTUBE_CONTEXT") || null;
        key = cfg.get("INNERTUBE_API_KEY") || "";
        ver = cfg.get("INNERTUBE_CLIENT_VERSION") || "";
      }
    } catch (_) {}
    if (!ctx) {
      ctx = {
        client: {
          clientName: "WEB_REMIX",
          clientVersion: ver || "1.20260101.01.00",
          hl: document.documentElement ? (document.documentElement.lang || "vi") : "vi"
        }
      };
    }
    return { ctx: ctx, key: key, ver: ver };
  }

  function readFallbackMeta() {
    var title = "", artist = "";
    if (IS_SPOTIFY) {
      title = textOf('[data-testid="context-item-info-title"]');
      artist = textOf('[data-testid="context-item-info-subtitles"]');
    } else if (IS_YTM) {
      title = textOf("ytmusic-player-bar .title");
      var by = textOf("ytmusic-player-bar .byline");
      artist = by ? by.split("•")[0].trim() : "";
    } else if (IS_SC) {
      title = textOf(".playbackSoundBadge__titleLink");
      artist = textOf(".playbackSoundBadge__lightLink");
    }
    return { title: title, artist: artist };
  }

  function readState() {
    if (!document.body) return null;
    var el = findMedia();

    if (IS_YT) {
      var p = location.pathname;
      var onMediaPage = p.indexOf("/watch") === 0 || p.indexOf("/shorts/") === 0 || p.indexOf("/live/") === 0;
      var miniActive = !!document.querySelector("ytd-miniplayer[active]");
      var activelyPlaying = !!(el && !el.paused && el.readyState > 0);
      if (!onMediaPage && !miniActive && !activelyPlaying) return null;
    }

    var ms = navigator.mediaSession;
    var md = ms && ms.metadata ? ms.metadata : null;
    var title = md && md.title ? md.title.trim() : "";
    var artist = md && md.artist ? md.artist.trim() : "";
    var art = md ? pickArtwork(md.artwork) : "";

    if (!title) {
      var fb = readFallbackMeta();
      title = fb.title;
      if (!artist) artist = fb.artist;
    }
    title = title.replace(/\s*-\s*YouTube$/i, "").trim();
    if (!title || title.toLowerCase() === "youtube") return null;

    var pos = 0, dur = 0;
    if (IS_SPOTIFY) {
      var spDur = parseTimeText('[data-testid="playback-duration"]');
      if (spDur > 0) {
        pos = parseTimeText('[data-testid="playback-position"]');
        dur = spDur;
      }
    }
    if (dur === 0 && el) {
      if (isFinite(el.currentTime)) pos = Math.round(el.currentTime * 1000);
      if (isFinite(el.duration)) dur = Math.round(el.duration * 1000);
    }
    if (dur === 0 && IS_SC) {
      pos = parseTimeText('.playbackTimeline__timePassed span[aria-hidden="true"]');
      dur = parseTimeText('.playbackTimeline__duration span[aria-hidden="true"]');
    }

    var playing = false;
    if (IS_SPOTIFY) {
      playing = readSpotifyPlaying(pos);
    } else if (ms && ms.playbackState === "playing") {
      playing = true;
    } else if (el && el.readyState > 0) {
      playing = !el.paused && !el.ended;
    }
    if ((IS_YTM || IS_YT) && el && el.readyState > 0) {
      playing = !el.paused && !el.ended;
    }

    return {
      title: title,
      artist: artist,
      art: art,
      app: getAppName(),
      playing: playing,
      pos: pos,
      dur: dur,
      vid: getYtVideoId()
    };
  }

  function trimCacheMap(mapObj, maxCount, keepCount) {
    var keys = Object.keys(mapObj);
    if (keys.length > maxCount) {
      for (var i = 0; i < keys.length - keepCount; i++) delete mapObj[keys[i]];
    }
  }

  function sendLyrics(trackKey, data, force) {
    var payload = {
      key: trackKey,
      hasLyrics: !!(data && data.hasLyrics),
      synced: !!(data && data.synced),
      source: data && data.source ? data.source : "",
      lines: data && data.lines ? data.lines : "",
      plain: data && data.plain ? data.plain : "",
      activeIdx: data && typeof data.activeIdx === "number" ? data.activeIdx : -1
    };
    var hash = payload.key + "\n" + (payload.hasLyrics ? 1 : 0) + "\n" + (payload.synced ? 1 : 0) +
               "\n" + payload.source + "\n" + payload.lines.length + "\n" + payload.plain.length +
               "\n" + payload.lines.slice(0, 64) + payload.plain.slice(0, 64);
    if (!force && hash === lastLyricSentHash) return;
    lastLyricSentHash = hash;
    lastLyricSentAt = Date.now();
    lastLyricActiveIdx = payload.activeIdx;
    post("lyrics", payload);
  }

  function isNoLyricPlaceholder(txt) {
    var low = cleanLyricText(txt).toLowerCase();
    if (!low || low.length < 12) return true;
    return low.indexOf("lyrics not available") >= 0 ||
           low.indexOf("chưa có lời bài hát") >= 0 ||
           low.indexOf("không có lời bài hát") >= 0 ||
           low.indexOf("looks like we don't have the lyrics") >= 0;
  }

  // ---- SPOTIFY COLOR-LYRICS INTERCEPTOR (fetch + XHR) ----
  function titlesMatchLoose(a, b) {
    var la = String(a || "").toLowerCase().replace(/\s+/g, " ").trim();
    var lb = String(b || "").toLowerCase().replace(/\s+/g, " ").trim();
    if (!la || !lb) return false;
    if (la === lb) return true;
    var na = normLine(la), nb = normLine(lb);
    return !!(na && nb && na.length >= 2 && na === nb);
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
        if (tb && (ta === tb || (ta.length >= 3 && tb.indexOf(ta) >= 0) || (tb.length >= 3 && ta.indexOf(tb) >= 0))) {
          return true;
        }
      }
    }
    return false;
  }

  function isSpotifyWidgetSynced(st) {
    if (!st || !st.title) return false;
    var wTitle = textOf('[data-testid="context-item-info-title"]');
    if (!wTitle) return true; // thiếu element -> vẫn chặn bằng spPrevTrackId
    if (!titlesMatchLoose(wTitle, st.title)) return false;
    var wArtist = textOf('[data-testid="context-item-info-subtitles"]');
    if (wArtist && st.artist && !artistsOverlap(wArtist, st.artist)) return false;
    return true;
  }

  function extractSpotifyTrackIdFromStr(s) {
    if (!s) return "";
    var str = String(s);
    var m = /\/track\/([a-zA-Z0-9]{10,})/.exec(str) ||
            /spotify(?::|%3a)track(?::|%3a)([a-zA-Z0-9]{10,})/i.exec(str);
    return m ? m[1] : "";
  }

  function extractSpotifyAlbumIdFromStr(s) {
    if (!s) return "";
    var str = String(s);
    var m = /\/album\/([a-zA-Z0-9]{10,})/.exec(str) ||
            /spotify(?::|%3a)album(?::|%3a)([a-zA-Z0-9]{10,})/i.exec(str);
    return m ? m[1] : "";
  }

  function collectWidgetHrefs() {
    var out = [];
    var seen = Object.create(null);
    var sels = [
      '[data-testid="now-playing-widget"] a[href]',
      '[data-testid="context-item-info-title"] a[href]',
      '[data-testid="context-item-link"][href]'
    ];
    for (var i = 0; i < sels.length; i++) {
      var els = document.querySelectorAll(sels[i]);
      for (var j = 0; j < els.length; j++) {
        var href = els[j].getAttribute("href") || "";
        if (href && !seen[href]) {
          seen[href] = 1;
          out.push(href);
        }
      }
    }
    return out;
  }

  function getWidgetAlbumIdFromHrefs(hrefs) {
    if (!hrefs) return "";
    for (var i = 0; i < hrefs.length; i++) {
      var aid = extractSpotifyAlbumIdFromStr(hrefs[i]);
      if (aid) return aid;
    }
    return "";
  }

  function extractArtistListStr(arr) {
    if (!Array.isArray(arr) || arr.length === 0) return "";
    var names = [];
    for (var i = 0; i < arr.length && i < 6; i++) {
      var it = arr[i];
      if (typeof it === "string" && it.trim()) names.push(it.trim());
      else if (it && typeof it === "object") {
        if (typeof it.name === "string" && it.name.trim()) names.push(it.name.trim());
        else if (it.profile && typeof it.profile.name === "string" && it.profile.name.trim()) names.push(it.profile.name.trim());
      }
    }
    return names.join(", ");
  }

  function extractTrackObjArtist(obj) {
    if (!obj || typeof obj !== "object") return "";
    if (typeof obj.artistName === "string" && obj.artistName.trim()) return obj.artistName.trim();
    if (typeof obj.artist === "string" && obj.artist.trim()) return obj.artist.trim();
    if (obj.metadata && typeof obj.metadata === "object") {
      var ma = [];
      if (typeof obj.metadata.artist_name === "string" && obj.metadata.artist_name.trim()) ma.push(obj.metadata.artist_name.trim());
      for (var ai = 1; ai <= 3; ai++) {
        var ak = obj.metadata["artist_name:" + ai];
        if (typeof ak === "string" && ak.trim()) ma.push(ak.trim());
      }
      if (ma.length) return ma.join(", ");
    }
    if (Array.isArray(obj.artists)) {
      var s1 = extractArtistListStr(obj.artists);
      if (s1) return s1;
    } else if (obj.artists && Array.isArray(obj.artists.items)) {
      var s2 = extractArtistListStr(obj.artists.items);
      if (s2) return s2;
    }
    var parts = [];
    if (obj.firstArtist && Array.isArray(obj.firstArtist.items)) {
      var f1 = extractArtistListStr(obj.firstArtist.items);
      if (f1) parts.push(f1);
    }
    if (obj.otherArtists && Array.isArray(obj.otherArtists.items)) {
      var o1 = extractArtistListStr(obj.otherArtists.items);
      if (o1) parts.push(o1);
    }
    return parts.join(", ");
  }

  function extractTrackObjAlbumId(obj) {
    if (!obj || typeof obj !== "object") return "";
    if (typeof obj.albumId === "string" && obj.albumId.length >= 10) return obj.albumId;
    if (typeof obj.album_id === "string" && obj.album_id.length >= 10) return obj.album_id;
    if (obj.album && typeof obj.album === "object") {
      var a1 = extractSpotifyAlbumIdFromStr(obj.album.uri || "");
      if (a1) return a1;
      if (typeof obj.album.id === "string" && /^[a-zA-Z0-9]{10,}$/.test(obj.album.id)) return obj.album.id;
    }
    if (obj.albumOfTrack && typeof obj.albumOfTrack === "object") {
      var a2 = extractSpotifyAlbumIdFromStr(obj.albumOfTrack.uri || "");
      if (a2) return a2;
      if (typeof obj.albumOfTrack.id === "string" && /^[a-zA-Z0-9]{10,}$/.test(obj.albumOfTrack.id)) return obj.albumOfTrack.id;
    }
    if (obj.metadata && typeof obj.metadata === "object" && obj.metadata.album_uri) {
      var a3 = extractSpotifyAlbumIdFromStr(obj.metadata.album_uri);
      if (a3) return a3;
    }
    return "";
  }

  function extractTrackObjDurMs(obj) {
    if (!obj || typeof obj !== "object") return 0;
    if (typeof obj.duration_ms === "number" && obj.duration_ms > 0) return obj.duration_ms;
    if (typeof obj.durationMs === "number" && obj.durationMs > 0) return obj.durationMs;
    if (typeof obj.duration === "number" && obj.duration > 1000) return obj.duration;
    if (obj.duration && typeof obj.duration.totalMilliseconds === "number" && obj.duration.totalMilliseconds > 0) {
      return obj.duration.totalMilliseconds;
    }
    if (obj.trackDuration && typeof obj.trackDuration.totalMilliseconds === "number" && obj.trackDuration.totalMilliseconds > 0) {
      return obj.trackDuration.totalMilliseconds;
    }
    if (obj.metadata && obj.metadata.duration != null) {
      var md = parseInt(obj.metadata.duration, 10);
      if (!isNaN(md) && md > 1000) return md;
    }
    return 0;
  }

  function extractTrackCandidate(obj, fallbackAlbumId) {
    if (!obj || typeof obj !== "object" || Array.isArray(obj)) return null;
    var uri = typeof obj.uri === "string" ? obj.uri
      : (typeof obj.track_uri === "string" ? obj.track_uri
        : (typeof obj.trackUri === "string" ? obj.trackUri
          : (typeof obj._uri === "string" ? obj._uri : "")));
    var tid = "";
    if (uri && /^spotify:track:[a-zA-Z0-9]{10,}$/i.test(uri)) {
      tid = uri.split(":")[2];
    } else if ((obj.type === "track" || obj.__typename === "Track") && typeof obj.id === "string" && /^[a-zA-Z0-9]{10,}$/.test(obj.id)) {
      tid = obj.id;
    }
    if (!tid) return null;

    var inner = (obj.data && typeof obj.data === "object" && !Array.isArray(obj.data) && (obj.data.name || obj.data.title))
      ? obj.data : obj;
    var title = typeof inner.name === "string" ? inner.name.trim()
      : (typeof inner.title === "string" ? inner.title.trim()
        : (inner.metadata && typeof inner.metadata.title === "string" ? inner.metadata.title.trim() : ""));
    if (!title) return null;

    return {
      tid: tid,
      title: title,
      artist: extractTrackObjArtist(inner) || extractTrackObjArtist(obj),
      albumId: extractTrackObjAlbumId(inner) || extractTrackObjAlbumId(obj) || fallbackAlbumId || "",
      durMs: extractTrackObjDurMs(inner) || extractTrackObjDurMs(obj)
    };
  }

  function matchesCurrentTrackStrict(cand, st, widgetAlbumId) {
    if (!cand || !cand.tid || !st || !st.title) return false;
    if (!titlesMatchLoose(cand.title, st.title)) return false;
    if (cand.artist && st.artist && !artistsOverlap(cand.artist, st.artist)) return false;
    if (widgetAlbumId && cand.albumId && cand.albumId !== widgetAlbumId) return false;
    if (st.dur > 0 && cand.durMs > 0 && Math.abs(cand.durMs - st.dur) > 5000) return false;
    return true;
  }

  function addTrackToIndex(cand) {
    if (!cand || !cand.tid || !cand.title) return false;
    var key = normLine(cand.title);
    if (!key) return false;
    var bucket = spTrackIndex[key];
    if (!bucket) {
      bucket = [];
      spTrackIndex[key] = bucket;
    }
    for (var i = 0; i < bucket.length; i++) {
      if (bucket[i].tid === cand.tid) {
        if (!bucket[i].artist && cand.artist) bucket[i].artist = cand.artist;
        if (!bucket[i].albumId && cand.albumId) bucket[i].albumId = cand.albumId;
        if (!bucket[i].durMs && cand.durMs) bucket[i].durMs = cand.durMs;
        return false;
      }
    }
    if (bucket.length >= 16) bucket.shift();
    else spTrackIndexCount++;
    bucket.push({
      tid: cand.tid,
      title: cand.title,
      artist: cand.artist || "",
      albumId: cand.albumId || "",
      durMs: cand.durMs || 0
    });
    if (spTrackIndexCount > 650) {
      var ks = Object.keys(spTrackIndex);
      var drop = Math.min(200, Math.floor(ks.length / 3));
      for (var d = 0; d < drop; d++) {
        spTrackIndexCount -= spTrackIndex[ks[d]].length;
        delete spTrackIndex[ks[d]];
      }
      if (spTrackIndexCount < 0) spTrackIndexCount = 0;
    }
    return true;
  }

  function lookupSpTrackIndex(st, widgetAlbumId) {
    if (!st || !st.title) return "";
    var key = normLine(st.title);
    if (!key) return "";
    var bucket = spTrackIndex[key];
    if (!bucket || !bucket.length) return "";

    var matched = [];
    var seen = Object.create(null);
    for (var i = 0; i < bucket.length; i++) {
      var c = bucket[i];
      if (!seen[c.tid] && matchesCurrentTrackStrict(c, st, widgetAlbumId)) {
        seen[c.tid] = 1;
        matched.push(c);
      }
    }
    if (matched.length === 1) return matched[0].tid;
    if (matched.length > 1) {
      if (widgetAlbumId) {
        var byAlb = [];
        for (var j = 0; j < matched.length; j++) {
          if (matched[j].albumId === widgetAlbumId) byAlb.push(matched[j]);
        }
        if (byAlb.length === 1) return byAlb[0].tid;
        if (byAlb.length > 1) matched = byAlb;
      }
      if (st.artist) {
        var byArt = [];
        for (var k = 0; k < matched.length; k++) {
          if (matched[k].artist && artistsOverlap(matched[k].artist, st.artist)) byArt.push(matched[k]);
        }
        if (byArt.length === 1) return byArt[0].tid;
        if (byArt.length > 1) matched = byArt;
      }
      if (st.dur > 0) {
        var best = null, bestDiff = Infinity, secondDiff = Infinity;
        for (var m = 0; m < matched.length; m++) {
          if (matched[m].durMs <= 0) continue;
          var diff = Math.abs(matched[m].durMs - st.dur);
          if (diff < bestDiff) { secondDiff = bestDiff; bestDiff = diff; best = matched[m]; }
          else if (diff < secondDiff) { secondDiff = diff; }
        }
        if (best && bestDiff <= 2500 && secondDiff >= bestDiff + 2000) return best.tid;
      }
    }
    return "";
  }

  var FIBER_SKIP_KEYS = {
    children: 1, _owner: 1, stateNode: 1, return: 1, sibling: 1, child: 1,
    alternate: 1, dependencies: 1, updateQueue: 1, nextTracks: 1, prevTracks: 1,
    previousTracks: 1, queue: 1, recommendations: 1, history: 1, tracks: 1,
    items: 1, playlist: 1, rows: 1, styles: 1, style: 1, className: 1,
    ref: 1, events: 1, _debugOwner: 1, _debugSource: 1, nativeEvent: 1
  };

  function isPlainInspectableObj(v) {
    if (!v || typeof v !== "object") return false;
    if (v.nodeType || v.$$typeof || v.nativeEvent || v === window || v === document) return false;
    return true;
  }

  function scanObjForCurrentTrack(root, st, widgetAlbumId, maxDepth, budgetObj) {
    if (!isPlainInspectableObj(root) || budgetObj.left <= 0) return "";
    var queue = [{ obj: root, depth: 0 }];
    var seen = typeof WeakSet === "function" ? new WeakSet() : null;
    while (queue.length > 0 && budgetObj.left > 0) {
      var cur = queue.shift();
      var o = cur.obj;
      if (!isPlainInspectableObj(o)) continue;
      if (seen) {
        if (seen.has(o)) continue;
        seen.add(o);
      }
      budgetObj.left--;
      if (!Array.isArray(o)) {
        var cand = extractTrackCandidate(o, "");
        if (cand && matchesCurrentTrackStrict(cand, st, widgetAlbumId)) {
          addTrackToIndex(cand);
          return cand.tid;
        }
      }
      if (cur.depth >= maxDepth) continue;
      if (Array.isArray(o)) {
        for (var ai = 0; ai < o.length && ai < 8; ai++) {
          if (isPlainInspectableObj(o[ai])) queue.push({ obj: o[ai], depth: cur.depth + 1 });
        }
      } else {
        var keys = Object.keys(o);
        for (var ki = 0; ki < keys.length && ki < 40; ki++) {
          var k = keys[ki];
          if (FIBER_SKIP_KEYS[k] || k.indexOf("__react") === 0) continue;
          var val;
          try { val = o[k]; } catch (_) { continue; }
          if (isPlainInspectableObj(val)) queue.push({ obj: val, depth: cur.depth + 1 });
        }
      }
    }
    return "";
  }

  function getTrackIdFromReactFiber(st, widgetAlbumId) {
    if (!st || !st.title) return "";
    var sels = [
      '[data-testid="context-item-info-title"]',
      '[data-testid="now-playing-widget"]',
      '[data-testid="context-item-link"]'
    ];
    var budget = { left: 900 };
    for (var i = 0; i < sels.length; i++) {
      var el = document.querySelector(sels[i]);
      if (!el) continue;
      var keys;
      try { keys = Object.keys(el); } catch (_) { continue; }
      for (var j = 0; j < keys.length; j++) {
        var k = keys[j];
        if (k.indexOf("__reactProps$") === 0) {
          var rp = scanObjForCurrentTrack(el[k], st, widgetAlbumId, 4, budget);
          if (rp) return rp;
        } else if (k.indexOf("__reactFiber$") === 0 || k.indexOf("__reactInternalInstance$") === 0) {
          var fiber = el[k];
          for (var step = 0; fiber && step < 28 && budget.left > 0; step++, fiber = fiber.return) {
            if (fiber.memoizedProps) {
              var fp = scanObjForCurrentTrack(fiber.memoizedProps, st, widgetAlbumId, 4, budget);
              if (fp) return fp;
            }
            var hook = fiber.memoizedState;
            for (var hi = 0; hook && hi < 16 && budget.left > 0; hi++, hook = hook.next) {
              if (hook && hook.memoizedState && isPlainInspectableObj(hook.memoizedState)) {
                var hs = scanObjForCurrentTrack(hook.memoizedState, st, widgetAlbumId, 2, budget);
                if (hs) return hs;
              }
            }
          }
        }
      }
    }
    return "";
  }

  function getSpotifyTrackIdInfo(st) {
    var hrefs = collectWidgetHrefs();
    spDebug.rawWidgetHrefs = hrefs.slice(0, 8);
    var albumId = getWidgetAlbumIdFromHrefs(hrefs);
    spDebug.albumId = albumId;

    // 1) Thanh phát nhạc góc dưới trái (bắt cả /track/<id> lẫn /album/...?highlight=spotify:track:<id>)
    for (var i = 0; i < hrefs.length; i++) {
      var id = extractSpotifyTrackIdFromStr(hrefs[i]);
      if (id) return { tid: id, src: "widget-href", albumId: albumId };
    }

    // 2) Thử data-uri / data-context-item-id trên widget hiện tại
    var widget = document.querySelector('[data-testid="now-playing-widget"]');
    if (widget) {
      var attrs = ["data-uri", "data-context-item-id", "data-testid"];
      for (var a = 0; a < attrs.length; a++) {
        var val = widget.getAttribute(attrs[a]) || "";
        var wid = extractSpotifyTrackIdFromStr(val);
        if (wid) return { tid: wid, src: "widget-" + attrs[a], albumId: albumId };
      }
      var uriNodes = widget.querySelectorAll("[data-uri], [data-context-item-id]");
      for (var u = 0; u < uriNodes.length; u++) {
        var nval = (uriNodes[u].getAttribute("data-uri") || "") + " " + (uriNodes[u].getAttribute("data-context-item-id") || "");
        var nid = extractSpotifyTrackIdFromStr(nval);
        if (nid) return { tid: nid, src: "widget-child-uri", albumId: albumId };
      }
    }

    // 3) Thanh Now Playing bên phải (chỉ nhận link có chữ khớp chặt tiêu đề st.title)
    if (st && st.title) {
      var npv = document.querySelector('[data-testid="NPV_Panel_OpenDiv"], aside[aria-label*="Now playing" i], aside[aria-label*="Đang phát" i]');
      if (npv) {
        var links = npv.querySelectorAll('a[href]');
        for (var k = 0; k < links.length; k++) {
          var txt = (links[k].textContent || "").trim();
          if (!txt || !titlesMatchLoose(txt, st.title)) continue;
          var npvHref = links[k].getAttribute("href") || "";
          var lid = extractSpotifyTrackIdFromStr(npvHref);
          if (lid) return { tid: lid, src: "npv-link", albumId: albumId };
        }
      }
    }

    // 4) Trạng thái phát hiện tại từ connect-state / me/player (đã đối chiếu title + artist + albumId + durMs)
    if (spActiveTrackHint && (Date.now() - spActiveTrackHint.at) < 300000 &&
        matchesCurrentTrackStrict(spActiveTrackHint, st, albumId)) {
      return { tid: spActiveTrackHint.tid, src: "active-hint", albumId: albumId };
    }

    // 5) Đọc React Fiber / Props ngay trên now-playing-widget (0 network call, đối chiếu chặt title + artist + albumId)
    var fiberTid = getTrackIdFromReactFiber(st, albumId);
    if (fiberTid) return { tid: fiberTid, src: "react-fiber", albumId: albumId };

    // 6) Bản đồ metadata thụ động từ pathfinder / api.spotify.com / album tracks (đối chiếu chặt title + artist + albumId + durMs)
    var idxTid = lookupSpTrackIndex(st, albumId);
    if (idxTid) return { tid: idxTid, src: "api-index", albumId: albumId };

    return { tid: "", src: "", albumId: albumId };
  }

  function getVerifiedSpotifyTrackId(st) {
    var synced = isSpotifyWidgetSynced(st);
    spDebug.widgetSynced = synced;
    if (!synced) {
      spDebug.tid = "";
      spDebug.tidSource = "";
      return "";
    }
    var info = getSpotifyTrackIdInfo(st);
    var tid = info.tid;
    if (!tid) {
      spDebug.tid = "";
      spDebug.tidSource = "";
      return "";
    }
    // Trong 2.5s đầu sau khi đổi bài, chặn cứng trackId của bài trước còn sót trên DOM
    if (tid === spPrevTrackId && (Date.now() - lastTrackChangedAt) < 2500) {
      spDebug.tid = "";
      spDebug.tidSource = "blocked-prev";
      return "";
    }
    spDebug.tid = tid;
    spDebug.tidSource = info.src;
    return tid;
  }

  function shouldInspectSpotifyJson(url) {
    if (!url) return false;
    var low = String(url).toLowerCase();
    if (low.indexOf("color-lyrics") >= 0) return false;
    if (low.indexOf("spotify.com") < 0) return false;
    if (low.indexOf("client-event") >= 0 || low.indexOf("gabito") >= 0 ||
        low.indexOf("telemetry") >= 0 || low.indexOf("analytics") >= 0 ||
        low.indexOf("event-sender") >= 0 || low.indexOf("melody") >= 0 ||
        low.indexOf("harmony") >= 0 || low.indexOf("/ads") >= 0 ||
        low.indexOf("metrics") >= 0 || low.indexOf("image") >= 0) return false;
    return low.indexOf("pathfinder") >= 0 ||
           low.indexOf("connect-state") >= 0 ||
           low.indexOf("me/player") >= 0 ||
           low.indexOf("currently-playing") >= 0 ||
           low.indexOf("api.spotify.com/v1/") >= 0 ||
           low.indexOf("spclient.wg.spotify.com/") >= 0;
  }

  var META_SKIP_KEYS = {
    lyrics: 1, images: 1, available_markets: 1, preview_url: 1, dominantColor: 1,
    palette: 1, copyrights: 1, restrictions: 1, external_urls: 1, colors: 1,
    disallows: 1, actions: 1, play_context: 1, next_tracks: 1, prev_tracks: 1,
    coverArt: 1, visualIdentity: 1, sharingInfo: 1
  };

  function ingestSpotifyMetaJson(url, json) {
    if (!json || typeof json !== "object") return;
    var low = String(url || "").toLowerCase();
    var addedAny = false;

    if (low.indexOf("connect-state") >= 0) {
      var ps = (json.player_state && typeof json.player_state === "object")
        ? json.player_state
        : (json.cluster && json.cluster.player_state && typeof json.cluster.player_state === "object"
          ? json.cluster.player_state : null);
      var ct = ps && ps.track ? extractTrackCandidate(ps.track, "") : (json.track ? extractTrackCandidate(json.track, "") : null);
      if (ct) {
        spActiveTrackHint = { tid: ct.tid, title: ct.title, artist: ct.artist, albumId: ct.albumId, durMs: ct.durMs, at: Date.now() };
        addTrackToIndex(ct);
        addedAny = true;
      }
    } else if (low.indexOf("me/player") >= 0 || low.indexOf("currently-playing") >= 0) {
      var pi = json.item ? extractTrackCandidate(json.item, "") : null;
      if (pi) {
        spActiveTrackHint = { tid: pi.tid, title: pi.title, artist: pi.artist, albumId: pi.albumId, durMs: pi.durMs, at: Date.now() };
        addTrackToIndex(pi);
        addedAny = true;
      }
    }

    var fallbackAlb = extractSpotifyAlbumIdFromStr(url);
    var stack = [{ obj: json, depth: 0 }];
    var visited = 0;
    while (stack.length > 0 && visited < 6000) {
      var cur = stack.pop();
      var o = cur.obj;
      if (!o || typeof o !== "object") continue;
      visited++;
      if (!Array.isArray(o)) {
        var c = extractTrackCandidate(o, fallbackAlb);
        if (c && addTrackToIndex(c)) addedAny = true;
      }
      if (cur.depth >= 16) continue;
      if (Array.isArray(o)) {
        for (var i = o.length - 1; i >= 0; i--) {
          if (o[i] && typeof o[i] === "object") stack.push({ obj: o[i], depth: cur.depth + 1 });
        }
      } else {
        for (var k in o) {
          if (!Object.prototype.hasOwnProperty.call(o, k) || META_SKIP_KEYS[k]) continue;
          var v = o[k];
          if (v && typeof v === "object") stack.push({ obj: v, depth: cur.depth + 1 });
        }
      }
    }

    if (addedAny) {
      updateSpDebugView();
      var curSt = readState();
      if (curSt && curSt.playing && isSpotifySettled(Date.now())) {
        var curKey = makeTrackKey(curSt);
        if (curKey && curKey === lastLyricTrackKey && getVerifiedSpotifyTrackId(curSt)) {
          syncSpotifyLyrics(curKey, false, curSt);
        }
      }
    }
  }

  function fetchSpotifyAlbumTracks(albumId, trackKey, offset) {
    if (!albumId || !spOrigFetch || !spReqTemplate || !spReqTemplate.hasAuth) return;
    var now = Date.now();
    if (now < spGlobalAlbumCooldownUntil) return;
    offset = offset || 0;
    var stateKey = albumId + (offset > 0 ? ":" + offset : "");
    var stObj = spAlbumFetchState[stateKey];
    if (stObj) {
      if (stObj.status === "pending" || stObj.status === "done") return;
      var waitMs = (stObj.code === 401 || stObj.code === 403 || stObj.code === 429) ? 300000 : 60000;
      if ((now - stObj.at) < waitMs) return;
    }

    spAlbumFetchState[stateKey] = { status: "pending", at: now, code: 0 };
    var hdrs = { "authorization": spReqTemplate.headers["authorization"], "accept": "application/json" };
    if (spReqTemplate.headers["client-token"]) hdrs["client-token"] = spReqTemplate.headers["client-token"];
    var url = "https://api.spotify.com/v1/albums/" + encodeURIComponent(albumId) + "/tracks?limit=50" + (offset > 0 ? "&offset=" + offset : "");
    spDebug.lastAction = "album-fetch:" + albumId;
    updateSpDebugView();

    spOrigFetch(url, { method: "GET", headers: hdrs }).then(function (resp) {
      if (!resp) {
        spAlbumFetchState[stateKey] = { status: "fail", at: Date.now(), code: 0 };
        spDebug.lastAlbumFetchErr = "no-resp";
        updateSpDebugView();
        return;
      }
      spDebug.lastAlbumFetchStatus = resp.status;
      if (resp.status === 429) {
        spGlobalAlbumCooldownUntil = Date.now() + 180000;
      }
      if (!resp.ok) {
        spAlbumFetchState[stateKey] = { status: "fail", at: Date.now(), code: resp.status };
        spDebug.lastAlbumFetchErr = "http-" + resp.status;
        updateSpDebugView();
        return;
      }
      return resp.json().then(function (json) {
        spAlbumFetchState[stateKey] = { status: "done", at: Date.now(), code: 200 };
        spDebug.lastAlbumFetchErr = "";
        var items = json && Array.isArray(json.items) ? json.items : [];
        for (var i = 0; i < items.length; i++) {
          var cand = extractTrackCandidate(items[i], albumId);
          if (cand) addTrackToIndex(cand);
        }
        updateSpDebugView();

        var curSt = readState();
        if (!curSt || !curSt.playing) return;
        if (trackKey !== lastLyricTrackKey || !isSpotifySettled(Date.now())) return;
        var resolved = getVerifiedSpotifyTrackId(curSt);
        if (resolved) {
          syncSpotifyLyrics(trackKey, false, curSt);
        } else if (offset === 0 && json && json.next && items.length === 50) {
          fetchSpotifyAlbumTracks(albumId, trackKey, 50);
        }
      });
    }).catch(function (err) {
      spAlbumFetchState[stateKey] = { status: "fail", at: Date.now(), code: -1 };
      spDebug.lastAlbumFetchErr = String(err && err.message ? err.message : err);
      updateSpDebugView();
    });
  }

  function isSpotifySettled(now) {
    if (!spPlayStartedAt) return false;
    var base = Math.max(lastTrackChangedAt, spPlayStartedAt);
    return (now - base) >= 450;
  }

  function scheduleSpotifySettleCheck(delayMs) {
    if (spSettleTimer) clearTimeout(spSettleTimer);
    var mySeq = lyricFetchSeq;
    spSettleTimer = setTimeout(function () {
      spSettleTimer = null;
      if (mySeq !== lyricFetchSeq) return;
      push(false);
    }, Math.max(100, delayMs || 500));
  }

  function copySafeSpotifyHeaders(src, out) {
    if (!src) return;
    var allow = {
      "authorization": 1,
      "client-token": 1,
      "app-platform": 1,
      "spotify-app-version": 1,
      "accept": 1,
      "accept-language": 1
    };
    try {
      if (typeof src.forEach === "function" && typeof Headers !== "undefined" && src instanceof Headers) {
        src.forEach(function (v, k) {
          var lk = String(k || "").toLowerCase();
          if (allow[lk] && v) out[lk] = String(v);
        });
      } else if (Array.isArray(src)) {
        for (var i = 0; i < src.length; i++) {
          var pair = src[i];
          if (!pair || pair.length < 2) continue;
          var lk2 = String(pair[0] || "").toLowerCase();
          if (allow[lk2] && pair[1]) out[lk2] = String(pair[1]);
        }
      } else if (typeof src === "object") {
        for (var k in src) {
          if (!Object.prototype.hasOwnProperty.call(src, k)) continue;
          var lk3 = String(k || "").toLowerCase();
          if (allow[lk3] && src[k]) out[lk3] = String(src[k]);
        }
      }
    } catch (_) {}
  }

  function publishSpotifyAuth() {
    try {
      var srcH = (spReqTemplate && spReqTemplate.headers) ? spReqTemplate.headers : {};
      var h = {};
      var keys = ["authorization", "client-token", "app-platform", "spotify-app-version", "accept", "accept-language"];
      for (var i = 0; i < keys.length; i++) {
        var k = keys[i];
        if (srcH[k]) h[k] = String(srcH[k]);
        else if (spAuthHeaders[k]) h[k] = String(spAuthHeaders[k]);
      }
      if (!h.authorization) return;
      var tpl = (spReqTemplate && spReqTemplate.tpl) ? spReqTemplate.tpl : SP_COLOR_TPL;
      var creds = spReqTemplate && spReqTemplate.credentials ? spReqTemplate.credentials : "";
      var sig = tpl + "|" + (h.authorization || "") + "|" + (h["client-token"] || "");
      if (sig === spLastSentAuth) return;
      spLastSentAuth = sig;
      post("spotify-auth", { tpl: tpl, headers: h, credentials: creds, hasAuth: !!h.authorization });
    } catch (_) {}
  }

  function rememberSpotifyAuth(headers) {
    if (!headers) return;
    var changed = false;
    var keys = ["authorization", "client-token", "app-platform", "spotify-app-version", "accept", "accept-language"];
    for (var i = 0; i < keys.length; i++) {
      var k = keys[i];
      if (headers[k] && spAuthHeaders[k] !== headers[k]) {
        spAuthHeaders[k] = headers[k];
        changed = true;
      }
    }
    if (!changed) return;
    if (spReqTemplate) {
      if (!spReqTemplate.headers) spReqTemplate.headers = {};
      if (headers.authorization) spReqTemplate.headers.authorization = headers.authorization;
      if (headers["client-token"]) spReqTemplate.headers["client-token"] = headers["client-token"];
      if (headers["app-platform"]) spReqTemplate.headers["app-platform"] = headers["app-platform"];
      if (headers["spotify-app-version"]) spReqTemplate.headers["spotify-app-version"] = headers["spotify-app-version"];
      spReqTemplate.hasAuth = !!spReqTemplate.headers.authorization;
      spDebug.hasAuth = spReqTemplate.hasAuth;
      spDebug.hasClientToken = !!spReqTemplate.headers["client-token"];
      updateSpDebugView();
    }
    publishSpotifyAuth();
  }

  function saveSpotifyReqTemplate(url, headers, credentials) {
    if (!url) return;
    var tid = extractSpotifyTrackIdFromStr(url);
    if (!tid) return;
    var hasAuth = !!(headers && headers["authorization"]);
    var hasClient = !!(headers && headers["client-token"]);
    var isCookie = credentials === "include";
    if (!hasAuth && !isCookie && !hasClient) return;
    // Không ghi đè template đã có authorization bằng template thiếu authorization
    if (spReqTemplate && spReqTemplate.hasAuth && !hasAuth) return;

    var tpl = url.replace(/\/track\/[a-zA-Z0-9]{10,}/, "/track/{TRACK_ID}");
    if (tpl === url) {
      tpl = url.replace(/spotify(?::|%3a)track(?::|%3a)[a-zA-Z0-9]{10,}/i, function (m) {
        return m.replace(/[a-zA-Z0-9]{10,}$/, "{TRACK_ID}");
      });
    }
    if (tpl.indexOf("{TRACK_ID}") < 0) return;

    var hdrCopy = {};
    copySafeSpotifyHeaders(headers, hdrCopy);
    if (!hdrCopy.authorization && spAuthHeaders.authorization) hdrCopy.authorization = spAuthHeaders.authorization;
    if (!hdrCopy["client-token"] && spAuthHeaders["client-token"]) hdrCopy["client-token"] = spAuthHeaders["client-token"];
    if (!hdrCopy["app-platform"] && spAuthHeaders["app-platform"]) hdrCopy["app-platform"] = spAuthHeaders["app-platform"];
    if (!hdrCopy["spotify-app-version"] && spAuthHeaders["spotify-app-version"]) hdrCopy["spotify-app-version"] = spAuthHeaders["spotify-app-version"];
    spReqTemplate = { tpl: tpl, headers: hdrCopy, credentials: credentials, hasAuth: !!hdrCopy.authorization };
    spDebug.hasTemplate = true;
    spDebug.hasAuth = !!hdrCopy.authorization;
    spDebug.hasClientToken = !!hdrCopy["client-token"];
    publishSpotifyAuth();
    try {
      var uo = new URL(url, location.origin);
      spDebug.tplPath = uo.origin + uo.pathname.replace(tid, "{TRACK_ID}");
    } catch (_) {
      spDebug.tplPath = "saved";
    }
    updateSpDebugView();
  }

  function getSpotifyDomNodes() {
    var nodes = document.querySelectorAll('[data-testid="fullscreen-lyric"]');
    return nodes && nodes.length >= 2 ? nodes : null;
  }

  function getSpotifyDomSig(nodes) {
    var first = "", second = "";
    if (!nodes) return { first: "", second: "" };
    for (var i = 0; i < nodes.length; i++) {
      var t = cleanLyricText(nodes[i].textContent);
      if (!t || t === "♪") continue;
      var n = normLine(t);
      if (n.length < 3) continue;
      if (!first) first = n;
      else { second = n; break; }
    }
    return { first: first, second: second };
  }

  function isSameSpSig(firstA, secondA, firstB, secondB) {
    if (!firstA || !firstB) return false;
    if (firstA !== firstB) return false;
    if (secondA && secondB) return secondA === secondB;
    return firstA.length >= 6;
  }

  function isStaleSpotifyDom(sig) {
    if (!sig || !sig.first) return true;
    return isSameSpSig(sig.first, sig.second, spStaleDomFirst, spStaleDomSecond);
  }

  function claimSpotifyEntry(entry, trackKey) {
    var base = entry.data;
    var cachedObj = {
      hasLyrics: base.hasLyrics,
      synced: base.synced,
      source: base.source,
      lines: base.lines,
      plain: base.plain,
      trackId: entry.trackId || "",
      firstNorm: entry.firstNorm || "",
      secondNorm: entry.secondNorm || ""
    };
    spMetaByTrackKey[trackKey] = {
      trackId: entry.trackId || "",
      firstNorm: entry.firstNorm || "",
      secondNorm: entry.secondNorm || ""
    };
    trimCacheMap(spMetaByTrackKey, 30, 20);
    spStaleDomFirst = "";
    spStaleDomSecond = "";
    lyricCache[trackKey] = cachedObj;
    trimCacheMap(lyricCache, 25, 18);
    if (trackKey === lastLyricTrackKey) sendLyrics(trackKey, cachedObj);
  }

  function parseRgbaBrightness(colorStr) {
    var m = /rgba?\(\s*([\d.]+)\s*,\s*([\d.]+)\s*,\s*([\d.]+)(?:\s*,\s*([\d.]+))?\s*\)/i.exec(colorStr || "");
    if (!m) return 0;
    var r = parseFloat(m[1]), g = parseFloat(m[2]), b = parseFloat(m[3]);
    var a = m[4] !== undefined ? parseFloat(m[4]) : 1;
    // Độ sáng cảm nhận nhân alpha để tìm đúng dòng đang sáng trắng trên nền tối Spotify
    return (0.299 * r + 0.587 * g + 0.114 * b) * a;
  }

  function getSpotifyActiveDomIndex(nodes) {
    var bestIdx = -1, bestScore = -1, secondScore = -1;
    for (var i = 0; i < nodes.length; i++) {
      var txt = cleanLyricText(nodes[i].textContent);
      if (!txt) continue;
      var st = window.getComputedStyle(nodes[i]);
      var score = parseRgbaBrightness(st.color) * parseFloat(st.opacity || "1");
      if (score > bestScore) {
        secondScore = bestScore;
        bestScore = score;
        bestIdx = i;
      } else if (score > secondScore) {
        secondScore = score;
      }
    }
    // Chỉ nhận nếu dòng sáng nổi bật rõ rệt so với dòng kế tiếp
    if (bestIdx >= 0 && bestScore > secondScore + 18) return bestIdx;
    return -1;
  }

  function parseSpotifyLyricsJson(json) {
    var lyr = (json && json.lyrics) ? json.lyrics : json;
    if (!lyr || !Array.isArray(lyr.lines) || lyr.lines.length === 0) {
      try {
        spDebug.lastParseNote = "no-lines:" + (json ? Object.keys(json).slice(0, 6).join(",") : "null");
      } catch (_) {}
      return null;
    }
    var isSynced = String(lyr.syncType || "").toUpperCase() === "LINE_SYNCED";
    var rows = [], plainRows = [], firstNorm = "", secondNorm = "";

    for (var i = 0; i < lyr.lines.length; i++) {
      var item = lyr.lines[i];
      var words = item && item.words ? String(item.words).replace(/[\r\n\t]+/g, " ").trim() : "";
      if (!words) words = "♪";
      if (words !== "♪") {
        var n = normLine(words);
        if (n.length >= 3) {
          if (!firstNorm) firstNorm = n;
          else if (!secondNorm) secondNorm = n;
        }
        plainRows.push(words);
      }
      if (isSynced) {
        var ms = parseInt(item.startTimeMs, 10);
        if (!isNaN(ms) && ms >= 0) {
          var adjMs = Math.max(0, ms + SP_LYRIC_OFFSET_MS);
          rows.push(adjMs + "\t" + words);
        }
      }
    }
    if (rows.length === 0 && plainRows.length === 0) {
      spDebug.lastParseNote = "empty-after-parse";
      return null;
    }

    var parsed = (isSynced && rows.length > 0)
      ? { hasLyrics: true, synced: true, source: "spotify-color", lines: limitText(rows.join("\n"), 16000), plain: "" }
      : { hasLyrics: true, synced: false, source: "spotify-color-plain", lines: "", plain: limitText(plainRows.join("\n"), 14000) };

    spDebug.lastParseNote = (parsed.synced ? "ok-synced:" + rows.length : "ok-plain:" + plainRows.length);
    return { data: parsed, firstNorm: firstNorm, secondNorm: secondNorm };
  }

  function ingestSpotifyLyricsJson(url, json) {
    var tid = extractSpotifyTrackIdFromStr(url);
    spDebug.lastColorTid = tid || "(none)";
    if (!tid) { updateSpDebugView(); return; } // không có trackId trong URL -> bỏ qua, tuyệt đối không đoán

    var res = parseSpotifyLyricsJson(json);
    if (!res) {
      spNoLyrics[tid] = 1;
      trimCacheMap(spNoLyrics, 60, 40);
      updateSpDebugView();
      return;
    }

    delete spNoLyrics[tid];
    delete spFetchFailAt[tid];
    var entry = {
      trackId: tid,
      data: res.data,
      firstNorm: res.firstNorm,
      secondNorm: res.secondNorm,
      at: Date.now()
    };
    spByTrackId[tid] = entry;
    trimCacheMap(spByTrackId, 30, 20);
    updateSpDebugView();

    // Chỉ kích hoạt đồng bộ khi bài đang PHÁT, đã ổn định và trackId khớp tuyệt đối
    var curSt = readState();
    if (!curSt || !curSt.playing || !isSpotifySettled(Date.now())) return;
    var curKey = makeTrackKey(curSt);
    if (!curKey || curKey !== lastLyricTrackKey) return;
    if (getVerifiedSpotifyTrackId(curSt) === tid) {
      syncSpotifyLyrics(curKey, false, curSt);
    }
  }

  function fetchSpotifyLyricsForTrack(tid, trackKey) {
    if (!tid || !spOrigFetch || !spReqTemplate || !spReqTemplate.tpl) return;
    if (spInFlightTid === tid || spNoLyrics[tid]) return;
    var lastFail = spFetchFailAt[tid] || 0;
    if (lastFail > 0 && (Date.now() - lastFail) < 12000) return;

    spInFlightTid = tid;
    spDebug.lastAction = "fetching:" + tid;
    var url = spReqTemplate.tpl.replace("{TRACK_ID}", tid);
    var opts = { method: "GET", headers: spReqTemplate.headers };
    if (spReqTemplate.credentials) opts.credentials = spReqTemplate.credentials;
    updateSpDebugView();

    spOrigFetch(url, opts).then(function (resp) {
      if (spInFlightTid === tid) spInFlightTid = "";
      if (!resp) { spDebug.lastFetchErr = "no-resp"; updateSpDebugView(); return; }
      spDebug.lastFetchStatus = resp.status;
      if (resp.status === 404) {
        spNoLyrics[tid] = 1;
        trimCacheMap(spNoLyrics, 60, 40);
        spDebug.lastAction = "fetch-404:" + tid;
        updateSpDebugView();
        return;
      }
      if (!resp.ok) {
        spFetchFailAt[tid] = Date.now();
        trimCacheMap(spFetchFailAt, 40, 25);
        spDebug.lastAction = "fetch-err:" + resp.status;
        updateSpDebugView();
        return;
      }
      return resp.json().then(function (json) {
        var res = parseSpotifyLyricsJson(json);
        if (!res) {
          spNoLyrics[tid] = 1;
          trimCacheMap(spNoLyrics, 60, 40);
          updateSpDebugView();
          return;
        }
        delete spNoLyrics[tid];
        delete spFetchFailAt[tid];
        var entry = {
          trackId: tid,
          data: res.data,
          firstNorm: res.firstNorm,
          secondNorm: res.secondNorm,
          at: Date.now()
        };
        spByTrackId[tid] = entry;
        trimCacheMap(spByTrackId, 30, 20);
        spDebug.lastFetchErr = "";
        spDebug.lastAction = "fetch-ok:" + tid;
        updateSpDebugView();

        // Chặn ghi đè nếu đã skip sang bài khác lúc chờ response
        var nowSt = readState();
        if (!nowSt || !nowSt.playing) return;
        if (trackKey !== lastLyricTrackKey || !isSpotifySettled(Date.now())) return;
        if (getVerifiedSpotifyTrackId(nowSt) === tid) {
          syncSpotifyLyrics(trackKey, false, nowSt);
        }
      });
    }).catch(function (err) {
      if (spInFlightTid === tid) spInFlightTid = "";
      spFetchFailAt[tid] = Date.now();
      trimCacheMap(spFetchFailAt, 40, 25);
      spDebug.lastFetchErr = String(err && err.message ? err.message : err);
      spDebug.lastAction = "fetch-catch:" + tid;
      updateSpDebugView();
    });
  }

  function installSpotifyHooks() {
    if (!IS_SPOTIFY) return;

    var origFetch = window.fetch;
    if (typeof origFetch === "function") {
      spOrigFetch = origFetch;
      window.fetch = function () {
        var req = arguments[0];
        var init = arguments[1];
        var url = typeof req === "string"
          ? req
          : (req && typeof req.url === "string" ? req.url : (req && typeof req.href === "string" ? req.href : ""));
        var authHdrs = {};
        if (url && url.indexOf("spotify.com") >= 0) {
          if (req && typeof req === "object") copySafeSpotifyHeaders(req.headers, authHdrs);
          if (init && typeof init === "object") copySafeSpotifyHeaders(init.headers, authHdrs);
          rememberSpotifyAuth(authHdrs);
        }
        var isColor = !!(url && url.toLowerCase().indexOf("color-lyrics") >= 0);
        var isMeta = !isColor && shouldInspectSpotifyJson(url);
        var capturedHdrs = null;
        var capturedCreds = undefined;
        if (isColor) {
          spDebug.colorHits++;
          spDebug.lastColorTid = extractSpotifyTrackIdFromStr(url) || "(none)";
          capturedHdrs = {};
          if (req && typeof req === "object") {
            copySafeSpotifyHeaders(req.headers, capturedHdrs);
            if (req.credentials) capturedCreds = req.credentials;
          }
          if (init && typeof init === "object") {
            copySafeSpotifyHeaders(init.headers, capturedHdrs);
            if (init.credentials) capturedCreds = init.credentials;
          }
          updateSpDebugView();
        }
        var p = origFetch.apply(this, arguments);
        if (isColor && p && typeof p.then === "function") {
          p.then(function (resp) {
            try {
              if (!resp) return;
              spDebug.lastColorStatus = resp.status;
              if (resp.ok || resp.status === 404) {
                saveSpotifyReqTemplate(url, capturedHdrs, capturedCreds);
              }
              if (resp.status === 404) {
                var tid404 = extractSpotifyTrackIdFromStr(url);
                if (tid404) { spNoLyrics[tid404] = 1; trimCacheMap(spNoLyrics, 60, 40); }
                updateSpDebugView();
                return;
              }
              if (!resp.ok || typeof resp.clone !== "function") { updateSpDebugView(); return; }
              resp.clone().json().then(function (json) {
                ingestSpotifyLyricsJson(url, json);
              }).catch(function () {});
            } catch (_) {}
          }).catch(function () {});
        } else if (isMeta && p && typeof p.then === "function") {
          p.then(function (resp) {
            try {
              if (!resp || !resp.ok || resp.status === 204 || typeof resp.clone !== "function") return;
              var ct = "";
              try { ct = String((resp.headers && resp.headers.get("content-type")) || "").toLowerCase(); } catch (_) {}
              if (ct && ct.indexOf("json") < 0) return;
              resp.clone().json().then(function (json) {
                try { ingestSpotifyMetaJson(url, json); } catch (_) {}
              }).catch(function () {});
            } catch (_) {}
          }).catch(function () {});
        }
        return p;
      };
    }

    var origOpen = XMLHttpRequest.prototype.open;
    var origSetHeader = XMLHttpRequest.prototype.setRequestHeader;
    var origSend = XMLHttpRequest.prototype.send;
    XMLHttpRequest.prototype.open = function (method, url) {
      try {
        this.__sillUrl = typeof url === "string" ? url : String(url || "");
        this.__sillHeaders = {};
      } catch (_) {}
      return origOpen.apply(this, arguments);
    };
    XMLHttpRequest.prototype.setRequestHeader = function (name, value) {
      try {
        if (this.__sillHeaders) copySafeSpotifyHeaders([[name, value]], this.__sillHeaders);
      } catch (_) {}
      return origSetHeader.apply(this, arguments);
    };
    XMLHttpRequest.prototype.send = function () {
      var xhr = this;
      var xUrl = xhr.__sillUrl || "";
      if (xUrl && xUrl.indexOf("spotify.com") >= 0 && xhr.__sillHeaders) {
        try { rememberSpotifyAuth(xhr.__sillHeaders); } catch (_) {}
      }
      if (xUrl && xUrl.toLowerCase().indexOf("color-lyrics") >= 0 && !xhr.__sillBound) {
        xhr.__sillBound = true;
        spDebug.colorHits++;
        spDebug.lastColorTid = extractSpotifyTrackIdFromStr(xUrl) || "(none)";
        updateSpDebugView();
        xhr.addEventListener("load", function () {
          try {
            if (!xhr.__sillUrl || xhr.__sillUrl.toLowerCase().indexOf("color-lyrics") < 0) return;
            spDebug.lastColorStatus = xhr.status;
            if ((xhr.status >= 200 && xhr.status < 300) || xhr.status === 404) {
              saveSpotifyReqTemplate(xhr.__sillUrl, xhr.__sillHeaders, undefined);
            }
            if (xhr.status === 404) {
              var tid404 = extractSpotifyTrackIdFromStr(xhr.__sillUrl);
              if (tid404) { spNoLyrics[tid404] = 1; trimCacheMap(spNoLyrics, 60, 40); }
              updateSpDebugView();
              return;
            }
            if (xhr.status < 200 || xhr.status >= 300) { updateSpDebugView(); return; }
            var json = null;
            if (xhr.responseType === "json") json = xhr.response;
            else if (typeof xhr.responseText === "string" && xhr.responseText) json = JSON.parse(xhr.responseText);
            if (json) ingestSpotifyLyricsJson(xhr.__sillUrl, json);
          } catch (_) {}
        });
      } else if (xUrl && shouldInspectSpotifyJson(xUrl) && !xhr.__sillBound) {
        xhr.__sillBound = true;
        xhr.addEventListener("load", function () {
          try {
            if (xhr.status < 200 || xhr.status >= 300 || xhr.status === 204) return;
            var ct = "";
            try { ct = String(xhr.getResponseHeader("content-type") || "").toLowerCase(); } catch (_) {}
            if (ct && ct.indexOf("json") < 0 && xhr.responseType !== "json") return;
            var json = null;
            if (xhr.responseType === "json") json = xhr.response;
            else if (typeof xhr.responseText === "string" && xhr.responseText) json = JSON.parse(xhr.responseText);
            if (json) ingestSpotifyMetaJson(xhr.__sillUrl, json);
          } catch (_) {}
        });
      }
      return origSend.apply(this, arguments);
    };
  }

  installSpotifyHooks();

  // ---- YOUTUBE / YOUTUBE MUSIC HELPERS ----
  function findFirstProp(root, predicate, maxNodes) {
    var stack = [root];
    var seen = 0;
    while (stack.length > 0 && seen < maxNodes) {
      var cur = stack.pop();
      seen++;
      if (!cur || typeof cur !== "object") continue;
      var res = predicate(cur);
      if (res !== undefined) return res;
      if (Array.isArray(cur)) {
        for (var i = cur.length - 1; i >= 0; i--) {
          if (cur[i] && typeof cur[i] === "object") stack.push(cur[i]);
        }
      } else {
        for (var k in cur) {
          if (!Object.prototype.hasOwnProperty.call(cur, k)) continue;
          var v = cur[k];
          if (v && typeof v === "object") stack.push(v);
        }
      }
    }
    return undefined;
  }

  function extractYtmBrowseId(nextJson) {
    return findFirstProp(nextJson, function (obj) {
      if (obj.browseEndpoint && typeof obj.browseEndpoint.browseId === "string") {
        var id = obj.browseEndpoint.browseId;
        if (id.indexOf("MPLYt_") === 0) return id;
      }
      if (obj.pageType === "MUSIC_PAGE_TYPE_TRACK_LYRICS" && typeof obj.browseId === "string") {
        return obj.browseId;
      }
      return undefined;
    }, 6000);
  }

  function extractYtmLyrics(browseJson) {
    var timed = findFirstProp(browseJson, function (obj) {
      if (Array.isArray(obj.timedLyricsData) && obj.timedLyricsData.length > 0) return obj.timedLyricsData;
      return undefined;
    }, 5000);

    if (timed) {
      var rows = [];
      for (var i = 0; i < timed.length; i++) {
        var it = timed[i];
        if (!it) continue;
        var text = String(it.lyricLine || "").replace(/[\r\n\t]+/g, " ").trim();
        var startMs = it.cueRange && it.cueRange.startTimeMilliseconds != null
          ? parseInt(it.cueRange.startTimeMilliseconds, 10)
          : NaN;
        if (!text || isNaN(startMs) || startMs < 0) continue;
        rows.push(startMs + "\t" + text);
      }
      if (rows.length > 0) {
        return { hasLyrics: true, synced: true, source: "ytm-web", lines: limitText(rows.join("\n"), 16000), plain: "" };
      }
    }

    var runs = findFirstProp(browseJson, function (obj) {
      if (obj.musicDescriptionShelfRenderer &&
          obj.musicDescriptionShelfRenderer.description &&
          Array.isArray(obj.musicDescriptionShelfRenderer.description.runs)) {
        return obj.musicDescriptionShelfRenderer.description.runs;
      }
      return undefined;
    }, 5000);

    if (runs) {
      var parts = [];
      for (var j = 0; j < runs.length; j++) {
        if (runs[j] && typeof runs[j].text === "string") parts.push(runs[j].text);
      }
      var plain = cleanLyricText(parts.join(""));
      if (plain && !isNoLyricPlaceholder(plain)) {
        return { hasLyrics: true, synced: false, source: "ytm-web-plain", lines: "", plain: limitText(plain, 14000) };
      }
    }

    return { hasLyrics: false, synced: false, source: "", lines: "", plain: "" };
  }

  function ytmPost(endpoint, bodyObj) {
    var yc = getYtCfg();
    var url = endpoint + (yc.key ? ("?key=" + encodeURIComponent(yc.key)) : "");
    var payload = { context: yc.ctx };
    for (var k in bodyObj) {
      if (Object.prototype.hasOwnProperty.call(bodyObj, k)) payload[k] = bodyObj[k];
    }
    return fetch(url, {
      method: "POST",
      credentials: "same-origin",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify(payload)
    }).then(function (r) {
      if (!r.ok) return null;
      return r.json();
    });
  }

  function requestYtmAndroidFallback(trackKey, vid, browseId) {
    if (!vid) return;
    var fk = trackKey + "|" + vid;
    if (ytmFallbackSent[fk]) return;
    ytmFallbackSent[fk] = 1;
    trimCacheMap(ytmFallbackSent, 40, 25);
    var yc = getYtCfg();
    post("ytm-fallback", {
      key: trackKey,
      vid: vid,
      browseId: browseId || "",
      ytKey: yc.key || "",
      ytVer: yc.ver || ""
    });
  }

  function syncSpotifyLyrics(trackKey, trackChanged, st) {
    var now = Date.now();
    var cached = lyricCache[trackKey];
    var widgetSynced = isSpotifyWidgetSynced(st);
    var tid = getVerifiedSpotifyTrackId(st);
    var nodes = getSpotifyDomNodes();
    var domSig = getSpotifyDomSig(nodes);

    spDebug.title = st ? st.title : "";
    spDebug.artist = st ? st.artist : "";
    spDebug.playing = !!(st && st.playing);
    spDebug.settled = isSpotifySettled(now);
    spDebug.prevTid = spPrevTrackId;

    if (tid && (now - lastTrackChangedAt) > 1500) {
      spLastDomTid = tid;
    }

    var validDom = !!(widgetSynced && nodes && !isStaleSpotifyDom(domSig) && domSig.first);
    if (validDom) {
      var probe = cleanLyricText(nodes[0].textContent) + "\n" + cleanLyricText(nodes[1].textContent);
      if (isNoLyricPlaceholder(probe)) validDom = false;
    }
    if (validDom) {
      spLastDomSig = { key: trackKey, first: domSig.first, second: domSig.second };
    }

    // Đối chiếu chéo DOM nếu đang mở khung Lyrics: lệch lời là xóa ngay
    if (cached && validDom && cached.firstNorm &&
        !isSameSpSig(domSig.first, domSig.second, cached.firstNorm, cached.secondNorm)) {
      delete spMetaByTrackKey[trackKey];
      delete lyricCache[trackKey];
      cached = null;
      sendLyrics(trackKey, { hasLyrics: false, synced: false, source: "spotify-clear", lines: "", plain: "" });
    }

    // Nếu đã có lời synced chuẩn cho bài hiện tại thì giữ nguyên (kể cả khi user bấm Pause)
    if (cached && cached.synced) {
      spDebug.lastAction = "cached-synced:" + (cached.trackId || tid);
      updateSpDebugView();
      if (trackChanged) sendLyrics(trackKey, cached);
      else if ((now - lastLyricSentAt) >= 5000) sendLyrics(trackKey, cached, true);
      return;
    }

    if (cached && cached.hasLyrics) {
      if (trackChanged) sendLyrics(trackKey, cached);
      else if ((now - lastLyricSentAt) >= 5000) sendLyrics(trackKey, cached, true);
    }

    // Chỉ bắt đầu quét/gán lời MỚI sau khi nhạc thực sự ĐANG PHÁT
    if (!st || !st.playing) {
      if (!cached || !cached.hasLyrics) spPlayStartedAt = 0;
      spDebug.lastAction = "wait-playing";
      updateSpDebugView();
      return;
    }
    if (!spPlayStartedAt) {
      spPlayStartedAt = now;
      spDebug.lastAction = "wait-settle-start";
      updateSpDebugView();
      scheduleSpotifySettleCheck(500);
      return;
    }
    if (!isSpotifySettled(now)) {
      spDebug.lastAction = "wait-settle";
      updateSpDebugView();
      return;
    }

    // 1) Đã xác nhận đúng trackId của bài đang phát
    if (tid) {
      var entry = spByTrackId[tid];
      if (entry) {
        if (!validDom || isSameSpSig(domSig.first, domSig.second, entry.firstNorm, entry.secondNorm)) {
          spDebug.lastAction = "claimed-cache:" + tid;
          updateSpDebugView();
          claimSpotifyEntry(entry, trackKey);
          return;
        }
      } else if (spNoLyrics[tid]) {
        spDebug.lastAction = "known-no-lyrics:" + tid;
        updateSpDebugView();
      } else if (!spReqTemplate || !spReqTemplate.tpl) {
        spDebug.lastAction = "no-req-template:" + tid;
        updateSpDebugView();
      } else {
        // Chưa có trong cache theo đúng trackId -> chủ động gọi color-lyrics cho đúng bài này
        fetchSpotifyLyricsForTrack(tid, trackKey);
      }
    } else if (widgetSynced && spDebug.albumId && spReqTemplate && spReqTemplate.hasAuth) {
      // Widget chỉ có /album/<id> và Fiber/index chưa có bài -> gọi API lấy danh sách track của đúng album để đối chiếu chặt title + artist + duration
      fetchSpotifyAlbumTracks(spDebug.albumId, trackKey, 0);
    } else {
      spDebug.lastAction = widgetSynced ? "no-track-id" : "widget-not-synced";
      updateSpDebugView();
    }

    // 2) Fallback: đọc trực tiếp từ khung Lyrics fullscreen khi DOM đã đồng bộ & không phải lời bài cũ
    if (validDom && nodes) {
      var out = [];
      var filteredNodes = [];
      for (var j = 0; j < nodes.length; j++) {
        var line = cleanLyricText(nodes[j].textContent);
        if (line && line !== "♪") {
          out.push(line);
          filteredNodes.push(nodes[j]);
        }
      }
      if (out.length >= 2) {
        var joined = out.join("\n");
        if (!isNoLyricPlaceholder(joined)) {
          var activeIdx = getSpotifyActiveDomIndex(filteredNodes);
          if (!cached || !cached.hasLyrics || trackChanged) {
            var domData = {
              hasLyrics: true, synced: false, source: "spotify-dom",
              lines: "", plain: limitText(joined, 14000), activeIdx: activeIdx,
              trackId: tid || "", firstNorm: domSig.first, secondNorm: domSig.second
            };
            lyricCache[trackKey] = domData;
            trimCacheMap(lyricCache, 25, 18);
            spMetaByTrackKey[trackKey] = { trackId: tid || "", firstNorm: domSig.first, secondNorm: domSig.second };
            trimCacheMap(spMetaByTrackKey, 30, 20);
            spStaleDomFirst = "";
            spStaleDomSecond = "";
            sendLyrics(trackKey, domData);
          } else if (activeIdx !== lastLyricActiveIdx && activeIdx >= 0) {
            lastLyricActiveIdx = activeIdx;
            post("lyrics-idx", { key: trackKey, activeIdx: activeIdx });
          }
        }
      }
    }
  }

  function syncLyrics(st) {
    var trackKey = makeTrackKey(st);
    if (!trackKey) return;
    var now = Date.now();
    var trackChanged = (trackKey !== lastLyricTrackKey);

    if (trackChanged) {
      if (IS_SPOTIFY && lastLyricTrackKey) {
        var prevMeta = spMetaByTrackKey[lastLyricTrackKey];
        spPrevTrackKey = lastLyricTrackKey;
        spPrevTrackId = (prevMeta && prevMeta.trackId) ? prevMeta.trackId : (spLastDomTid || "");
        spLastDomTid = "";
        if (prevMeta && prevMeta.firstNorm) {
          spStaleDomFirst = prevMeta.firstNorm;
          spStaleDomSecond = prevMeta.secondNorm || "";
        } else if (spLastDomSig.key === lastLyricTrackKey && spLastDomSig.first) {
          spStaleDomFirst = spLastDomSig.first;
          spStaleDomSecond = spLastDomSig.second || "";
        } else {
          spStaleDomFirst = "";
          spStaleDomSecond = "";
        }
      }
      if (IS_SPOTIFY) {
        delete lyricCache[trackKey];
        spPlayStartedAt = (st && st.playing) ? now : 0;
        if (spSettleTimer) { clearTimeout(spSettleTimer); spSettleTimer = null; }
      }
      lastLyricTrackKey = trackKey;
      lastLyricSentHash = "";
      lastLyricSentAt = 0;
      lastLyricActiveIdx = -1;
      lastLyricAttemptAt = 0;
      lastTrackChangedAt = now;
      lyricFetchSeq++;
      lyricInFlight = false;
      if (IS_SPOTIFY) {
        sendLyrics(trackKey, { hasLyrics: false, synced: false, source: "spotify-clear", lines: "", plain: "" });
        if (st && st.playing) scheduleSpotifySettleCheck(500);
      } else if (!lyricCache[trackKey]) {
        sendLyrics(trackKey, { hasLyrics: false, synced: false, source: "", lines: "", plain: "" });
      }
    }

    if (IS_SPOTIFY) {
      syncSpotifyLyrics(trackKey, trackChanged, st);
      return;
    }

    if (IS_YT) {
      // YouTube thường: nhờ BrowserBridge.cs hỏi music.youtube.com/youtubei (next -> browse ANDROID_MUSIC)
      if (st.vid) requestYtmAndroidFallback(trackKey, st.vid, "");
      return;
    }

    if (!IS_YTM) return;

    var cached = lyricCache[trackKey];
    if (cached && cached.synced) {
      if (trackChanged) sendLyrics(trackKey, cached);
      else if ((now - lastLyricSentAt) >= 5000) sendLyrics(trackKey, cached, true);
      return;
    }

    if (cached && cached.hasLyrics) {
      if (trackChanged) sendLyrics(trackKey, cached);
      else if ((now - lastLyricSentAt) >= 5000) sendLyrics(trackKey, cached, true);
    }

    // Ưu tiên gọi same-origin youtubei/v1/next -> browse để lấy cookie + browseId + (nếu có) timedLyricsData
    if (st.vid && !lyricInFlight && (!cached || (!cached.synced && !cached.attemptedWeb)) && (now - lastLyricAttemptAt) >= 2200) {
      lastLyricAttemptAt = now;
      lyricInFlight = true;
      var seq = ++lyricFetchSeq;
      var vid = st.vid;

      ytmPost("/youtubei/v1/next", { videoId: vid }).then(function (nextJson) {
        if (seq !== lyricFetchSeq || !nextJson) return null;
        var browseId = extractYtmBrowseId(nextJson);
        if (!browseId) return { browseId: "", res: { hasLyrics: false, synced: false, source: "", lines: "", plain: "" } };
        return ytmPost("/youtubei/v1/browse", { browseId: browseId }).then(function (browseJson) {
          if (seq !== lyricFetchSeq || !browseJson) return null;
          return { browseId: browseId, res: extractYtmLyrics(browseJson) };
        });
      }).then(function (pack) {
        if (seq !== lyricFetchSeq) return;
        lyricInFlight = false;
        if (!pack) {
          requestYtmAndroidFallback(trackKey, vid, "");
          return;
        }
        var curSt = readState();
        if (!curSt || makeTrackKey(curSt) !== trackKey) return;

        var res = pack.res;
        res.attemptedWeb = true;
        lyricCache[trackKey] = res;
        trimCacheMap(lyricCache, 25, 18);

        if (res.hasLyrics) sendLyrics(trackKey, res);

        // Nếu WEB_REMIX chưa trả timedLyricsData (chỉ ra plain hoặc rỗng) -> nhờ Sill.exe gọi ANDROID_MUSIC/LRCLIB để lấy lời chạy theo giờ!
        if (!res.synced) requestYtmAndroidFallback(trackKey, vid, pack.browseId || "");
      }).catch(function () {
        if (seq === lyricFetchSeq) {
          lyricInFlight = false;
          requestYtmAndroidFallback(trackKey, vid, "");
        }
      });
    }
  }

  function push(force) {
    var st = readState();
    var now = Date.now();
    if (!st) {
      if (hadActive) {
        // Tránh gửi "close" khi đổi bài làm title trống thoáng qua (gây nháy về SMTC Edge)
        if (lastValidAt > 0 && (now - lastValidAt) < 3000) return;
        hadActive = false;
        lastValidAt = 0;
        lastKey = "";
        lastSent = now;
        lastLyricTrackKey = "";
        lastLyricSentHash = "";
        lastLyricSentAt = 0;
        lastLyricActiveIdx = -1;
        spPlayStartedAt = 0;
        if (spSettleTimer) { clearTimeout(spSettleTimer); spSettleTimer = null; }
        lyricFetchSeq++;
        lyricInFlight = false;
        post("close");
      }
      return;
    }

    hadActive = true;
    lastValidAt = now;
    var key = st.title + "\n" + st.artist + "\n" + st.art + "\n" + (st.playing ? 1 : 0) + "\n" + (st.vid || "");
    var interval = st.playing ? 1000 : 1800;
    if (force || key !== lastKey || (now - lastSent) >= interval) {
      lastKey = key;
      lastSent = now;
      post("media", st);
    }
    syncLyrics(st);
  }

  function clickFirst(sels) {
    for (var i = 0; i < sels.length; i++) {
      var btn = document.querySelector(sels[i]);
      if (btn && !btn.disabled && btn.getAttribute("aria-disabled") !== "true") {
        btn.click();
        return true;
      }
    }
    return false;
  }

  window.addEventListener("message", function (e) {
    if (e.source !== window || e.origin !== location.origin || !e.data || e.data.__sill !== "cmd") return;
    var act = e.data.action;
    if (act === "toggle") {
      if (!clickFirst([
        '[data-testid="control-button-playpause"]',
        "ytmusic-player-bar #play-pause-button",
        "#play-pause-button",
        ".ytp-play-button",
        ".playControls__play"
      ])) {
        var el = findMedia();
        if (el) {
          if (el.paused) {
            var pr = el.play();
            if (pr && pr.catch) pr.catch(function () {});
          } else {
            el.pause();
          }
        }
      }
    } else if (act === "prev") {
      clickFirst([
        '[data-testid="control-button-skip-back"]',
        "ytmusic-player-bar .previous-button",
        ".previous-button",
        ".ytp-prev-button",
        ".skipControl__previous"
      ]);
    } else if (act === "next") {
      clickFirst([
        '[data-testid="control-button-skip-forward"]',
        "ytmusic-player-bar .next-button",
        ".next-button",
        ".ytp-next-button",
        ".skipControl__next"
      ]);
    }
    setTimeout(function () { push(true); }, 220);
  });

  function start() {
    if (started) return;
    started = true;
    setInterval(function () { push(false); }, 1000);
    document.addEventListener("play", function () { push(true); }, true);
    document.addEventListener("pause", function () { push(true); }, true);
    document.addEventListener("emptied", function () { setTimeout(function () { push(true); }, 150); }, true);
    document.addEventListener("seeked", function () { push(true); }, true);
    window.addEventListener("pagehide", function () {
      if (hadActive) {
        hadActive = false;
        post("close");
      }
    });
    push(true);
  }

  if (document.readyState === "loading") {
    document.addEventListener("DOMContentLoaded", start);
  } else {
    start();
  }
})();
