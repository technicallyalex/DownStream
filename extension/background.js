"use strict";

if (typeof importScripts === "function" && typeof inspectPlayers === "undefined")
  importScripts("detection.js", "updates.js");

const api = globalThis.browser ?? chrome;
const host = "com.streamdock.downloader";
const themeDocument = "theme.html";
const sites = { origins: ["http://*/*", "https://*/*"] };
const observed = new Map();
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
        request.reject(new Error(message.error));
      else
        request.resolve(message.result);
    });
    port.onDisconnect.addListener(() => {
      if (nativePort !== port)
        return;
      nativePort = undefined;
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

async function rememberMedia(details) {
  if (details.tabId < 0 || details.incognito || details.statusCode >= 400)
    return;
  const url = sourceUrl(details.url);
  if (!url)
    return;
  const kind = mediaKind(url, details.responseHeaders);
  if (!kind)
    return;
  await ready;
  const items = observed.get(details.tabId) ?? [];
  if (items.some(item => item.url === url))
    return;
  const entries = [{ url, kind }, ...items].slice(0, 30);
  observed.set(details.tabId, entries);
  await api.storage.session.set({ ["sources:" + details.tabId]: entries });
}

api.webRequest.onHeadersReceived.addListener(
  details => { rememberMedia(details).catch(() => {}); },
  { urls: ["http://*/*", "https://*/*"], types: ["media", "xmlhttprequest", "other"] },
  ["responseHeaders"]
);

async function clearTab(id) {
  await ready;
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
    return { candidates: [{ url: page, label: "Current page", ...youtube }], network };

  const candidates = new Map();
  function add(value, label, preview = null, videoTitle = "") {
    const url = sourceUrl(value);
    if (!url)
      return;
    const candidate = candidates.get(url);
    if (!candidate)
      candidates.set(url, { url, label, title: videoTitle, preview });
    else if (!candidate.preview)
      candidate.preview = preview;
  }

  const videos = (frames ?? []).flatMap(frame => (frame.result?.videos ?? []).map(video => ({
    ...video, title: video.title || (frame.frameId !== 0 ? frame.result.title : "")
  })));
  const mainVideos = main?.videos ?? [];
  const pagePoster = sourceUrl(main?.pagePoster);
  if (main?.reddit) {
    const preview = videoPreview(main.reddit) || (pagePoster ? { url: pagePoster, label: "Page thumbnail" } : null);
    for (const stream of main.reddit.streams) {
      const url = sourceUrl(stream);
      const kind = url && mediaKind(url);
      if ((kind === "DASH" || kind === "HLS") && new URL(url).origin === "https://v.redd.it")
        add(url, "Reddit video (" + kind + ")", preview, title);
    }
  }
  videos.filter(video => video.playing).forEach(video => add(video.url, "Now playing", videoPreview(video), video.title));
  add(page, "Current page", (mainVideos.length === 1 && videoPreview(mainVideos[0])) ||
    (pagePoster ? { url: pagePoster, label: "Page thumbnail" } : null), title);
  videos.filter(video => !video.playing).forEach(video => add(video.url, "Video player", videoPreview(video), video.title));
  for (const frame of frames ?? []) {
    for (const value of frame.result?.manifests ?? []) {
      const url = sourceUrl(value);
      const kind = url && mediaKind(url);
      if (kind === "HLS" || kind === "DASH")
        add(url, kind + " detected", manifestPreview(url, frame.result));
    }
  }
  if (network) {
    const streams = observed.get(tabId) ?? [];
    for (const stream of [...streams].sort((a, b) => Number(a.kind === "Media") - Number(b.kind === "Media")))
      add(stream.url, stream.kind + " detected");
    for (const frame of frames ?? []) {
      if (frame.frameId !== 0 && frame.result?.videos?.length)
        add(frame.result.url, "Embedded player",
          frame.result.videos.length === 1 ? videoPreview(frame.result.videos[0]) : null, frame.result.title);
    }
  }
  return { candidates: [...candidates.values()], network };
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
  if (fields.choice === "local")
    return local(action, fields);
  const cookies = await readSiteCookies(fields.url, message.tabId);
  if (!cookies.length)
    return local(action, fields);
  if (new TextEncoder().encode(JSON.stringify(cookies)).length > 95000)
    throw new Error("This site has too many cookies to pass to the downloader.");
  return local(action, { ...fields, cookies });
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
  result.then(value => respond({ value }), error => respond({ error: error.message }));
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
