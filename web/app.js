// The alert list. Read only: it listens to the alert source and confirms each alert it has shown.
// Hiding, filtering and clearing are local to this window. Nothing else is sent back.
import {
  addAlert,
  connectionState,
  isFaded,
  parseSse,
  indicatorLook,
  readAlert,
  readIndicators,
  broadcastLine,
  reconnectDelay,
  receiptUrl,
  sourcesOf,
  streamUrl,
  visibleAlerts
} from "./alerts-core.js";

const $ = (id) => document.getElementById(id);
const state = {
  // Host mode (the Windows program): the program makes the connection and passes events here as web messages.
  // Browser mode (development only, ?source=...): the page connects itself. The token never enters the page.
  hostMode: window.ALERT_BOX_HOST === true,
  config: null,          // { baseUrl } in browser mode only
  list: [],              // alerts in arrival order, folded by key
  lastId: 0,             // newest alert id seen (for Last-Event-ID and to skip replays)
  hidden: new Set(),
  showHidden: false,
  severities: [],        // empty = all
  types: [],             // empty = all
  connected: false,
  lastDataAt: null,
  attempt: 0,
  lostSince: null,
  reason: null,          // host mode: why the link is down, in plain words
  indicators: null       // latest snapshot from the source, or null before the first one
};

function authHeaders(extra = {}) {
  return { ...extra };
}

function formatTime(ms) {
  return new Date(ms).toLocaleTimeString("fi-FI", { hour: "2-digit", minute: "2-digit", second: "2-digit" });
}

function render() {
  const status = $("status");
  let stateName = "lost";
  let label = "No source set";
  if (state.config || state.hostMode) {
    stateName = connectionState({ connected: state.connected, lastDataAt: state.lastDataAt });
    if (stateName === "ok") label = "Connected";
    if (stateName === "connecting") label = "Connecting…";
    if (stateName === "lost") {
      const since = state.lostSince ? ` since ${formatTime(state.lostSince)}` : "";
      const why = state.reason ? ` Reason: ${state.reason}.` : "";
      label = `No connection to the source${since}.${why} Retrying.`;
    }
  }
  status.dataset.state = stateName;
  status.textContent = label;

  const rows = visibleAlerts(state.list, {
    types: state.types,
    severities: state.severities,
    hidden: state.showHidden ? new Set() : state.hidden
  });
  const list = $("list");
  list.replaceChildren(...rows.map(renderRow));
  $("empty").hidden = rows.length > 0;
  renderTypes();
  renderIndicators();
}

function renderRow(row) {
  const item = document.createElement("li");
  item.className = "row" + (isFaded(row) ? " faded" : "");
  item.dataset.severity = row.severity;
  item.dataset.id = String(row.id);

  const body = document.createElement("div");
  const title = document.createElement("div");
  title.className = "title";
  title.textContent = row.title || row.key;
  const meta = document.createElement("div");
  meta.className = "meta";
  const repeats = row.repeats > 1 ? ` · ${row.repeats} times, first ${formatTime(row.firstAt)}` : "";
  meta.textContent = `${formatTime(row.at)} · ${row.severity} · ${row.source}${repeats}`;
  body.append(title, meta);
  if (row.text) {
    const text = document.createElement("div");
    text.className = "text";
    text.textContent = row.text;
    body.append(text);
  }

  const hide = document.createElement("button");
  hide.type = "button";
  hide.className = "hide";
  hide.textContent = state.hidden.has(row.id) ? "Hidden" : "Hide";
  hide.disabled = state.hidden.has(row.id);
  hide.setAttribute("aria-label", `Hide alert: ${row.title || row.key}`);
  hide.addEventListener("click", () => {
    state.hidden.add(row.id);
    render();
  });

  item.append(body, hide);
  return item;
}

function renderTypes() {
  const box = $("types");
  const sources = sourcesOf(state.list);
  if (sources.length === 0) {
    box.replaceChildren(Object.assign(document.createElement("span"), { className: "muted", textContent: "No alerts yet" }));
    return;
  }
  box.replaceChildren(
    ...sources.map((source) => {
      const label = document.createElement("label");
      const input = document.createElement("input");
      input.type = "checkbox";
      input.value = source;
      input.checked = state.types.length === 0 || state.types.includes(source);
      input.addEventListener("change", () => {
        const all = sourcesOf(state.list);
        const chosen = [...box.querySelectorAll("input:checked")].map((b) => b.value);
        state.types = chosen.length === all.length ? [] : chosen;
        render();
      });
      label.append(input, document.createTextNode(` ${source}`));
      return label;
    })
  );
}

async function confirmReceipt(id) {
  if (state.hostMode) {
    // The program sends the receipt to the source. Only the id comes here.
    window.chrome?.webview?.postMessage({ type: "receipt", id });
    return;
  }
  try {
    await fetch(receiptUrl(state.config.baseUrl, id), { method: "POST", headers: authHeaders(), keepalive: true });
  } catch {
    // A missed receipt only means the source does not count this alert as shown. Nothing else is retried.
  }
}

function renderBroadcast() {
  const line = $("broadcast");
  const snap = state.indicators;
  const look = broadcastLine(snap?.broadcast ?? null);
  line.dataset.state = look.state;
  line.textContent = snap ? look.text : "Broadcast: waiting for the source";
}

