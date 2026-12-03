"use strict";

const api = globalThis.browser ?? chrome;
const ui = Object.fromEntries(["connection", "sources", "source-status", "scan-note", "refresh", "preset", "format", "probe",
  "format-control", "format-loading", "format-status", "video-actions",
  "download", "message", "folder", "queue", "empty", "download-message", "network", "extension-id",
  "options", "options-panel", "use-cookies", "cookie-status", "allow-cookies",
  "download-view", "settings-view", "settings", "settings-back", "settings-connection",
  "settings-location", "settings-folder", "settings-message", "installer-location", "installer-path", "show-installer", "installer-message", "version", "brand-logo",
  "auto-updates", "update-status", "check-update", "install-update", "open-extensions", "reload-instructions"]
  .map(id => [id, document.getElementById(id)]));
const chromium = Boolean(api.runtime.getManifest().background?.service_worker);
const sites = { origins: ["http://*/*", "https://*/*"] };
const qualityPresets = [
  ["2160", "Up to 4K (2160p)"],
  ["1440", "Up to 1440p"],
  ["1080", "Up to 1080p"],
  ["720", "Up to 720p"],
  ["480", "Up to 480p"],
  ["360", "Up to 360p"]
];
const codecPresets = [
  ["mp4", "H.264 + AAC · MP4"],
  ["hevc", "H.265 / HEVC + audio · MKV"],
  ["av1", "AV1 + audio · MKV"],
  ["vp9", "VP9 + audio · MKV"]
];
let hostOnline = false;
let advancedPresets = false;
let downloadActions = false;
let originalDownloads = false;
let network = false;
let formats = [];
let genericFormats = false;
let sources = [];
let selectedUrl = "";
let scanning = false;
let probing = false;
let starting = false;
let probeSequence = 0;
let tabId;
let tabUrl;
let supportsCookies = false;
let browserCookies;
let legacyCookies = false;
let cookieAccess = false;
let checkingCookies = false;
let cookieSequence = 0;
let cookieNote = "";
let updateSupported = false;
let updateSource = "";
let updateResult;
let updateBusy = false;
let pendingReload = "";

async function request(action, fields = {}) {
  const response = await api.runtime.sendMessage({ ...fields, action });
  if (!response || response.error)
    throw Object.assign(new Error(response?.error ?? "The extension could not reach its background process."),
      { failure: response?.failure });
  return response.value;
}

function message(text = "", error = false) {
  ui.message.textContent = text;
  ui.message.hidden = !text;
  ui.message.dataset.error = error;
}

function settingsMessage(text = "", error = false) {
  const note = ui["settings-message"];
  note.textContent = text;
  note.hidden = !text;
  note.dataset.error = error;
}

function updateControls() {
  ui.folder.disabled = !hostOnline;
  ui["settings-folder"].disabled = !hostOnline;
  ui["show-installer"].disabled = !hostOnline;
  ui.refresh.disabled = scanning;
  ui["video-actions"].hidden = !sources.length;
  ui.options.disabled = !sources.length;
  ui.preset.disabled = !hostOnline || !sources.length || scanning;
  ui.format.disabled = ui.preset.disabled || probing || !formats.length;
  ui["format-control"].setAttribute("aria-busy", String(probing));
  const loadingMessage = probing ? "Checking available formats…" : "";
  if (ui["format-loading"].textContent !== loadingMessage)
    ui["format-loading"].textContent = loadingMessage;
  ui.download.disabled = ui.preset.disabled || starting;
  ui.probe.disabled = ui.preset.disabled || probing;
  const selection = ui.format.value ? ui.format : ui.preset;
  ui.download.textContent = selection.value === "original" ? "Download file" : "Download video";
  const format = selection.selectedOptions[0]?.textContent;
  for (const card of ui.sources.children) {
    const selected = card.dataset.url === selectedUrl;
    const choice = card.querySelector(".source-choice");
    choice.disabled = scanning;
    choice.setAttribute("aria-pressed", String(selected));
    const detail = choice.querySelector(".source-format");
    detail.textContent = selected && format ? (ui.format.value ? `Download format: ${format}` : format) : "";
    detail.hidden = !detail.textContent;
  }
  const scope = cookieScope(selectedUrl, tabUrl);
  ui["use-cookies"].disabled = !hostOnline || !supportsCookies || checkingCookies;
  ui["use-cookies"].checked = browserCookies === true;
  ui["use-cookies"].indeterminate = browserCookies === undefined && legacyCookies;
  ui["allow-cookies"].hidden = !(hostOnline && supportsCookies && scope && (browserCookies ?? legacyCookies) && !cookieAccess);
  ui["allow-cookies"].disabled = checkingCookies;
  const note = hostOnline && !supportsCookies ? "Update the Windows companion to use browser cookies."
    : cookieNote || (browserCookies === undefined && legacyCookies ? "This site still uses your previous site-specific setting."
      : browserCookies && !scope && tabUrl ? "Choose a source on the current HTTPS site to use its cookies."
      : browserCookies && scope && !cookieAccess ? "Allow access for " + scope.host + " to use its cookies."
      : "");
  ui["cookie-status"].textContent = note;
  ui["cookie-status"].hidden = !note;
  ui.connection.textContent = hostOnline ? "Companion connected" : "Companion offline";
  ui.connection.dataset.online = hostOnline;
  ui["settings-connection"].textContent = hostOnline ? "Connected" : "Offline";
  ui["settings-connection"].dataset.online = hostOnline;
  ui.network.setAttribute("aria-checked", String(network));
}

