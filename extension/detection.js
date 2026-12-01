"use strict";

function sourceUrl(value) {
  try {
    const url = new URL(value);
    if (/^https?:$/.test(url.protocol) && !url.username && !url.password && url.href.length <= 8192)
      return url.href;
  } catch {}
  return null;
}

function cookieScope(source, page) {
  const url = sourceUrl(source);
  if (!url)
    return null;
  const { protocol, origin, hostname } = new URL(url);
  if (protocol !== "https:" || origin !== (sourceUrl(page) && new URL(page).origin))
    return null;
  return {
    host: hostname,
    legacyKey: "browser-cookies:https://" + hostname,
    access: { permissions: ["cookies"], origins: ["https://" + hostname + "/*"] }
  };
}

function mediaKind(value, headers = []) {
  const url = new URL(value);
  const type = mediaContentType(headers);
  if (/\.m3u8$/i.test(url.pathname) || /^(application|audio)\/(vnd\.apple\.mpegurl|x-mpegurl|mpegurl)$/.test(type))
    return "HLS";
  if (/\.mpd$/i.test(url.pathname) || type === "application/dash+xml")
    return "DASH";
  if (/\.(m4s|ts|cmfv|cmfa|isma|ismv|aac)$/i.test(url.pathname) ||
      ["video/mp2t", "video/iso.segment", "audio/iso.segment"].includes(type))
    return null;
  if (/\.(mp4|webm|m4v|mov|ogv)$/i.test(url.pathname) ||
      /^(video|audio)\//.test(type))
    return "Media";
  return null;
}

function mediaContentType(headers) {
  return headers.find(header => header.name.toLowerCase() === "content-type")
    ?.value?.split(";")[0].trim().toLowerCase() ?? "";
}

function youtubeVideoId(value) {
  const source = sourceUrl(value);
  if (!source)
    return null;
  const url = new URL(source);
  if (!["www.youtube.com", "youtube.com", "m.youtube.com"].includes(url.hostname))
    return null;
  const id = url.pathname === "/watch" ? url.searchParams.get("v")
    : /^\/(?:shorts|live)\/([A-Za-z0-9_-]+)\/?$/.exec(url.pathname)?.[1];
  return id && /^[A-Za-z0-9_-]{11}$/.test(id) ? id : null;
}

function youtubeVideo(page, inspection, tabTitle) {
  const id = youtubeVideoId(page);
  if (!id || youtubeVideoId(inspection?.url) !== id)
    return null;
  const info = inspection.youtube;
  const heading = info?.id === id && info.heading?.trim();
  const metadataTitle = youtubeVideoId(info?.metadataUrl) === id && info.metadataTitle?.trim();
  if (info?.id !== id && youtubeVideoId(info?.metadataUrl) !== id && !inspection.videos?.length)
    return null;
  const browserTitle = (tabTitle ?? "").replace(/^\(\d+\+?\)\s+/, "").replace(/\s+- YouTube\s*$/i, "").trim();
  return {
    title: heading || metadataTitle || browserTitle,
    preview: { url: "https://i.ytimg.com/vi/" + id + "/hqdefault.jpg", label: "YouTube thumbnail" }
  };
}

function sourceIdentity(candidate) {
  if (candidate.mediaKey)
    return candidate.mediaKey;
  const url = new URL(candidate.url);
  // Only discard fields that belong to a recognized signature scheme.
  for (const prefix of ["X-Amz-", "X-Goog-"]) {
    if (!url.searchParams.has(prefix + "Signature"))
      continue;
    for (const field of ["Algorithm", "Credential", "Date", "Expires", "SignedHeaders", "Signature", "Security-Token"])
      url.searchParams.delete(prefix + field);
  }
  return url.href;
}

// Serialized by scripting.executeScript and run in the extension's isolated world.
function inspectPlayers() {
  const videos = [...document.querySelectorAll("video")].slice(0, 35);
  function redditPlayer(manifests) {
    if (!/(^|\.)reddit\.com$/i.test(location.hostname))
      return null;
    const postId = /\/comments\/([a-z0-9]+)(?:\/|$)/i.exec(location.pathname)?.[1];
    if (!postId)
      return null;
    const post = [...document.querySelectorAll("shreddit-post")].find(item => {
      return item.getAttribute("id") === "t3_" + postId ||
        item.getAttribute("post-id") === "t3_" + postId ||
        /\/comments\/([a-z0-9]+)(?:[/?#]|$)/i.exec(item.getAttribute("permalink") ?? "")?.[1] === postId;
    });
    const players = post ? [...post.querySelectorAll("shreddit-player")].filter(item => item.closest("shreddit-post") === post)
      : [...document.querySelectorAll("shreddit-player")];
    // An unrelated recommendation can have its own player on the same page.
    const player = players.length === 1 && (post || !players[0].closest("shreddit-post")) ? players[0] : null;
    if (!player && !post?.getAttribute("content-href")?.startsWith("https://v.redd.it/"))
      return null;

    const urls = new Set();
    function collect(value) {
      if (!value)
        return;
      try {
        const url = new URL(value);
        if (url.origin === "https://v.redd.it" && !url.username && !url.password &&
            /^\/[a-z0-9]+(?:\/|$)/i.test(url.pathname))
          urls.add(url.href);
      } catch {}
    }

    collect(player?.getAttribute("src"));
    collect(post?.getAttribute("content-href"));
    const packaged = player?.getAttribute("packaged-media-json");
    if (packaged && packaged.length <= 80000) {
      try {
        const entries = [JSON.parse(packaged)];
        for (let index = 0; index < entries.length && index < 256; index++) {
          const entry = entries[index];
          if (typeof entry === "string")
            collect(entry);
          else if (entry && typeof entry === "object")
            entries.push(...Object.values(entry));
        }
      } catch {}
    }
    const mediaIds = new Set([...urls].map(url => new URL(url).pathname.split("/")[1]));
    if (mediaIds.size !== 1)
      return null;
    const [mediaId] = mediaIds;
    for (const manifest of manifests) {
      if (manifest.startsWith("https://v.redd.it/" + mediaId + "/"))
        collect(manifest);
    }
    const streams = [...urls].filter(url => /\.(?:mpd|m3u8)$/i.test(new URL(url).pathname));
    // Reddit publishes this manifest alongside the video-only fallback renditions.
    if (!streams.length)
      streams.push("https://v.redd.it/" + mediaId + "/DASHPlaylist.mpd");
    streams.sort((a, b) => Number(new URL(b).pathname.endsWith(".mpd")) - Number(new URL(a).pathname.endsWith(".mpd")));
    const video = player?.shadowRoot?.querySelector("video") ?? player?.querySelector("video");
    return {
      mediaId,
      streams,
      poster: video?.poster || player?.getAttribute("poster") || player?.getAttribute("preview"),
      frame: video ? snapshot(video) : null
    };
  }

  let framesRemaining = 6;
  function snapshot(video) {
    if (framesRemaining === 0 || video.readyState < 2 || !video.videoWidth || !video.videoHeight)
      return null;
    framesRemaining--;
    try {
      const canvas = document.createElement("canvas");
      const scale = Math.min(384 / video.videoWidth, 216 / video.videoHeight, 1);
      canvas.width = Math.max(1, Math.round(video.videoWidth * scale));
      canvas.height = Math.max(1, Math.round(video.videoHeight * scale));
      const context = canvas.getContext("2d");
      context.drawImage(video, 0, 0, canvas.width, canvas.height);
      const pixels = context.getImageData(0, 0, canvas.width, canvas.height).data;
      const step = Math.max(1, Math.floor(Math.min(canvas.width, canvas.height) / 8));
      for (let y = 0; y < canvas.height; y += step) {
        for (let x = 0; x < canvas.width; x += step) {
          const i = (y * canvas.width + x) * 4;
          if (pixels[i + 3] && Math.max(pixels[i], pixels[i + 1], pixels[i + 2]) >= 28)
            return canvas.toDataURL("image/jpeg", 0.7);
        }
      }
      return null;
    } catch {
      return null;
    }
  }

  const players = videos.flatMap(video => {
    const url = video.currentSrc || (video.getAttribute("src")?.trim() && video.src)
      || video.querySelector('source[src]:not([src=""])')?.src;
    const playing = !video.paused && !video.ended;
    if (!url || video.error || !video.getClientRects().length ||
        getComputedStyle(video).visibility !== "visible" ||
        (video.checkVisibility && !video.checkVisibility({ checkOpacity: true, checkVisibilityCSS: true })) ||
        (!video.controls && (video.closest("a[href]") || ((video.loop || video.autoplay || playing) && video.muted))))
      return [];
    return [{ video, url, playing }];
  }).sort((a, b) => Number(b.playing) - Number(a.playing));
  const videoMetadata = document.querySelector('meta[property="og:video:secure_url"], meta[property="og:video:url"], meta[property="og:video"]')?.content;
  const canonical = document.querySelector('meta[property="og:url"]')?.content;
  const pageVideo = /^video(?:\.|$)/i.test(document.querySelector('meta[property="og:type"]')?.content ?? "") &&
    (!canonical || canonical === location.href) ? videoMetadata : null;
  const pagePoster = (pageVideo || players.length === 1) &&
    document.querySelector('meta[property="og:image"], meta[name="twitter:image"]')?.content;
  let youtube;
  if (["www.youtube.com", "youtube.com", "m.youtube.com"].includes(location.hostname)) {
    const watch = document.querySelector("ytd-watch-flexy[video-id]");
    youtube = {
      id: watch?.getAttribute("video-id"),
      heading: watch?.querySelector("ytd-watch-metadata h1, h1.title")?.textContent,
      metadataUrl: document.querySelector('meta[property="og:url"]')?.content,
      metadataTitle: document.querySelector('meta[property="og:title"]')?.content
    };
  }
  // Resource Timing can expose a manifest URL to its own document even when
  // the player uses a blob URL and the manifest is hosted on a CDN.
  const resources = performance.getEntriesByType("resource").reverse();
  const manifests = resources
    .filter(entry => !(entry.responseStatus >= 400) &&
      /^https?:\/\/[^?#]+\.(?:m3u8|mpd)(?:[?#]|$)/i.test(entry.name))
    .slice(0, 20)
    .map(entry => entry.name);
  const progressiveResources = videos.length === 1 && players[0]?.url.startsWith("blob:")
    ? resources.filter(entry => !(entry.responseStatus >= 400) &&
        ["video", "fetch", "xmlhttprequest"].includes(entry.initiatorType))
      .slice(0, 60).map(entry => entry.name)
    : [];
  return {
    url: location.href,
    contentType: document.contentType,
    title: document.title.trim().slice(0, 180),
    manifests,
    progressiveResources,
    pageVideo,
    pagePoster,
    youtube,
    reddit: redditPlayer(manifests),
    videos: players.map(({ video, url, playing }) => ({
      url,
      playing,
      poster: video.poster,
      title: (video.getAttribute("title") || video.getAttribute("aria-label") ||
        video.closest("figure")?.querySelector("figcaption")?.textContent || "").trim().slice(0, 180),
      frame: snapshot(video)
    }))
  };
}

function videoPreview(video) {
  if (typeof video?.frame === "string" && video.frame.length <= 95000 &&
      /^data:image\/jpeg;base64,[A-Za-z0-9+/]+=*$/.test(video.frame))
    return { url: video.frame, label: "Video frame" };
  const poster = sourceUrl(video?.poster);
  return poster ? { url: poster, label: "Video poster" } : null;
}

function mediaDirectory(value) {
  const source = sourceUrl(value);
  if (!source)
    return null;
  const url = new URL(source);
  const directory = url.pathname.slice(0, url.pathname.lastIndexOf("/") + 1);
  return directory.length > 1 ? url.origin + directory : null;
}
