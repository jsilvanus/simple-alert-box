// Pure logic for the alert list: no DOM, no network. Tested with node:test.

export const SEVERITIES = ["info", "warning", "serious"];

// Info and warning alerts are dimmed after this many milliseconds. Serious alerts never fade.
export const FADE_AFTER_MS = 10 * 60 * 1000;

/**
 * Parses Server-Sent Events text. `buffer` is what was left over from the last chunk.
 * Returns the complete events and the new leftover. Comment lines (heartbeats) are reported as `comment`.
 */
export function parseSse(buffer, chunk) {
  const text = (buffer + chunk).replace(/\r\n/g, "\n");
  const blocks = text.split("\n\n");
  const rest = blocks.pop() ?? "";
  const events = [];
  for (const block of blocks) {
    const event = { type: "message", data: "", id: null, comment: false };
    let hasData = false;
    for (const line of block.split("\n")) {
      if (line.startsWith(":")) {
        event.comment = true;
      } else if (line.startsWith("event:")) {
        event.type = line.slice(6).trim();
      } else if (line.startsWith("id:")) {
        event.id = line.slice(3).trim();
      } else if (line.startsWith("data:")) {
        event.data += (hasData ? "\n" : "") + line.slice(5).replace(/^ /, "");
        hasData = true;
      }
    }
    if (hasData || event.comment) events.push(event);
  }
  return { events, rest };
}

/** Turns one received alert (from the source) into the shape the list uses. Returns null when unusable. */
export function readAlert(raw) {
  if (!raw || typeof raw !== "object") return null;
  if (!Number.isInteger(raw.id) || raw.id < 1) return null;
  const severity = SEVERITIES.includes(raw.severity) ? raw.severity : "info";
  return {
    id: raw.id,
    at: Number.isFinite(raw.at) ? raw.at : Date.now(),
    severity,
    source: String(raw.source ?? "unknown"),
    key: String(raw.key ?? `${raw.source}:${raw.title}`),
    title: String(raw.title ?? ""),
    text: String(raw.text ?? "")
  };
}

/**
 * Keeps the list in arrival order (oldest first) and folds repeats of the same key into one row.
 * A repeat moves the row to the newest position and counts up.
 */
export function addAlert(list, alert) {
  const index = list.findIndex((row) => row.key === alert.key && row.severity === alert.severity);
  if (index === -1) return [...list, { ...alert, repeats: 1, firstAt: alert.at }];
  const previous = list[index];
  const merged = { ...alert, repeats: previous.repeats + 1, firstAt: previous.firstAt };
  return [...list.slice(0, index), ...list.slice(index + 1), merged];
}

/**
 * Filters the list. `types` are the sources to show (empty means all); `severities` likewise.
 * Hidden ids are removed. Newest first.
 */
export function visibleAlerts(list, { types = [], severities = [], hidden = new Set() } = {}) {
  return list
    .filter((row) => !hidden.has(row.id))
    .filter((row) => types.length === 0 || types.includes(row.source))
    .filter((row) => severities.length === 0 || severities.includes(row.severity))
    .slice()
    .reverse();
}

/** True when an info or warning alert is old enough to be dimmed. Serious alerts never fade. */
export function isFaded(row, now = Date.now()) {
  return row.severity !== "serious" && now - row.at >= FADE_AFTER_MS;
}

/** The distinct sources seen so far, for the type filter. */
export function sourcesOf(list) {
  return [...new Set(list.map((row) => row.source))].sort();
}

/**
 * Connection state from the time of the last data. `lostAfterMs` is how long silence counts as lost
 * (the source sends a heartbeat every 15 s).
 */
export function connectionState({ connected, lastDataAt, now = Date.now(), lostAfterMs = 45_000 }) {
  if (!connected) return "lost";
  if (lastDataAt == null) return "connecting";
  return now - lastDataAt > lostAfterMs ? "lost" : "ok";
}

/** Exponential reconnect delay: 2 s, 4 s, 8 s ... capped at 60 s. */
export function reconnectDelay(attempt) {
  return Math.min(60_000, 2_000 * 2 ** Math.max(0, attempt - 1));
}

/** Receipt URL for an alert id, relative to the source's base URL. */
export function receiptUrl(baseUrl, id) {
  return `${baseUrl.replace(/\/+$/, "")}/api/v1/screen/alerts/${encodeURIComponent(String(id))}/received`;
}

