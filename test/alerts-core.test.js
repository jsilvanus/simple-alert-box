import { test } from "node:test";
import assert from "node:assert/strict";
import {
  addAlert,
  connectionState,
  isFaded,
  parseSse,
  readAlert,
  reconnectDelay,
  receiptUrl,
  sourcesOf,
  streamUrl,
  visibleAlerts,
  FADE_AFTER_MS
} from "../web/alerts-core.js";

const raw = (id, extra = {}) => ({
  id,
  at: 1_000_000 + id,
  severity: "warning",
  source: "pitest",
  key: `pitest:k${id}`,
  title: `Alert ${id}`,
  text: "",
  ...extra
});

test("parseSse: complete events, heartbeats, and a partial tail kept for later", () => {
  const first = parseSse("", "id: 1\nevent: alert\ndata: {\"id\":1}\n\n: keep-alive\n\nid: 2\nevent: al");
  assert.equal(first.events.length, 2);
  assert.equal(first.events[0].type, "alert");
  assert.equal(first.events[0].id, "1");
  assert.equal(first.events[0].data, "{\"id\":1}");
  assert.equal(first.events[1].comment, true);
  assert.equal(first.rest, "id: 2\nevent: al");
  const second = parseSse(first.rest, "ert\ndata: {\"id\":2}\n\n");
  assert.equal(second.events.length, 1);
  assert.equal(second.events[0].data, "{\"id\":2}");
});

test("parseSse: CRLF line endings and multi-line data", () => {
  const { events } = parseSse("", "event: alert\r\ndata: a\r\ndata: b\r\n\r\n");
  assert.equal(events[0].data, "a\nb");
});

test("readAlert: refuses bad ids and clamps unknown severity to info", () => {
  assert.equal(readAlert(null), null);
  assert.equal(readAlert({ id: 0 }), null);
  assert.equal(readAlert({ id: "3" }), null);
  assert.equal(readAlert(raw(3, { severity: "loud" })).severity, "info");
});

test("addAlert: a repeat with the same key and severity counts up and moves to the newest row", () => {
  let list = [];
  list = addAlert(list, readAlert(raw(1)));
  list = addAlert(list, readAlert(raw(2, { key: "pitest:same" })));
  list = addAlert(list, readAlert(raw(3, { key: "pitest:same" })));
  assert.equal(list.length, 2);
  assert.equal(list[1].id, 3);
  assert.equal(list[1].repeats, 2);
  assert.equal(list[1].firstAt, 1_000_002);
});

test("visibleAlerts: newest first, filtered by type (source) and severity, hidden ids removed", () => {
  let list = [];
  list = addAlert(list, readAlert(raw(1, { source: "picam", severity: "serious" })));
  list = addAlert(list, readAlert(raw(2, { source: "pitimer", severity: "info" })));
  list = addAlert(list, readAlert(raw(3, { source: "picam", severity: "info" })));
  assert.deepEqual(visibleAlerts(list).map((r) => r.id), [3, 2, 1]);
  assert.deepEqual(visibleAlerts(list, { types: ["picam"] }).map((r) => r.id), [3, 1]);
  assert.deepEqual(visibleAlerts(list, { severities: ["serious"] }).map((r) => r.id), [1]);
  assert.deepEqual(visibleAlerts(list, { hidden: new Set([3]) }).map((r) => r.id), [2, 1]);
  assert.deepEqual(sourcesOf(list), ["picam", "pitimer"]);
});

test("isFaded: info and warning fade after ten minutes, serious never does", () => {
  const row = readAlert(raw(1, { at: 0, severity: "info" }));
  assert.equal(isFaded(row, FADE_AFTER_MS - 1), false);
  assert.equal(isFaded(row, FADE_AFTER_MS), true);
  assert.equal(isFaded({ ...row, severity: "serious" }, FADE_AFTER_MS * 10), false);
});

test("connectionState: connecting, ok, lost after silence or when disconnected", () => {
  assert.equal(connectionState({ connected: true, lastDataAt: null }), "connecting");
  assert.equal(connectionState({ connected: true, lastDataAt: 1000, now: 2000 }), "ok");
  assert.equal(connectionState({ connected: true, lastDataAt: 1000, now: 1000 + 46_000 }), "lost");
  assert.equal(connectionState({ connected: false, lastDataAt: 1000, now: 1001 }), "lost");
});

test("reconnectDelay: doubles from 2 s and stops at 60 s", () => {
  assert.equal(reconnectDelay(1), 2000);
  assert.equal(reconnectDelay(2), 4000);
  assert.equal(reconnectDelay(10), 60_000);
});

test("URLs: trailing slashes in the base are removed; ids are encoded", () => {
  assert.equal(streamUrl("https://alerts.example.invalid/"), "https://alerts.example.invalid/api/v1/screen/alerts/stream");
  assert.equal(receiptUrl("https://alerts.example.invalid", 7), "https://alerts.example.invalid/api/v1/screen/alerts/7/received");
});
