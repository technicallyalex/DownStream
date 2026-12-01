"use strict";

if (typeof importScripts === "function" && typeof inspectPlayers === "undefined")
  importScripts("detection.js", "updates.js");

const api = globalThis.browser ?? chrome;
const host = "com.streamdock.downloader";
const themeDocument = "theme.html";
const sites = { origins: ["http://*/*", "https://*/*"] };
const observed = new Map();
const requestReferrers = new Map();
const mediaRequests = { urls: ["http://*/*", "https://*/*"], types: ["media", "xmlhttprequest", "other"] };
const downloadSources = new Map();
const refreshing = new Set();
const pending = new Map();
const ready = api.storage.session.get(null).then(values => {
  for (const [key, entries] of Object.entries(values)) {
    if (key.startsWith("sources:") && Array.isArray(entries))
      observed.set(Number(key.slice(8)), entries);
  }
}).catch(() => {});
let nativePort;
let sequence = 0;

function local(action, fields = {}) {
  if (!nativePort) {
    const port = api.runtime.connectNative(host);
    nativePort = port;
    port.onMessage.addListener(message => {
      if (message.type === "jobs") {
        api.runtime.sendMessage(message).catch(() => {});
        return;
      }
      const request = pending.get(message.id);
      if (!request)
        return;
      clearTimeout(request.timeout);
      pending.delete(message.id);
      if (message.error)
        request.reject(Object.assign(new Error(message.error), { failure: message.failure }));
      else
        request.resolve(message.result);
    });
    port.onDisconnect.addListener(() => {
      if (nativePort !== port)
        return;
      nativePort = undefined;
      downloadSources.clear();
      const detail = port.error?.message ?? api.runtime.lastError?.message;
      const reason = "Windows companion disconnected. Check that the installer registered this browser."
        + (detail ? " " + detail : "");
      for (const request of pending.values()) {
        clearTimeout(request.timeout);
        request.reject(new Error(reason));
      }
      pending.clear();
      api.runtime.sendMessage({ type: "host-offline", reason }).catch(() => {});
    });
  }
  return new Promise((resolve, reject) => {
    const id = String(++sequence);
    const timeout = setTimeout(() => {
      pending.delete(id);
      reject(new Error("The Windows companion took too long to respond."));
    }, action === "update-install" ? 120000 : action === "probe" ? 52000 : 10000);
    pending.set(id, { resolve, reject, timeout });
    try {
      nativePort.postMessage({ ...fields, id, action });
    } catch (error) {
      pending.delete(id);
      clearTimeout(timeout);
      reject(error);
    }
  });
}

function rememberReferrer(details) {
  requestReferrers.delete(details.requestId);
  if (details.tabId < 0 || details.incognito)
    return;
  const value = sourceUrl(details.requestHeaders?.find(header => header.name.toLowerCase() === "referer")?.value);
  if (!value)
    return;
  const referrer = new URL(value);
  referrer.search = "";
  referrer.hash = "";
  requestReferrers.set(details.requestId, {
    referrer: referrer.href, tabId: details.tabId, frameId: details.frameId,
    url: details.url, time: details.timeStamp
  });
  if (requestReferrers.size > 256)
    requestReferrers.delete(requestReferrers.keys().next().value);
}

