// Forwards tab reports and download progress to the Glass Widgets app on this Mac.
// Everything goes to 127.0.0.1 only; nothing is sent over the internet.

// The app takes the first free port of these (two people logged in to one Mac each run a copy).
// Keep in step with AppEnv.localAPIPorts and host_permissions in manifest.json.
const PORTS = [47811, 47814, 47815, 47816, 47817, 47818];
const HEADERS = { "content-type": "application/json", "x-glass-widgets": "1" };
const RETRY_AFTER = 15000;

let base = null; // "http://127.0.0.1:<port>" once found
let searching = null;
let lastMiss = 0;

async function ping(port) {
  try {
    const res = await fetch(`http://127.0.0.1:${port}/v1/ping`, { headers: HEADERS, signal: AbortSignal.timeout(1000) });
    return res.ok && (await res.json()).app === "GlassWidgets";
  } catch {
    return false;
  }
}

// Finds the app, at most once per RETRY_AFTER while it isn't running.
function findApp() {
  if (base) return Promise.resolve(base);
  if (searching) return searching;
  if (Date.now() - lastMiss < RETRY_AFTER) return Promise.resolve(null);
  searching = (async () => {
    for (const port of PORTS) {
      if (await ping(port)) return (base = `http://127.0.0.1:${port}`);
    }
    lastMiss = Date.now();
    return null;
  })().finally(() => (searching = null));
  return searching;
}

async function post(path, body, retried = false) {
  const url = await findApp();
  if (!url) return; // App isn't running. That's fine.
  try {
    await fetch(url + path, { method: "POST", headers: HEADERS, body: JSON.stringify(body) });
  } catch {
    // The app quit or moved to another port: look again once.
    base = null;
    if (!retried) post(path, body, true);
  }
}

post("/v1/hello", {});

chrome.runtime.onMessage.addListener((msg, sender) => {
  if (msg && msg.type === "ai-tab" && sender.tab && sender.tab.id != null) {
    post("/v1/ai/tab", { tabId: sender.tab.id, ...msg.state });
  }
});

chrome.tabs.onRemoved.addListener((tabId) => post("/v1/ai/tab-closed", { tabId }));

// ---- Downloads

// The file's name, from its path once Chrome has picked one, else from the URL without its query
// and fragment (a signed link's query holds its credentials). data: and blob: URLs have no name.
function fileName(item) {
  let name = "";
  if (item.filename) {
    name = item.filename.split(/[\\/]/).pop();
  } else {
    const url = item.finalUrl || item.url || "";
    if (/^https?:/i.test(url)) {
      const last = url.split(/[?#]/)[0].split("/").pop() || "";
      try {
        name = decodeURIComponent(last);
      } catch {
        name = last;
      }
    }
  }
  name = name.replace(/[\u0000-\u001f]/g, " ").trim();
  return (name || "Download").slice(0, 80);
}

let polling = false;

async function pollDownloads() {
  const items = await chrome.downloads.search({ state: "in_progress" });
  for (const item of items) {
    post("/v1/tasks", {
      id: "dl-" + item.id,
      title: fileName(item),
      source: "download",
      state: "progress",
      progress: item.totalBytes > 0 ? item.bytesReceived / item.totalBytes : null,
    });
  }
  if (items.length > 0) {
    setTimeout(pollDownloads, 2000);
  } else {
    polling = false;
  }
}

function startPolling() {
  if (polling) return;
  polling = true;
  pollDownloads();
}

chrome.downloads.onCreated.addListener((item) => {
  post("/v1/tasks", { id: "dl-" + item.id, title: fileName(item), source: "download", state: "start" });
  startPolling();
});

chrome.downloads.onChanged.addListener((delta) => {
  const id = "dl-" + delta.id;
  if (delta.state && delta.state.current === "complete") {
    post("/v1/tasks", { id, source: "download", state: "end", code: 0 });
  } else if (delta.state && delta.state.current === "interrupted") {
    post("/v1/tasks", { id, source: "download", state: "end", code: 1 });
  } else {
    startPolling();
  }
});

