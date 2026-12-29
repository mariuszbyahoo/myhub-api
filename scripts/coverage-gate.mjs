#!/usr/bin/env node
// Coverage gate: merges Cobertura reports (unit + integration), prints coverage per project and in
// total, and fails when the total line coverage is below the minimum in test-coverage-thresholds.json.
//
//   node scripts/coverage-gate.mjs [--thresholds test-coverage-thresholds.json] <coverage.cobertura.xml>...
//
// Exit 0 = at or above the minimum, 1 = below, 2 = usage or input error.
// The minimum is raised after each test backfill batch and never lowered (docs/testing.md).
import fs from "node:fs";
import path from "node:path";
import { fileURLToPath } from "node:url";

const attr = (tag, name) => {
  const m = tag.match(new RegExp(`\\s${name}="([^"]*)"`));
  return m ? m[1] : undefined;
};

// One Cobertura document -> Map("<package>|<absolute file>|<line>" -> { pkg, hits, bCovered, bTotal }).
// Lines are listed twice in coverlet output (per method and per class); they collapse on the key.
export function parseCobertura(xml) {
  if (typeof xml !== "string" || !/<coverage[\s>]/.test(xml)) throw new Error("not a Cobertura document");
  const sources = [...xml.matchAll(/<source>([^<]*)<\/source>/g)].map((m) => m[1].trim());
  const root = sources[0] ?? "";
  const lines = new Map();
  let pkg = null;
  let file = null;
  for (const m of xml.matchAll(/<(package|class|line)\s[^>]*>/g)) {
    const tag = m[0];
    if (m[1] === "package") { pkg = attr(tag, "name") ?? ""; continue; }
    if (m[1] === "class") {
      const f = attr(tag, "filename") ?? "";
      file = path.isAbsolute(f) ? f : path.join(root, f);
      continue;
    }
    if (pkg === null || file === null) continue;
    const number = Number(attr(tag, "number"));
    const hits = Number(attr(tag, "hits"));
    if (!Number.isFinite(number) || !Number.isFinite(hits)) continue;
    let bCovered = 0;
    let bTotal = 0;
    const cond = attr(tag, "condition-coverage");
    if (attr(tag, "branch") === "True" && cond) {
      const c = cond.match(/\((\d+)\/(\d+)\)/);
      if (c) { bCovered = Number(c[1]); bTotal = Number(c[2]); }
    }
    const key = `${pkg}|${file}|${number}`;
    const prev = lines.get(key);
    if (!prev) lines.set(key, { pkg, hits, bCovered, bTotal });
    else {
      prev.hits = Math.max(prev.hits, hits);
      prev.bCovered = Math.max(prev.bCovered, bCovered);
      prev.bTotal = Math.max(prev.bTotal, bTotal);
    }
  }
  return lines;
}

// Union of several parsed reports. A line is covered when any report covered it. For branches the
// higher covered count wins: a lower bound, since the reports may have covered different branches.
export function mergeReports(reports) {
  if (!Array.isArray(reports)) throw new TypeError("reports must be an array");
  const merged = new Map();
  for (const r of reports) {
    for (const [key, v] of r) {
      const prev = merged.get(key);
      if (!prev) merged.set(key, { ...v });
      else {
        prev.hits = Math.max(prev.hits, v.hits);
        prev.bCovered = Math.max(prev.bCovered, v.bCovered);
        prev.bTotal = Math.max(prev.bTotal, v.bTotal);
      }
    }
  }
  return merged;
}

const pct = (covered, total) => (total === 0 ? 100 : (covered * 100) / total);