export function streamUrl(baseUrl) {
  return `${baseUrl.replace(/\/+$/, "")}/api/v1/screen/alerts/stream`;
}

export const INDICATOR_STATES = ["ok", "problem", "off", "waiting", "unknown"];
export const BROADCAST_STATES = ["none", "not_ready", "ready", "live", "ended", "unknown"];
export const ENCODER_STATES = ["sending", "not_sending", "unknown"];

/**
 * Reads the selected broadcast line from the source. Anything unexpected becomes "unknown"; never "ready".
 */
export function readBroadcast(raw) {
  const unknown = { state: "unknown", id: null, title: null, startsAt: null, missing: [], encoder: "unknown" };
  if (!raw || typeof raw !== "object") return unknown;
  if (!BROADCAST_STATES.includes(raw.state)) return unknown;
  const text = (v, max) => (typeof v === "string" && v.length > 0 ? v.slice(0, max) : null);
  const missing = Array.isArray(raw.missing)
    ? raw.missing.filter((m) => typeof m === "string").slice(0, 5).map((m) => m.slice(0, 100))
    : [];
  return {
    state: raw.state,
    id: text(raw.id, 100),
    title: text(raw.title, 200),
    startsAt: text(raw.startsAt, 40),
    missing,
    encoder: ENCODER_STATES.includes(raw.encoder) ? raw.encoder : "unknown"
  };
}

/** The start time in Helsinki time, for example "24/12, 20:00". Empty when unknown. */
export function formatStart(iso) {
  if (!iso) return "";
  const at = new Date(iso);
  if (Number.isNaN(at.getTime())) return "";
  return new Intl.DateTimeFormat("en-GB", { timeZone: "Europe/Helsinki", day: "2-digit", month: "2-digit", hour: "2-digit", minute: "2-digit", hour12: false }).format(at).replace(", ", " ");
}

/**
 * The broadcast in plain words: what is selected and whether it is ready to go. The encoder is a separate
 * note, never a fault: it usually starts sending just before the start.
 */
export function broadcastLine(b) {
  const when = formatStart(b?.startsAt);
  const name = b?.title ? (when ? `${b.title}, ${when}` : b.title) : when;
  const encoder = b?.encoder === "sending" ? "Encoder sending." : b?.encoder === "not_sending" ? "Encoder not sending yet." : "Encoder: unknown.";
  switch (b?.state) {
    case "none":
      return { state: "none", text: "No broadcast selected." };
    case "not_ready": {
      const missing = b.missing?.length ? ` Missing: ${b.missing.join("; ")}.` : "";
      return { state: "not_ready", text: `${name ? name + ". " : ""}Selected, not ready.${missing} ${encoder}` };
    }
    case "ready":
      return { state: "ready", text: `${name ? name + ". " : ""}Ready to go. ${encoder}` };
    case "live":
      return { state: "live", text: `${name ? name + ". " : ""}Live.` };
    case "ended":
      return { state: "ended", text: `${name ? name + ". " : ""}Ended.` };
    default:
      return { state: "unknown", text: "Broadcast: unknown." };
  }
}

/**
 * Reads an indicator snapshot from the source. Anything unexpected becomes "unknown" for that item,
 * so a bad or missing value never shows as "ok".
 */
export function readIndicators(raw) {
  const list = Array.isArray(raw?.indicators) ? raw.indicators : [];
  const gateway = raw?.gateway === "ok" ? "ok" : "unknown";
  return {
    at: Number.isFinite(raw?.at) ? raw.at : Date.now(),
    gateway,
    broadcast: gateway === "ok" ? readBroadcast(raw?.broadcast) : readBroadcast(null),
    indicators: list
      .filter((i) => i && typeof i.id === "string")
      .map((i) => ({
        id: i.id,
        label: String(i.label ?? i.id),
        state: gateway === "ok" && INDICATOR_STATES.includes(i.state) ? i.state : "unknown"
      }))
  };
}

/** Symbol and words for one indicator state. Colour is never the only signal. */
export function indicatorLook(state) {
  switch (state) {
    case "ok":
      return { symbol: "✓", word: "ok" };
    case "problem":
      return { symbol: "✕", word: "problem" };
    case "off":
      return { symbol: "–", word: "off" };
    case "waiting":
      return { symbol: "·", word: "waiting" };
    default:
      return { symbol: "?", word: "unknown" };
  }
}
