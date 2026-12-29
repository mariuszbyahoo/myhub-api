// node --test scripts/tests/
// The coverage gate (scripts/coverage-gate.mjs). Each function has a positive, a negative and two
// edge-case tests (docs/testing.md).
import assert from "node:assert/strict";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { test } from "node:test";
import {
  parseCobertura, mergeReports, summarize, loadThresholds, evaluate, formatTable, run,
} from "../coverage-gate.mjs";

const ROOT = "/repo/";
const line = (n, hits, cond) =>
  cond ? `<line number="${n}" hits="${hits}" branch="True" condition-coverage="x% (${cond})" />`
       : `<line number="${n}" hits="${hits}" branch="False" />`;
const cls = (file, lines) => `<class name="C" filename="${file}"><methods><method name="M"><lines>${lines.join("")}</lines></method></methods><lines>${lines.join("")}</lines></class>`;
const pkg = (name, classes) => `<package name="${name}"><classes>${classes.join("")}</classes></package>`;
const doc = (packages, source = ROOT) =>
  `<?xml version="1.0"?><coverage line-rate="0"><sources><source>${source}</source></sources><packages>${packages.join("")}</packages></coverage>`;

const thresholdsText = (minimum, target = 95) => JSON.stringify({ line: { minimum, target } });
const summaryOf = (linePct) => ({ packages: [], total: { linePct } });

const tmp = (t) => {
  const d = fs.mkdtempSync(path.join(os.tmpdir(), "coverage-gate-"));
  t.after(() => fs.rmSync(d, { recursive: true, force: true }));
  return d;
};
const capture = () => {
  const o = { out: [], err: [] };
  o.streams = { out: (s) => o.out.push(s), err: (s) => o.err.push(s) };
  return o;
};

// parseCobertura

test("parseCobertura: reads lines and branch counts per package and file", () => {
  const lines = parseCobertura(doc([pkg("P", [cls("a.cs", [line(1, 3), line(2, 0, "1/2")])])]));
  assert.deepEqual(lines.get("P|/repo/a.cs|1"), { pkg: "P", hits: 3, bCovered: 0, bTotal: 0 });
  assert.deepEqual(lines.get("P|/repo/a.cs|2"), { pkg: "P", hits: 0, bCovered: 1, bTotal: 2 });
  assert.equal(lines.size, 2);
});

test("parseCobertura: rejects text that is not a Cobertura document", () => {
  assert.throws(() => parseCobertura("<html></html>"), /not a Cobertura document/);
  assert.throws(() => parseCobertura(undefined), /not a Cobertura document/);
});

test("parseCobertura: edge - a report with no packages gives no lines", () => {
  assert.equal(parseCobertura(doc([])).size, 0);
});

test("parseCobertura: edge - the same line listed under the method and the class counts once, highest hits", () => {
  const xml = doc([pkg("P", [cls("a.cs", [line(5, 0)]), cls("a.cs", [line(5, 7)])])]);
  const lines = parseCobertura(xml);
  assert.equal(lines.size, 1);
  assert.equal(lines.get("P|/repo/a.cs|5").hits, 7);
});

test("parseCobertura: edge - an absolute file name is kept as it is", () => {
  const lines = parseCobertura(doc([pkg("P", [cls("/abs/b.cs", [line(1, 1)])])]));
  assert.ok(lines.has("P|/abs/b.cs|1"));
});

// mergeReports

test("mergeReports: a line covered in either report is covered in the union", () => {
  const unit = parseCobertura(doc([pkg("P", [cls("a.cs", [line(1, 1), line(2, 0)])])]));
  const integ = parseCobertura(doc([pkg("P", [cls("a.cs", [line(1, 0), line(2, 4), line(3, 0)])])]));
  const merged = mergeReports([unit, integ]);
  assert.equal(merged.size, 3);
  assert.equal(merged.get("P|/repo/a.cs|1").hits, 1);
  assert.equal(merged.get("P|/repo/a.cs|2").hits, 4);
  assert.equal(merged.get("P|/repo/a.cs|3").hits, 0);
});

