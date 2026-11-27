"use strict";

const updateAlarm = "downstream-update";
const version = () => api.runtime.getManifest().version;

async function updateBadge(result) {
  const available = result?.installed === version() && result.available;
  if (available)
    await api.action.setBadgeBackgroundColor({ color: "#35414b" });
  await api.action.setBadgeText({ text: available ? "↑" : "" });
}

async function checkForUpdates() {
  const installed = version();
  let report;
  try {
    const reply = await api.runtime.sendNativeMessage(host, { id: "check", action: "update-check", currentVersion: installed });
    if (!reply || reply.error)
      throw new Error(reply?.error ?? "The Windows companion returned no update information.");
    report = { ...reply.result, installed, checkedAt: Date.now() };
  } catch (error) {
    report = { error: error.message, installed, checkedAt: Date.now() };
  }
  await api.storage.local.set({ updateResult: report });
  await updateBadge(report).catch(() => {});
  return report;
}

async function syncUpdateAlarm() {
  const { autoUpdates, updateResult } = await api.storage.local.get(["autoUpdates", "updateResult"]);
  if (autoUpdates) {
    if (!(await api.alarms.get(updateAlarm)))
      await api.alarms.create(updateAlarm, { delayInMinutes: 1, periodInMinutes: 24 * 60 });
  } else {
    await api.alarms.clear(updateAlarm);
  }
  await updateBadge(updateResult);
}

function watchForUpdates() {
  api.alarms.onAlarm.addListener(alarm => {
    if (alarm.name === updateAlarm)
      checkForUpdates().catch(() => {});
  });
  api.storage.onChanged.addListener((changes, area) => {
    if (area === "local" && changes.autoUpdates)
      syncUpdateAlarm().catch(() => {});
  });
  syncUpdateAlarm().catch(() => {});
}