function updatePresets(reset = false) {
  const previous = reset ? "" : ui.preset.value;
  const original = originalDownloads && selectedSource()?.original;
  function group(label, items) {
    const options = document.createElement("optgroup");
    options.label = label;
    options.append(...items.map(([value, text]) => new Option(text, value)));
    return options;
  }
  ui.preset.replaceChildren(
    ...(original ? [new Option("Original file · No conversion", "original")] : []),
    new Option("Best available · Video + audio", "best"),
    ...(advancedPresets ? [group("Video editing", [
      ["edit-prores", "ProRes 422 · MOV · PCM audio if available"]
    ])] : []),
    group("Quality presets", qualityPresets.map(([value, label]) => [value, label + " · Video + audio if available"])),
    group("Source codecs", advancedPresets ? codecPresets : [["mp4", "H.264 · MP4 · Video + audio"]]),
    group("Audio only", [
      ["audio", "Best available audio"],
      ...(advancedPresets ? [["audio-wav", "WAV · PCM"], ["audio-mp3", "MP3"]] : [])
    ])
  );
  if ([...ui.preset.options].some(option => option.value === previous))
    ui.preset.value = previous;
}

function updateFormats() {
  const previous = ui.format.value;
  const placeholder = formats.length ? "Use preset" : "Check formats to populate";
  const categories = new Map([
    ["combined", "Video + audio"], ["video", "Video only"], ["audio", "Audio only"], ["other", "Other formats"]
  ]);
  const groups = new Map();
  const best = new Option("Best video + audio", "best");
  const kinds = new Set(formats.map(format => format.kind));
  best.disabled = !kinds.has("combined") && !(kinds.has("video") && kinds.has("audio")) && !kinds.has(undefined);
  if (formats.length) {
    const combined = document.createElement("optgroup");
    combined.label = categories.get("combined");
    combined.append(best);
    groups.set("combined", combined);
  }
  for (const format of formats) {
    const kind = categories.has(format.kind) ? format.kind : "other";
    if (!groups.has(kind)) {
      const group = document.createElement("optgroup");
      group.label = categories.get(kind);
      groups.set(kind, group);
    }
    groups.get(kind).append(new Option(format.label, format.choice));
  }
  ui.format.replaceChildren(new Option(placeholder, ""),
    ...[...categories.keys()].filter(kind => groups.has(kind)).map(kind => groups.get(kind)));
  if ((previous === best.value && !best.disabled) || formats.some(format => format.choice === previous))
    ui.format.value = previous;
}

function formatStatus(text = "", error = false) {
  const note = ui["format-status"];
  note.textContent = text;
  note.hidden = !text;
  note.dataset.error = String(error);
}

function describe(source) {
  const url = new URL(source.url);
  const filename = source.label === "Current page" ? "" : url.pathname.split("/").filter(Boolean).at(-1);
  return source.label + " · " + url.hostname + (filename ? " / " + filename.slice(0, 48) : "");
}