test("mergeReports: rejects a value that is not a list of reports", () => {
  assert.throws(() => mergeReports(new Map()), TypeError);
});

test("mergeReports: edge - no reports gives an empty union", () => {
  assert.equal(mergeReports([]).size, 0);
});

test("mergeReports: edge - branches keep the higher covered count and do not mutate the inputs", () => {
  const a = parseCobertura(doc([pkg("P", [cls("a.cs", [line(1, 1, "1/4")])])]));
  const b = parseCobertura(doc([pkg("P", [cls("a.cs", [line(1, 1, "3/4")])])]));
  const merged = mergeReports([a, b]);
  assert.equal(merged.get("P|/repo/a.cs|1").bCovered, 3);
  assert.equal(a.get("P|/repo/a.cs|1").bCovered, 1);
});

// summarize

test("summarize: totals per package and overall", () => {
  const lines = parseCobertura(doc([
    pkg("B", [cls("b.cs", [line(1, 1), line(2, 0, "1/2")])]),
    pkg("A", [cls("a.cs", [line(1, 1), line(2, 1)])]),
  ]));
  const s = summarize(lines);
  assert.deepEqual(s.packages.map((p) => p.name), ["A", "B"]);
  assert.equal(s.packages[1].linePct, 50);
  assert.equal(s.packages[1].branchPct, 50);
  assert.equal(s.total.linesCovered, 3);
  assert.equal(s.total.linesTotal, 4);
  assert.equal(s.total.linePct, 75);
});

test("summarize: rejects input that is not a Map of lines", () => {
  assert.throws(() => summarize([]), TypeError);
});

test("summarize: edge - nothing measurable counts as 100 %, not NaN", () => {
  const s = summarize(new Map());
  assert.equal(s.total.linePct, 100);
  assert.equal(s.total.branchPct, 100);
  assert.deepEqual(s.packages, []);
});

test("summarize: edge - a package without branches reports 100 % branches", () => {
  const s = summarize(parseCobertura(doc([pkg("P", [cls("a.cs", [line(1, 0)])])])));
  assert.equal(s.packages[0].linePct, 0);
  assert.equal(s.packages[0].branchPct, 100);
});

// loadThresholds

test("loadThresholds: reads the minimum and the target", () => {
  assert.deepEqual(loadThresholds(thresholdsText(86, 95)), { line: { minimum: 86, target: 95 } });
});

test("loadThresholds: rejects a file without line.minimum", () => {
  assert.throws(() => loadThresholds(JSON.stringify({ line: { target: 95 } })), /line.minimum/);
  assert.throws(() => loadThresholds("{not json"), SyntaxError);
});

test("loadThresholds: rejects a minimum above the target or outside 0..100", () => {
  assert.throws(() => loadThresholds(thresholdsText(96, 95)), /above/);
  assert.throws(() => loadThresholds(thresholdsText(-1)), /0 to 100/);
});

test("loadThresholds: edge - the bounds 0 and 100 are accepted", () => {
  assert.equal(loadThresholds(thresholdsText(0, 0)).line.minimum, 0);
  assert.equal(loadThresholds(thresholdsText(100, 100)).line.target, 100);
});

test("loadThresholds: edge - extra keys such as a description are ignored", () => {
  const text = JSON.stringify({ description: "x", line: { minimum: 50, target: 95, note: "y" } });
  assert.deepEqual(loadThresholds(text), { line: { minimum: 50, target: 95 } });
});

// evaluate

test("evaluate: passes above the minimum and says how far it can be raised", () => {
  const r = evaluate(summaryOf(86.1), loadThresholds(thresholdsText(80)));
  assert.equal(r.passed, true);
  assert.match(r.message, /can be raised to 86/);
});