function renderIndicators() {
  const row = $("indicators");
  renderBroadcast();
  const snap = state.indicators;
  if (!snap) {
    row.replaceChildren(Object.assign(document.createElement("span"), { className: "muted", textContent: "Connections: waiting for the source" }));
    return;
  }
  const items = snap.gateway === "ok" ? snap.indicators : readIndicators({ ...snap, gateway: "unknown" }).indicators;
  row.replaceChildren(
    ...items.map((item) => {
      const look = indicatorLook(item.state);
      const chip = document.createElement("span");
      chip.className = "chip";
      chip.dataset.state = item.state;
      chip.setAttribute("aria-label", `${item.label}: ${look.word}`);
      chip.textContent = `${look.symbol} ${item.label}`;
      const word = document.createElement("span");
      word.className = "chip-word";
      word.textContent = look.word;
      chip.append(word);
      return chip;
    })
  );
}

/** Host mode: messages from the program. Status sets the link state; sse frames are handled like parsed events. */
function onHostMessage(msg) {
  if (!msg || typeof msg !== "object") return;
  if (msg.type === "capabilities") {
    $("open-picontrol").hidden = msg.picontrol !== true;
    return;
  }
  if (msg.type === "status") {
    state.connected = msg.state === "connected";
    state.reason = msg.state === "lost" ? (msg.reason ?? null) : null;
    if (state.connected) {
      state.lostSince = null;
      state.lastDataAt = Date.now();
    } else if (msg.state === "lost") {
      state.lostSince ??= Date.now();
    }
    render();
    return;
  }
  if (msg.type === "sse") {
    state.lastDataAt = Date.now();
    state.connected = true;
    state.lostSince = null;
    state.reason = null;
    if (msg.event === "comment") {
      render();
      return;
    }
    handleEvent({ type: msg.event, data: msg.data, id: msg.id == null ? null : String(msg.id) });
  }
}

function handleEvent(event) {
  if (event.type === "indicators" && event.data) {
    try {
      state.indicators = readIndicators(JSON.parse(event.data));
      renderIndicators();
    } catch {
      // A malformed snapshot is ignored; the last valid one stays until the next.
    }
    return;
  }
  if (event.type !== "alert" || !event.data) return;
  let alert;
  try {
    alert = readAlert(JSON.parse(event.data));
  } catch {
    return;
  }
  if (!alert || alert.id <= state.lastId) return;
  state.lastId = alert.id;
  state.list = addAlert(state.list, alert);
  render();
  void confirmReceipt(alert.id);
}

async function connectOnce() {
  const headers = authHeaders(state.lastId ? { "last-event-id": String(state.lastId) } : {});
  const response = await fetch(streamUrl(state.config.baseUrl), { headers, cache: "no-store" });
  if (!response.ok) throw new Error(`HTTP ${response.status}`);
  state.connected = true;
  state.attempt = 0;
  state.lostSince = null;
  state.lastDataAt = Date.now();
  render();
  const reader = response.body.getReader();
  const decoder = new TextDecoder();
  let buffer = "";
  for (;;) {
    const { value, done } = await reader.read();
    if (done) break;
    state.lastDataAt = Date.now();
    const parsed = parseSse(buffer, decoder.decode(value, { stream: true }));
    buffer = parsed.rest;
    for (const event of parsed.events) handleEvent(event);
  }
  throw new Error("stream closed");
}

async function connectLoop() {
  for (;;) {
    try {
      await connectOnce();
    } catch {
      state.connected = false;
      state.attempt += 1;
      state.lostSince ??= Date.now();
      render();
      await new Promise((resolve) => setTimeout(resolve, reconnectDelay(state.attempt)));
    }
  }
}

async function loadConfig() {
  const source = new URLSearchParams(location.search).get("source");
  return source ? { baseUrl: source } : null;
}

function wireControls() {
  $("open-picontrol").addEventListener("click", () => {
    // Only the press goes to the program; it opens the saved address itself.
    window.chrome?.webview?.postMessage({ type: "open-picontrol" });
  });
  $("toggle-filters").addEventListener("click", (event) => {
    const panel = $("filters");
    panel.hidden = !panel.hidden;
    event.currentTarget.setAttribute("aria-expanded", String(!panel.hidden));
  });
  for (const box of document.querySelectorAll('input[name="severity"]')) {
    box.checked = true;
    box.addEventListener("change", () => {
      const chosen = [...document.querySelectorAll('input[name="severity"]:checked')].map((b) => b.value);
      state.severities = chosen.length === 3 ? [] : chosen;
      render();
    });
  }
  $("show-hidden").addEventListener("click", (event) => {
    state.showHidden = !state.showHidden;
    event.currentTarget.textContent = state.showHidden ? "Hide the hidden" : "Show hidden alerts";
    render();
  });
}

async function main() {
  wireControls();
  if (state.hostMode) {
    window.chrome.webview.addEventListener("message", (event) => onHostMessage(event.data));
    state.config = { host: true };
    render();
    setInterval(render, 5_000);
    window.chrome.webview.postMessage({ type: "ready" });
    return;
  }
  state.config = await loadConfig();
  render();
  // Keeps the "lost" state current while the stream is quiet.
  setInterval(render, 5_000);
  if (state.config?.baseUrl) void connectLoop();
}

void main();