async function refreshCookieStatus() {
  const sequence = ++cookieSequence;
  const scope = cookieScope(selectedUrl, tabUrl);
  const keys = scope ? ["browserCookies", scope.legacyKey] : ["browserCookies"];
  cookieNote = "";
  checkingCookies = true;
  updateControls();
  try {
    const settings = await api.storage.local.get(keys);
    const legacy = settings.browserCookies === undefined && scope && settings[scope.legacyKey] === true;
    const access = (settings.browserCookies ?? legacy) && scope && await api.permissions.contains(scope.access);
    if (sequence !== cookieSequence)
      return;
    browserCookies = settings.browserCookies;
    legacyCookies = Boolean(legacy);
    cookieAccess = Boolean(access);
  } catch (error) {
    if (sequence === cookieSequence)
      cookieNote = error.message;
  } finally {
    if (sequence === cookieSequence) {
      checkingCookies = false;
      updateControls();
    }
  }
}

function chooseSource(url) {
  if (scanning || url === selectedUrl)
    return;
  selectedUrl = url;
  resetProbe();
  updatePresets(true);
  message();
  refreshCookieStatus();
}

function renderSources() {
  const cards = sources.map(source => {
    const card = document.createElement("li");
    card.className = "video-card";
    card.dataset.url = source.url;

    const title = source.title || source.label;
    const thumbnail = document.createElement("div");
    thumbnail.className = "source-preview";
    const placeholder = document.createElement("span");
    placeholder.className = "preview-placeholder";
    placeholder.textContent = "No preview";
    thumbnail.append(placeholder);
    if (source.preview) {
      const toggle = document.createElement("button");
      toggle.type = "button";
      toggle.className = "preview-toggle";
      toggle.setAttribute("aria-expanded", "false");
      toggle.setAttribute("aria-label", "Enlarge preview for " + title);
      toggle.hidden = true;
      toggle.onclick = () => {
        if (scanning)
          return;
        chooseSource(source.url);
        const expanded = toggle.getAttribute("aria-expanded") !== "true";
        toggle.setAttribute("aria-expanded", String(expanded));
        toggle.setAttribute("aria-label", (expanded ? "Shrink" : "Enlarge") + " preview for " + title);
      };
      const image = document.createElement("img");
      image.alt = "";
      image.referrerPolicy = "no-referrer";
      image.onload = () => {
        toggle.hidden = false;
        placeholder.hidden = true;
      };
      image.onerror = () => {
        toggle.hidden = true;
        placeholder.hidden = false;
      };
      image.src = source.preview.url;
      toggle.append(image);
      thumbnail.append(toggle);
    }

    const choice = document.createElement("button");
    choice.type = "button";
    choice.className = "source-choice";
    choice.onclick = () => chooseSource(source.url);
    const heading = document.createElement("span");
    heading.className = "source-title";
    heading.textContent = title;
    heading.title = title;
    const meta = document.createElement("span");
    meta.className = "source-meta";
    meta.textContent = describe(source);
    meta.title = meta.textContent;
    const format = document.createElement("span");
    format.className = "source-meta source-format";
    format.hidden = true;
    choice.append(heading, meta, format);
    card.append(thumbnail, choice);
    return card;
  });
  ui.sources.replaceChildren(...cards);
  ui["source-status"].textContent = cards.length ? "" : "No video detected. Play a video and rescan the tab.";
  ui["source-status"].hidden = cards.length > 0;
}

function setOptionsOpen(open) {
  ui["options-panel"].hidden = !open;
  ui.options.setAttribute("aria-expanded", String(open));
}

ui.options.onclick = () => setOptionsOpen(ui["options-panel"].hidden);

function selectedSource() {
  return sources.find(item => item.url === selectedUrl);
}

function applyScan(result, preferredUrl = selectedUrl) {
  const oldUrl = selectedUrl;
  const wasOriginal = selectedSource()?.original;
  sources = result.candidates;
  network = result.network;
  selectedUrl = (sources.find(source => source.url === preferredUrl) ?? sources[0])?.url ?? "";
  if (selectedUrl !== oldUrl)
    resetProbe();
  updatePresets(selectedUrl !== oldUrl || selectedSource()?.original !== wasOriginal);
  if (!sources.length)
    setOptionsOpen(false);
  renderSources();
}

