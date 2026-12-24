// Simulated alert source for testing the list without a real source: node tools/simulate-source.mjs [port]
// Serves the same routes as the alert channel in the OpenAPI document (stream, receipts, and a POST for test alerts),
// and publishes a fixed set of fake alerts every few seconds. No addresses, no tokens.
import { createServer } from "node:http";

const port = Number(process.argv[2] ?? 8787);
const CORS = {
  "access-control-allow-origin": "*",
  "access-control-allow-headers": "authorization, content-type, last-event-id",
  "access-control-allow-methods": "GET, POST, OPTIONS"
};
let nextId = 1;
const buffer = [];
const clients = new Set();
const received = new Map();

function publish(input) {
  const alert = {
    id: nextId++,
    at: Date.now(),
    severity: input.severity ?? "info",
    source: input.source,
    key: input.key ?? `${input.source}:${input.title}`,
    title: input.title,
    text: input.text ?? ""
  };
  buffer.push(alert);
  if (buffer.length > 200) buffer.splice(0, buffer.length - 200);
  for (const res of clients) res.write(`id: ${alert.id}\nevent: alert\ndata: ${JSON.stringify(alert)}\n\n`);
  return alert;
}

const script = [
  { severity: "info", source: "pitest", title: "Simulated alert started", text: "Test source for the alert box." },
  { severity: "warning", source: "picam", title: "Camera 2 slow", text: "Frames arrive late. Watching." },
  { severity: "serious", source: "picam", title: "Camera 1 frozen", text: "No pictures for 20 seconds. Restart requested." },
  { severity: "info", source: "pitimer", title: "Timer step done", text: "" },
  { severity: "serious", source: "pitube", title: "Captions stopped", text: "No caption text for 60 seconds." }
];
let step = 0;
setInterval(() => {
  const next = script[step % script.length];
  step += 1;
  publish(next);
}, 4000).unref();

// Indicator snapshot, as the source would send it: ATEM and sound system off (AV rack off), cam2 frozen,
// captions and YouTube ok. Sent on every stream connect and every 20 s.
function indicatorSnapshot() {
  return {
    at: Date.now(),
    gateway: "ok",
    indicators: [
      { id: "atem", label: "ATEM", state: "off" },
      { id: "encoder", label: "Encoder", state: "off" },
      { id: "soundweb", label: "Sound system", state: "off" },
      { id: "cam1", label: "Camera 1", state: "ok" },
      { id: "cam2", label: "Camera 2", state: "problem" },
      { id: "captions", label: "Captions (voice, auditor)", state: "waiting" },
      { id: "youtube", label: "YouTube", state: "ok" }
    ],
    broadcast: {
      state: "not_ready",
      id: "sim-broadcast",
      title: "Jouluyön messu (simulated)",
      startsAt: "2026-12-24T20:00:00.000Z",
      missing: ["no stream bound yet"],
      encoder: "not_sending"
    }
  };
}
setInterval(() => {
  const frame = `event: indicators\ndata: ${JSON.stringify(indicatorSnapshot())}\n\n`;
  for (const res of clients) res.write(frame);
}, 20_000).unref();

createServer((req, res) => {
  const url = new URL(req.url ?? "/", "http://localhost");
  if (req.method === "OPTIONS") return res.writeHead(204, CORS).end();
  if (req.method === "GET" && url.pathname === "/api/v1/screen/alerts/stream") {
    const last = Number.parseInt(String(req.headers["last-event-id"] ?? "0"), 10) || 0;
    res.writeHead(200, { ...CORS, "content-type": "text/event-stream", "cache-control": "no-cache" });
    for (const alert of buffer) if (alert.id > last) res.write(`id: ${alert.id}\nevent: alert\ndata: ${JSON.stringify(alert)}\n\n`);
    res.write(`event: indicators\ndata: ${JSON.stringify(indicatorSnapshot())}\n\n`);
    clients.add(res);
    const heartbeat = setInterval(() => res.write(": keep-alive\n\n"), 15_000);
    heartbeat.unref();
    req.on("close", () => {
      clients.delete(res);
      clearInterval(heartbeat);
    });
    return;
  }
  const receipt = /^\/api\/v1\/screen\/alerts\/(\d+)\/received$/.exec(url.pathname);
  if (req.method === "POST" && receipt) {
    received.set(Number(receipt[1]), (received.get(Number(receipt[1])) ?? 0) + 1);
    console.log(`receipt for alert ${receipt[1]}`);
    return res.writeHead(204, CORS).end();
  }
  if (req.method === "POST" && url.pathname === "/api/v1/screen/alerts") {
    let body = "";
    req.on("data", (c) => (body += c));
    req.on("end", () => {
      try {
        const alert = publish(JSON.parse(body));
        res.writeHead(202, { ...CORS, "content-type": "application/json" }).end(JSON.stringify(alert));
      } catch {
        res.writeHead(400, CORS).end();
      }
    });
    return;
  }
  res.writeHead(404, CORS).end();
}).listen(port, "127.0.0.1", () => console.log(`simulated alert source on http://127.0.0.1:${port}`));