async function rememberMedia(details) {
  const request = requestReferrers.get(details.requestId);
  requestReferrers.delete(details.requestId);
  if (details.tabId < 0 || details.incognito || details.statusCode < 200 || details.statusCode >= 300)
    return;
  const url = sourceUrl(details.url);
  if (!url)
    return;
  const headers = details.responseHeaders ?? [];
  const type = mediaContentType(headers);
  const detectedKind = mediaKind(url, headers);
  const segment = /\.(m4s|ts|cmfv|cmfa|isma|ismv|aac)$/i.test(new URL(url).pathname) ||
    /^(video\/mp2t|(?:video|audio)\/iso\.segment)$/.test(type);
  const kind = detectedKind ?? (!segment && details.type === "media" &&
    (!type || type === "application/octet-stream") ? "Media" : null);
  if (!kind)
    return;
  await ready;
  const items = observed.get(details.tabId) ?? [];
  const referrer = request?.url === details.url && request.tabId === details.tabId &&
    request.frameId === details.frameId && details.timeStamp - request.time <= 120000 ? request.referrer : undefined;
  const progressive = kind === "Media" && (type.startsWith("video/") || details.type === "media");
  const entries = [{ url, kind, frameId: details.frameId, documentId: details.documentId, progressive, referrer },
    ...items.filter(item => item.url !== url || item.frameId !== details.frameId)].slice(0, 30);
  observed.set(details.tabId, entries);
  await api.storage.session.set({ ["sources:" + details.tabId]: entries });
}

const requestHeaderOptions = api.runtime.getManifest().background?.service_worker
  ? ["requestHeaders", "extraHeaders"] : ["requestHeaders"];
api.webRequest.onSendHeaders.addListener(rememberReferrer, mediaRequests, requestHeaderOptions);
api.webRequest.onHeadersReceived.addListener(
  details => { rememberMedia(details).catch(() => {}); },
  mediaRequests,
  ["responseHeaders"]
);

async function clearTab(id) {
  await ready;
  for (const [requestId, request] of requestReferrers)
    if (request.tabId === id) requestReferrers.delete(requestId);
  observed.delete(id);
  await api.storage.session.remove("sources:" + id);
}

api.tabs.onRemoved.addListener(id => { clearTab(id).catch(() => {}); });
api.tabs.onUpdated.addListener((id, change) => {
  if (change.status === "loading" || ("url" in change && !("status" in change)))
    clearTab(id).catch(() => {});
});
api.permissions.onRemoved.addListener(() => {
  api.permissions.contains(sites).then(async allowed => {
    if (allowed)
      return;
    await ready;
    requestReferrers.clear();
    const keys = [...observed.keys()].map(id => "sources:" + id);
    observed.clear();
    if (keys.length)
      await api.storage.session.remove(keys);
  }).catch(() => {});
});