async function scan() {
  if (scanning)
    return;
  scanning = true;
  updateControls();
  try {
    const [tab] = await api.tabs.query({ active: true, currentWindow: true });
    tabId = tab?.id;
    tabUrl = tab?.url;
    const result = await request("scan", { tabId: tab?.id, pageUrl: tab?.url, title: tab?.title });
    applyScan(result);
    await refreshCookieStatus();
    ui["scan-note"].textContent = "";
  } catch (error) {
    applyScan({ candidates: [], network });
    ui["source-status"].hidden = true;
    ui["scan-note"].textContent = error.message;
  } finally {
    scanning = false;
    updateControls();
  }
}

function resetProbe() {
  probeSequence++;
  probing = false;
  formats = [];
  genericFormats = false;
  updateFormats();
  formatStatus();
}

function authenticationHelp(error) {
  if (!/account authentication is required|(?:login|sign[- ]in) (?:is )?required/i.test(error))
    return "";
  const stream = "Play the video and rescan to look for a DASH or HLS source.";
  if (sources.some(source => source.label.startsWith("Reddit video (")))
    return "Choose a Reddit stream in the Video section.";
  if (cookieAccess)
    return "Sign in on the site and try again. " + stream;
  if (supportsCookies)
    return (sources.length > 1 ? "Choose Current page in the Video section. " : "") +
      "Check Browser cookies in Settings for this site's access. " + stream;
  return stream;
}

function sourceFailureHelp(failure) {
  if (failure === "fragment-unavailable")
    return "A segment is missing. Restart playback if the refreshed download still fails.";
  if (failure === "source-unavailable")
    return "The source may have expired or been removed. Restart playback and rescan if refreshing doesn't help.";
  if (failure === "media-undetected")
    return "Start playback and rescan the tab so DownStream can look for the stream.";
  return "";
}

function downloadMessage(text = "") {
  const note = ui["download-message"];
  note.textContent = text;
  note.hidden = !text;
}

function jobAction(job, action, label) {
  const button = document.createElement("button");
  button.type = "button";
  button.className = action === "play-download" ? "secondary job-play" : "secondary";
  button.textContent = label;
  button.dataset.jobAction = action;
  button.onclick = async () => {
    button.disabled = true;
    downloadMessage();
    try {
      const result = await request(action, { jobId: job.id });
      if (action === "refresh-download" && result.formats) {
        tabId = result.tabId;
        tabUrl = result.pageUrl;
        resetProbe();
        applyScan(result, result.url);
        formats = result.formats;
        genericFormats = result.generic === true;
        updateFormats();
        setOptionsOpen(true);
        formatStatus(formats.length ? "Formats refreshed. Choose a format to download." : "No formats are available for this source.");
        await refreshCookieStatus();
        ui.format.focus();
      }
    }
    catch (error) { downloadMessage(error.message); }
    finally { button.disabled = false; }
  };
  return button;
}