test("evaluate: fails below the minimum", () => {
  const r = evaluate(summaryOf(85.99), loadThresholds(thresholdsText(86)));
  assert.equal(r.passed, false);
  assert.match(r.message, /below the minimum 86 %/);
});

test("evaluate: edge - exactly at the minimum passes and suggests no raise", () => {
  const r = evaluate(summaryOf(86), loadThresholds(thresholdsText(86)));
  assert.equal(r.passed, true);
  assert.doesNotMatch(r.message, /raised/);
});

test("evaluate: edge - a summary without a total line % is rejected", () => {
  assert.throws(() => evaluate({ packages: [] }, loadThresholds(thresholdsText(1))), TypeError);
  assert.throws(() => evaluate(summaryOf(NaN), loadThresholds(thresholdsText(1))), TypeError);
});

// formatTable

test("formatTable: one row per package and a total row", () => {
  const s = summarize(parseCobertura(doc([pkg("P", [cls("a.cs", [line(1, 1), line(2, 0)])])])));
  const rows = formatTable(s).split("\n");
  assert.equal(rows.length, 4);
  assert.equal(rows[2], "| P | 1 | 2 | 50.0 | 100.0 |");
  assert.equal(rows[3], "| **total** | 1 | 2 | 50.0 | 100.0 |");
});

test("formatTable: rejects a summary without packages", () => {
  assert.throws(() => formatTable({ total: summarize(new Map()).total }), TypeError);
});

test("formatTable: edge - an empty summary prints only the header and the total", () => {
  assert.equal(formatTable(summarize(new Map())).split("\n").length, 3);
});

test("formatTable: edge - Unicode package names are printed unchanged", () => {
  const s = summarize(parseCobertura(doc([pkg("Zażółć", [cls("a.cs", [line(1, 1)])])])));
  assert.match(formatTable(s), /\| Zażółć \| 1 \| 1 \| 100\.0 \|/);
});

// run

const fixture = (t, minimum) => {
  const dir = tmp(t);
  fs.writeFileSync(path.join(dir, "thresholds.json"), thresholdsText(minimum));
  fs.writeFileSync(path.join(dir, "unit.xml"), doc([pkg("P", [cls("a.cs", [line(1, 1), line(2, 0)])])]));
  fs.writeFileSync(path.join(dir, "int.xml"), doc([pkg("P", [cls("a.cs", [line(2, 1), line(3, 0)])])]));
  return dir;
};

test("run: exit 0 when the merged coverage meets the minimum", (t) => {
  const dir = fixture(t, 66);
  const c = capture();
  assert.equal(run(["--thresholds", "thresholds.json", "unit.xml", "int.xml"], { cwd: dir, ...c.streams }), 0);
  assert.match(c.out.join("\n"), /line coverage 66\.67 % >= minimum 66 %/);
});

test("run: exit 1 when the merged coverage is below the minimum", (t) => {
  const dir = fixture(t, 67);
  const c = capture();
  assert.equal(run(["--thresholds", "thresholds.json", "unit.xml", "int.xml"], { cwd: dir, ...c.streams }), 1);
  assert.match(c.err.join("\n"), /below the minimum 67 %/);
});

test("run: edge - no report files is a usage error, exit 2", (t) => {
  const c = capture();
  assert.equal(run(["--thresholds", "thresholds.json"], { cwd: fixture(t, 0), ...c.streams }), 2);
  assert.match(c.err.join("\n"), /usage/);
});

test("run: edge - a missing report or a dangling --thresholds is exit 2, not a pass", (t) => {
  const dir = fixture(t, 0);
  const c = capture();
  assert.equal(run(["--thresholds", "thresholds.json", "missing.xml"], { cwd: dir, ...c.streams }), 2);
  assert.equal(run(["unit.xml", "--thresholds"], { cwd: dir, ...c.streams }), 2);
});
