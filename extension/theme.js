"use strict";

const scheme = matchMedia("(prefers-color-scheme: dark)");
function reportTheme() {
  chrome.runtime.sendMessage({ action: "toolbar-theme", dark: scheme.matches }).catch(() => {});
}

scheme.addEventListener("change", reportTheme);
reportTheme();