function renderJob(job, expanded) {
  const complete = job.state === "completed";
  const running = job.state === "running";
  const entry = document.createElement("li");
  entry.className = "job";
  entry.dataset.jobId = job.id;
  const title = document.createElement("p");
  title.className = "job-title";
  const filename = complete && job.path ? job.path.split(/[\\/]/).pop() : "";
  title.textContent = filename || job.title || "Video";
  title.title = title.textContent;
  entry.append(title);

  const footer = document.createElement("div");
  footer.className = "job-footer";
  if (complete && job.source) {
    const source = document.createElement("span");
    source.className = "job-source";
    source.textContent = job.source;
    source.title = job.source;
    footer.append(source);
  }
  if (!complete) {
    const status = document.createElement("p");
    status.className = "job-meta";
    status.dataset.state = job.state;
    const label = { queued: "Queued", running: "Downloading", failed: "Failed", canceled: "Canceled" }[job.state];
    status.textContent = [label, running && job.percent, running && job.speed,
      running && job.eta && "ETA " + job.eta].filter(Boolean).join(" · ");
    footer.append(status);
  }
  const actions = document.createElement("div");
  actions.className = "job-actions";
  if (running || job.state === "queued")
    actions.append(jobAction(job, "cancel", "Cancel"));
  if (job.state === "failed" && sourceFailureHelp(job.failure))
    actions.append(jobAction(job, "refresh-download", job.exactFormat ? "Refresh formats" : "Refresh source and retry"));
  if (complete && job.path && downloadActions) {
    if (job.playable)
      actions.append(jobAction(job, "play-download", "Play"));
    actions.append(jobAction(job, "show-download", "Show in folder"));
  }
  if (actions.childElementCount)
    footer.append(actions);
  if (footer.childElementCount)
    entry.append(footer);

  if (running && /^\s*[\d.]+%$/.test(job.percent ?? "")) {
    const progress = document.createElement("progress");
    progress.max = 100;
    progress.value = parseFloat(job.percent);
    progress.setAttribute("aria-label", "Download progress");
    entry.append(progress);
  }
  if (job.error) {
    const details = document.createElement("details");
    details.className = "job-error";
    details.open = expanded;
    const summary = document.createElement("summary");
    summary.textContent = "Details";
    summary.dataset.jobAction = "details";
    const error = document.createElement("p");
    error.textContent = job.error;
    details.append(summary, error);
    const help = sourceFailureHelp(job.failure) || authenticationHelp(job.error);
    if (help) {
      const hint = document.createElement("p");
      hint.textContent = help;
      details.append(hint);
    }
    entry.append(details);
  }
  return entry;
}

function renderJobs(jobs) {
  const focused = document.activeElement;
  const focusedId = ui.queue.contains(focused) && focused.closest(".job")?.dataset.jobId;
  const focusedAction = focusedId && focused.dataset.jobAction;
  const expanded = new Set([...ui.queue.querySelectorAll(".job-error[open]")]
    .map(details => details.closest(".job").dataset.jobId));
  const entries = jobs.filter(job => job.state !== "completed").map(job => renderJob(job, expanded.has(job.id)));
  const completed = jobs.filter(job => job.state === "completed");
  if (completed.length) {
    const label = document.createElement("li");
    label.className = "queue-divider";
    label.textContent = "Complete";
    entries.push(label, ...completed.map(job => renderJob(job, false)));
  }
  ui.queue.replaceChildren(...entries);
  ui.empty.hidden = jobs.length > 0;
  if (focusedAction) {
    const entry = entries.find(item => item.dataset.jobId === focusedId);
    [...(entry?.querySelectorAll("[data-job-action]") ?? [])]
      .find(item => item.dataset.jobAction === focusedAction)?.focus({ preventScroll: true });
  }
}