async function scan(tabId, pageUrl, title) {
  const page = sourceUrl(pageUrl);
  const network = await api.permissions.contains(sites);
  if (!page)
    return { candidates: [], network };
  await ready;
  const target = network ? { tabId, allFrames: true } : { tabId };
  let frames = await api.scripting.executeScript({ target, func: inspectPlayers }).catch(() => null);
  if (!frames && network)
    frames = await api.scripting.executeScript({ target: { tabId }, func: inspectPlayers }).catch(() => null);
  const main = frames?.find(frame => frame.frameId === 0)?.result;
  const youtube = youtubeVideo(page, main, title);
  if (youtube)
    return { candidates: [{ url: page, label: "Current page", mediaKey: "youtube:" + youtubeVideoId(page), ...youtube }], network };

  const observations = network ? observed.get(tabId) ?? [] : [];
  const candidates = new Map();
  function add(value, label, preview = null, videoTitle = "", mediaKey = null, group = mediaKey, direct = false) {
    const url = sourceUrl(value);
    if (!url)
      return;
    const candidate = candidates.get(url);
    const kind = mediaKind(url);
    const original = direct && kind !== "HLS" && kind !== "DASH" &&
      !observations.some(item => item.url === url && (item.kind === "HLS" || item.kind === "DASH"));
    if (!candidate) {
      candidates.set(url, { url, label, title: videoTitle, preview, mediaKey, group, original });
    } else {
      candidate.preview ||= preview;
      candidate.original ||= original;
    }
  }

  const videos = (frames ?? []).flatMap(frame => (frame.result?.videos ?? []).map(video => ({
    ...video, title: video.title || (frame.frameId !== 0 ? frame.result.title : ""),
    group: frame.result.videos.length === 1 ? "frame:" + frame.frameId : null
  })));
  const mainVideos = main?.videos ?? [];
  const pagePoster = sourceUrl(main?.pagePoster);
  const pageVideo = sourceUrl(main?.pageVideo);
  const redditKey = main?.reddit ? "reddit:" + main.reddit.mediaId : null;
  if (main?.reddit) {
    const preview = videoPreview(main.reddit) || (pagePoster ? { url: pagePoster, label: "Page thumbnail" } : null);
    for (const stream of main.reddit.streams) {
      const url = sourceUrl(stream);
      const kind = url && mediaKind(url);
      if ((kind === "DASH" || kind === "HLS") && new URL(url).origin === "https://v.redd.it")
        add(url, "Reddit video (" + kind + ")", preview, title, redditKey);
    }
  }
  videos.filter(video => video.playing).forEach(video => add(video.url, "Now playing", videoPreview(video), video.title, null, video.group, true));
  if (/^(video\/|(?:application|audio)\/(?:vnd\.apple\.mpegurl|x-mpegurl|mpegurl|dash\+xml)$)/i.test(main?.contentType ?? ""))
    add(page, "Direct video", null, title, null, null, /^video\//i.test(main.contentType));
  videos.filter(video => !video.playing).forEach(video => add(video.url, "Video player", videoPreview(video), video.title, null, video.group, true));
  for (const frame of frames ?? []) {
    const players = frame.result?.videos ?? [];
    if (players.length !== 1)
      continue;
    const [player] = players;
    const preview = videoPreview(player);
    const group = "frame:" + frame.frameId;
    if (player.url?.startsWith("blob:")) {
      const manifests = new Map();
      for (const value of frame.result.manifests ?? []) {
        const url = sourceUrl(value);
        if (url) manifests.set(url, mediaKind(url));
      }
      const captured = observations.filter(item => item.frameId === frame.frameId &&
        (!item.documentId || !frame.documentId || item.documentId === frame.documentId));
      for (const { url, kind } of captured)
        if (kind === "HLS" || kind === "DASH") manifests.set(url, kind);
      const sources = [...manifests].filter(([, kind]) => kind === "HLS" || kind === "DASH");
      const [first] = sources;
      const directory = first && mediaDirectory(first[0]);
      if (sources.length === 1 || (directory && sources.every(([url]) => mediaDirectory(url) === directory))) {
        for (const [url, kind] of sources)
          add(url, kind + " detected", preview, player.title, null, group);
      }
      if (!sources.length) {
        const resources = new Set((frame.result.progressiveResources ?? []).map(sourceUrl));
        const progressive = captured.filter(item => item.progressive && resources.has(item.url));
        if (progressive.length === 1)
          add(progressive[0].url, "Direct video detected", preview, player.title, null, group, true);
      }
    }
    if (network && frame.frameId !== 0)
      add(frame.result.url, "Embedded player", preview, frame.result.title, null, group);
  }
  const pagePreview = (mainVideos.length === 1 && videoPreview(mainVideos[0])) ||
    (pagePoster ? { url: pagePoster, label: "Page thumbnail" } : null);
  const pageGroup = redditKey || (mainVideos.length === 1 && (!pageVideo || pageVideo === sourceUrl(mainVideos[0].url))
    ? "frame:0" : mainVideos.length === 0 && pageVideo ? "page-video" : null);
  if (pageVideo && mediaKind(pageVideo))
    add(pageVideo, "Page video", pagePreview, title, null, pageGroup, mediaKind(pageVideo) === "Media");
  if (redditKey || mainVideos.length === 1 || pageVideo)
    add(page, "Current page", pagePreview, title, redditKey, pageGroup);
  const entries = [...candidates.values()];
  return { candidates: entries.map(({ group, ...candidate }) => ({
    ...candidate,
    alternateUrl: group ? entries.find(other => other.group === group && other.url !== candidate.url)?.url : undefined
  })), network };
}

async function readSiteCookies(url, tabId) {
  if (!Number.isInteger(tabId) || !api.cookies?.getAll)
    return [];
  const tab = await api.tabs.get(tabId).catch(() => null);
  const scope = tab?.active && cookieScope(url, tab.url);
  if (!scope)
    return [];
  const settings = await api.storage.local.get(["browserCookies", scope.legacyKey]);
  if ((settings.browserCookies ?? settings[scope.legacyKey]) !== true ||
      !(await api.permissions.contains(scope.access)))
    return [];
  const stores = await api.cookies.getAllCookieStores();
  const store = stores.find(item => item.tabIds.includes(tabId));
  if (!store)
    return [];
  const cookies = await api.cookies.getAll({ url, storeId: store.id });
  return cookies.filter(item => !item.partitionKey && !item.firstPartyDomain)
    .map(({ domain, path, name, value, hostOnly, httpOnly, expirationDate }) =>
      ({ domain, path, name, value, secure: true, hostOnly, httpOnly, expires: Math.floor(expirationDate ?? 0) }));
}

async function mediaRequest(action, message) {
  const fields = { url: sourceUrl(message.url), title: message.title, choice: message.choice };
  if (!fields.url)
    throw new Error("Rescan the tab to select a video source.");
  const page = sourceUrl(message.pageUrl);
  if (page) {
    const tab = await api.tabs.get(message.tabId).catch(() => null);
    if (!tab?.active || sourceUrl(tab.url) !== page)
      throw new Error("The page changed. Rescan the tab before downloading.");
  }
  if (message.refresh === true)
    fields.refresh = true;
  if (action === "download" && message.generic === true && /^(?:format|video):/.test(fields.choice))
    fields.generic = true;
  const cookies = await readSiteCookies(fields.url, message.tabId);
  if (cookies.length) {
    fields.cookies = cookies;
  }
  const alternate = sourceUrl(message.alternateUrl);
  if (page && alternate && alternate !== fields.url && fields.choice !== "original" &&
      (action === "probe" || !/^(?:format|video):/.test(fields.choice))) {
    fields.alternate = { url: alternate };
    const alternateCookies = await readSiteCookies(alternate, message.tabId);
    if (alternateCookies.length)
      fields.alternate.cookies = alternateCookies;
  }
  if (page && await api.permissions.contains(sites)) {
    await ready;
    for (const source of [fields, fields.alternate].filter(Boolean)) {
      const referrers = new Set((observed.get(message.tabId) ?? [])
        .filter(item => item.url === source.url && item.referrer).map(item => item.referrer));
      if (referrers.size === 1) [source.referrer] = referrers;
    }
  }
  if (new TextEncoder().encode(JSON.stringify(fields)).length > 120000)
    throw new Error("This site has too much session data to pass to the downloader.");
  const result = await local(action, fields);
  if (action === "download" && page) {
    downloadSources.set(result.id, {
      url: fields.url, choice: fields.choice, title: fields.title,
      tabId: message.tabId, pageUrl: page, mediaKey: message.mediaKey
    });
    if (downloadSources.size > 20)
      downloadSources.delete(downloadSources.keys().next().value);
  }
  return result;
}

async function refreshDownload(jobId) {
  const previous = downloadSources.get(jobId);
  if (!previous)
    throw new Error("Reopen the video page and rescan to start a fresh download.");
  if (refreshing.has(jobId))
    throw new Error("This source is already being refreshed.");
  refreshing.add(jobId);
  try {
    const tab = await api.tabs.get(previous.tabId).catch(() => null);
    if (!tab?.active || sourceUrl(tab.url) !== previous.pageUrl)
      throw new Error("Return to the original video tab and retry.");
    const result = await scan(previous.tabId, tab.url, tab.title);
    const matches = result.candidates.filter(candidate => (previous.choice !== "original" || candidate.original) &&
      sourceIdentity(candidate) === sourceIdentity(previous));
    // Prefer newly detected equivalents. A stable page or playlist can also be fetched again.
    const source = matches.find(candidate => candidate.url !== previous.url) ?? matches[0];
    if (!source)
      throw new Error("The video source could not be refreshed. Restart playback and rescan the tab.");
    const request = { ...previous, ...source, refresh: true };
    if (/^(?:format|video):/.test(previous.choice)) {
      const probe = await mediaRequest("probe", request);
      return { ...result, url: probe.url ?? source.url, tabId: previous.tabId, pageUrl: previous.pageUrl,
        generic: probe.generic, formats: probe.formats };
    }
    await mediaRequest("download", request);
    return {};
  } finally {
    refreshing.delete(jobId);
  }
}

api.runtime.onMessage.addListener((message, sender, respond) => {
  if (sender.id === api.runtime.id && sender.url === api.runtime.getURL(themeDocument) &&
      message?.action === "toolbar-theme" && typeof message.dark === "boolean") {
    api.storage.session.set({ toolbarDark: message.dark }).then(refreshToolbarIcon)
      .then(() => respond(true), () => respond(false));
    return true;
  }
  if (sender.id !== api.runtime.id || sender.url !== api.runtime.getURL("popup.html"))
    return false;
  const action = message?.action;
  let result;
  if (action === "scan")
    result = scan(message.tabId, message.pageUrl, message.title);
  else if (action === "probe" || action === "download")
    result = mediaRequest(action, message);
  else if (action === "refresh-download")
    result = refreshDownload(message.jobId);
  else if (action === "update-check")
    result = checkForUpdates();
  else if (action === "update-feed")
    result = local(action, { source: message.source }).then(async source => {
      await api.storage.local.remove("updateResult");
      await updateBadge(null).catch(() => {});
      return source;
    });
  else if (action === "update-install")
    result = local(action, { currentVersion: version(), version: message.version, sha256: message.sha256,
      browser: typeof window === "undefined" ? "chromium" : "firefox" }).then(update => {
      if (typeof window !== "undefined")
        setTimeout(() => api.runtime.reload(), 350);
      return update;
    });
  else if (["status", "cancel", "open-folder", "play-download", "show-download", "show-installer"].includes(action))
    result = local(action, message);
  else
    return false;
  result.then(value => respond({ value }), error => respond({ error: error.message, failure: error.failure }));
  return true;
});

const browserTheme = typeof matchMedia === "function" ? matchMedia("(prefers-color-scheme: dark)") : null;
async function refreshToolbarIcon() {
  const { appearance } = await api.storage.local.get("appearance");
  const dark = appearance === "light" ? false : appearance === "dark" ? true :
    browserTheme?.matches ?? (await api.storage.session.get("toolbarDark")).toolbarDark ?? true;
  const prefix = dark ? "icon-" : "icon-amber-";
  await api.action.setIcon({ path: { 16: prefix + "16.png", 32: prefix + "32.png" } });
}

async function watchToolbarTheme() {
  if (!api.offscreen?.createDocument)
    return;
  const url = api.runtime.getURL(themeDocument);
  const contexts = api.runtime.getContexts
    ? await api.runtime.getContexts({ contextTypes: ["OFFSCREEN_DOCUMENT"], documentUrls: [url] })
    : (await self.clients.matchAll()).filter(client => client.url === url);
  if (!contexts.length)
    await api.offscreen.createDocument({ url: themeDocument, reasons: ["MATCH_MEDIA"],
      justification: "Match the toolbar icon to the browser's light or dark appearance." });
}

watchToolbarTheme().catch(error => console.warn("DownStream could not watch the toolbar theme.", error));
api.storage.onChanged.addListener((changes, area) => {
  if (area === "local" && changes.appearance)
    refreshToolbarIcon().catch(() => {});
});
browserTheme?.addEventListener("change", () => refreshToolbarIcon().catch(() => {}));
refreshToolbarIcon().catch(() => {});
watchForUpdates();