// Merged lines -> { packages: [{ name, linesCovered, linesTotal, linePct, branchPct }], total: {...} },
// packages sorted by name.
export function summarize(lines) {
  if (!(lines instanceof Map)) throw new TypeError("lines must be a Map");
  const byPkg = new Map();
  const total = { name: "total", linesCovered: 0, linesTotal: 0, bCovered: 0, bTotal: 0 };
  for (const v of lines.values()) {
    if (!byPkg.has(v.pkg)) byPkg.set(v.pkg, { name: v.pkg, linesCovered: 0, linesTotal: 0, bCovered: 0, bTotal: 0 });
    for (const s of [byPkg.get(v.pkg), total]) {
      s.linesTotal += 1;
      if (v.hits > 0) s.linesCovered += 1;
      s.bCovered += v.bCovered;
      s.bTotal += v.bTotal;
    }
  }
  const finish = (s) => ({
    name: s.name,
    linesCovered: s.linesCovered,
    linesTotal: s.linesTotal,
    linePct: pct(s.linesCovered, s.linesTotal),
    branchesCovered: s.bCovered,
    branchesTotal: s.bTotal,
    branchPct: pct(s.bCovered, s.bTotal),
  });
  const packages = [...byPkg.values()].sort((a, b) => a.name.localeCompare(b.name)).map(finish);
  return { packages, total: finish(total) };
}

// { line: { minimum, target } } from the thresholds file's text. minimum and target are 0..100.
export function loadThresholds(text) {
  const data = JSON.parse(text);
  const line = data?.line;
  const ok = (n) => typeof n === "number" && Number.isFinite(n) && n >= 0 && n <= 100;
  if (!line || !ok(line.minimum) || !ok(line.target)) {
    throw new Error("thresholds file needs line.minimum and line.target, numbers from 0 to 100");
  }
  if (line.minimum > line.target) throw new Error("line.minimum is above line.target");
  return { line: { minimum: line.minimum, target: line.target } };
}

// Total line % against the minimum. Passes at exactly the minimum.
export function evaluate(summary, thresholds) {
  const measured = summary?.total?.linePct;
  if (typeof measured !== "number" || !Number.isFinite(measured)) throw new TypeError("summary has no total line %");
  const { minimum, target } = thresholds.line;
  const passed = measured >= minimum;
  const raiseTo = Math.floor(measured);
  const message = passed
    ? `line coverage ${measured.toFixed(2)} % >= minimum ${minimum} % (target ${target} %)` +
      (raiseTo > minimum ? `; the minimum can be raised to ${raiseTo}` : "")
    : `line coverage ${measured.toFixed(2)} % is below the minimum ${minimum} % (target ${target} %)`;
  return { passed, measured, minimum, target, message };
}

export function formatTable(summary) {
  const row = (s) =>
    `| ${s.name} | ${s.linesCovered} | ${s.linesTotal} | ${s.linePct.toFixed(1)} | ${s.branchPct.toFixed(1)} |`;
  return [
    "| project | lines covered | lines total | line % | branch % |",
    "|---|---|---|---|---|",
    ...summary.packages.map(row),
    row({ ...summary.total, name: "**total**" }),
  ].join("\n");
}

// CLI entry. Returns the exit code; writes through the given streams.
export function run(argv, { cwd = process.cwd(), out = console.log, err = console.error } = {}) {
  let thresholdsPath = "test-coverage-thresholds.json";
  const files = [];
  for (let i = 0; i < argv.length; i++) {
    if (argv[i] === "--thresholds") {
      if (i + 1 >= argv.length) { err("--thresholds needs a path"); return 2; }
      thresholdsPath = argv[++i];
    } else files.push(argv[i]);
  }
  if (files.length === 0) { err("usage: coverage-gate.mjs [--thresholds file] <cobertura.xml>..."); return 2; }
  let thresholds;
  let summary;
  try {
    thresholds = loadThresholds(fs.readFileSync(path.resolve(cwd, thresholdsPath), "utf8"));
    const reports = files.map((f) => parseCobertura(fs.readFileSync(path.resolve(cwd, f), "utf8")));
    summary = summarize(mergeReports(reports));
  } catch (e) {
    err(`coverage gate: ${e.message}`);
    return 2;
  }
  out(formatTable(summary));
  const result = evaluate(summary, thresholds);
  (result.passed ? out : err)(`coverage gate: ${result.message}`);
  return result.passed ? 0 : 1;
}

if (process.argv[1] && fileURLToPath(import.meta.url) === path.resolve(process.argv[1])) {
  process.exitCode = run(process.argv.slice(2));
}