ui.refresh.onclick = scan;
ui.preset.onchange = () => {
  ui.format.value = "";
  updateControls();
};
ui.format.onchange = updateControls;
ui["use-cookies"].onchange = async () => {
  const enabled = ui["use-cookies"].checked;
  checkingCookies = true;
  updateControls();
  try {
    await api.storage.local.set({ browserCookies: enabled });
    if (!enabled)
      await api.permissions.remove({ permissions: ["cookies"] });
    resetProbe();
    message();
  } catch (error) {
    settingsMessage(error.message, true);
  } finally {
    await refreshCookieStatus();
  }
};
ui["allow-cookies"].onclick = async () => {
  const scope = cookieScope(selectedUrl, tabUrl);
  if (!scope)
    return;
  checkingCookies = true;
  updateControls();
  settingsMessage();
  try {
    if (!(await api.permissions.request(scope.access)))
      settingsMessage("Cookie access was declined for " + scope.host + ".");
  } catch (error) {
    settingsMessage(error.message, true);
  } finally {
    await refreshCookieStatus();
  }
};
ui.probe.onclick = async () => {
  const source = selectedSource();
  if (!source)
    return;
  const id = ++probeSequence;
  probing = true;
  formatStatus();
  updateControls();
  try {
    const result = await request("probe", { url: source.url, alternateUrl: source.alternateUrl, tabId, pageUrl: tabUrl,
      choice: ui.format.value || ui.preset.value });
    if (id !== probeSequence)
      return;
    if (result.url && sources.some(item => item.url === result.url))
      chooseSource(result.url);
    formats = result.formats;
    genericFormats = result.generic === true;
    updateFormats();
    updateControls();
    formatStatus(formats.length ? "" : "No formats found. You can still use a preset.");
  } catch (error) {
    if (id === probeSequence)
      formatStatus([error.message, sourceFailureHelp(error.failure) || authenticationHelp(error.message)].filter(Boolean).join(" "), true);
  } finally {
    if (id === probeSequence) {
      probing = false;
      updateControls();
    }
  }
};
ui.download.onclick = async () => {
  const source = selectedSource();
  if (!source)
    return;
  starting = true;
  updateControls();
  try {
    await request("download", { url: source.url, alternateUrl: source.alternateUrl, title: source.title, mediaKey: source.mediaKey,
      choice: ui.format.value || ui.preset.value, generic: Boolean(ui.format.value) && genericFormats,
      tabId, pageUrl: tabUrl });
    message();
  } catch (error) {
    message([error.message, authenticationHelp(error.message)].filter(Boolean).join(" "), true);
  } finally {
    starting = false;
    updateControls();
  }
};
ui.folder.onclick = () => request("open-folder").catch(error => message(error.message, true));
ui["settings-folder"].onclick = () => request("open-folder").catch(error => settingsMessage(error.message, true));
ui["show-installer"].onclick = async () => {
  const status = ui["installer-message"];
  status.hidden = true;
  try { await request("show-installer"); }
  catch (error) {
    status.textContent = error.message;
    status.hidden = false;
  }
};
ui.settings.onclick = () => {
  ui["download-view"].hidden = true;
  ui["settings-view"].hidden = false;
  ui["settings-back"].focus();
};
ui["settings-back"].onclick = () => {
  ui["settings-view"].hidden = true;
  ui["download-view"].hidden = false;
  ui.settings.focus();
};
ui.network.onclick = async () => {
  ui.network.disabled = true;
  settingsMessage();
  try {
    if (network)
      await api.permissions.remove(sites);
    else if (!(await api.permissions.request(sites))) {
      settingsMessage("Site access was declined.");
      return;
    }
    network = await api.permissions.contains(sites);
    updateControls();
    await scan();
  } catch (error) {
    settingsMessage(error.message, true);
  } finally {
    ui.network.disabled = false;
  }
};

api.runtime.onMessage.addListener(event => {
  if (event.type === "jobs")
    renderJobs(event.jobs);
  if (event.type === "host-offline") {
    hostOnline = false;
    renderJobs([]);
    downloadMessage();
    updateControls();
    message(event.reason, true);
    settingsMessage(event.reason, true);
  }
});

ui["extension-id"].textContent = "Extension ID " + api.runtime.id;
ui.version.textContent = api.runtime.getManifest().version;
const logoScheme = matchMedia("(prefers-color-scheme: dark)");
const appearanceOptions = [...document.querySelectorAll("[data-appearance]")];
let appearance = "system";
function applyAppearance() {
  const dark = appearance === "dark" || (appearance === "system" && logoScheme.matches);
  document.documentElement.dataset.theme = dark ? "dark" : "light";
  ui["brand-logo"].src = dark ? "icon-48.png" : "icon-amber-48.png";
  for (const option of appearanceOptions)
    option.setAttribute("aria-pressed", String(option.dataset.appearance === appearance));
}
logoScheme.addEventListener("change", applyAppearance);
for (const option of appearanceOptions) {
  option.onclick = async () => {
    appearance = option.dataset.appearance;
    applyAppearance();
    try { await api.storage.local.set({ appearance }); }
    catch (error) { settingsMessage(error.message, true); }
  };
}
applyAppearance();

function updateMessage(text, error = false) {
  ui["update-status"].textContent = text;
  ui["update-status"].dataset.error = String(error);
}

function renderUpdateSettings() {
  const enabled = hostOnline && updateSupported && !updateBusy;
  ui["check-update"].disabled = !enabled || !updateSource || Boolean(pendingReload);
  ui["auto-updates"].disabled = !enabled || !updateSource || Boolean(pendingReload);
  const check = updateResult?.installed === ui.version.textContent ? updateResult : null;
  ui["install-update"].hidden = !check?.available || Boolean(pendingReload);
  ui["install-update"].disabled = !enabled;
  ui["open-extensions"].hidden = !pendingReload;
  ui["reload-instructions"].hidden = !pendingReload;
  if (updateBusy)
    return;
  if (pendingReload) {
    updateMessage("Version " + pendingReload + " is installed. Reload DownStream to finish.");
  } else if (!updateSupported) {
    updateMessage("The current Windows companion does not support updates.");
  } else if (!updateSource) {
    updateMessage("No release feed was configured during companion setup.");
  } else if (check?.error) {
    updateMessage(check.error, true);
  } else if (check?.available) {
    updateMessage("Version " + check.version + " is available.");
  } else if (check?.checkedAt) {
    updateMessage("You’re up to date. Checked " + new Date(check.checkedAt).toLocaleString() + ".");
  } else {
    updateMessage("Installed version " + ui.version.textContent + ".");
  }
}

async function runUpdateAction(work, note) {
  updateBusy = true;
  renderUpdateSettings();
  updateMessage(note);
  let error, success;
  try { success = await work(); }
  catch (failure) { error = failure.message; }
  updateBusy = false;
  renderUpdateSettings();
  if (error)
    updateMessage(error, true);
  else if (success)
    updateMessage(success);
}

ui["auto-updates"].onchange = async () => {
  try { await api.storage.local.set({ autoUpdates: ui["auto-updates"].checked }); }
  catch (error) { updateMessage(error.message, true); }
};
ui["check-update"].onclick = () => runUpdateAction(async () => {
  updateResult = await request("update-check");
}, "Checking for updates…");
ui["install-update"].onclick = () => {
  const check = updateResult;
  return runUpdateAction(async () => {
    const applied = await request("update-install", { version: check.version, sha256: check.sha256 });
    updateResult = null;
    if (chromium) {
      pendingReload = applied.version;
      renderUpdateSettings();
      ui["open-extensions"].focus();
      return;
    }
    return "Installed " + applied.version + ". Reloading…";
  }, "Installing the verified update…");
};
ui["open-extensions"].onclick = async () => {
  try { await api.tabs.create({ url: "chrome://extensions/" }); }
  catch { updateMessage("Open chrome://extensions in the address bar to finish the update.", true); }
};

api.storage.onChanged.addListener((changes, area) => {
  if (area !== "local")
    return;
  if (changes.appearance) {
    appearance = changes.appearance.newValue ?? "system";
    applyAppearance();
  }
  if (changes.updateResult) {
    updateResult = changes.updateResult.newValue;
    renderUpdateSettings();
  }
});
api.storage.local.get(["appearance", "autoUpdates", "updateResult"]).then(settings => {
  appearance = settings.appearance ?? "system";
  applyAppearance();
  ui["auto-updates"].checked = !!settings.autoUpdates;
  updateResult = settings.updateResult;
  if (hostOnline)
    renderUpdateSettings();
}).catch(error => settingsMessage(error.message, true));
updatePresets();
updateFormats();
scan();
request("status").then(status => {
  hostOnline = true;
  advancedPresets = status.codecPresets === true && status.ffmpeg === true;
  downloadActions = status.downloadActions === true;
  originalDownloads = status.originalDownloads === true;
  supportsCookies = status.browserCookies === true;
  updateSupported = status.updateSupported === true;
  updateSource = status.updateFeed ?? "";
  if (chromium && status.chromiumVersion && status.chromiumVersion !== ui.version.textContent) {
    pendingReload = status.chromiumVersion;
    if (ui["settings-view"].hidden)
      ui.settings.click();
  }
  renderUpdateSettings();
  ui.folder.title = status.folder;
  ui["settings-location"].textContent = status.folder;
  ui["installer-path"].textContent = status.installerPath ?? "";
  ui["installer-location"].hidden = !status.installerPath;
  if (!status.ffmpeg)
    message("FFmpeg was not detected. Run the installer to enable editing and additional codec presets.", true);
  renderJobs(status.jobs);
  updatePresets(true);
  refreshCookieStatus();
}).catch(error => {
  updateControls();
  message(error.message, true);
  settingsMessage(error.message, true);
  renderUpdateSettings();
});
