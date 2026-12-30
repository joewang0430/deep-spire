// node sum_search.js DIR [--lines]   summarizes DIR/result.json and DIR/solver.log of one search test run
const fs = require("fs"), path = require("path");
const dir = process.argv[2], lines = process.argv.includes("--lines");
const r = JSON.parse(fs.readFileSync(path.join(dir, "result.json"), "utf8"));
console.log(`error: '${r.error}' fights ${r.fights} positions ${r.positions} synced ${r.synced} not_synced ${r.not_synced} sync_ms median ${r.sync_ms_median} seconds ${r.seconds_total}`);
let all = 0, kept = 0, fresh = 0, miss = 0, diverged = 0, wins = 0, exhausted = 0, none = 0, nps = [], firstWin = [];
for (const f of r.fight_list) {
  let first = null, last = null, best = null;
  for (const p of f.positions) {
    const s = p.search; if (!s) continue; all++;
    if (s.none) { none++; continue; }
    if (s.note.startsWith("kept ") && !s.note.startsWith("kept nothing")) kept++;
    else if (s.note === "new tree") fresh++;
    else if (s.note.includes("NOT FOUND")) diverged++; else miss++;
    if (s.ends === "Win") { wins++; if (first === null) first = p.number; if (best === null || s.score > best) best = s.score; }
    if (s.exhausted) exhausted++;
    if (s.nodes_per_s > 0) nps.push(s.nodes_per_s);
    last = s;
    if (lines) console.log(`  #${p.number} r${p.round} ${s.ends}${s.exhausted ? " EXH" : ""}${s.paused ? " PAUSED:" + s.paused : ""} nodes=${s.nodes} nps=${Math.round(s.nodes_per_s)} mb=${s.tree_mb} hp ${s.hp_now}->${s.hp_end} score=${s.score} endR=${s.end_round} len=${s.line_moves} | ${s.note}\n       ${s.line}`);
  }
  const n0 = f.positions.length ? f.positions[0].number : 0;
  console.log(`${f.file.replace(/^\d+-\d+_/, "").replace(".mcr", "")}: ok=${f.playback_ok} sums=${f.playback_checksums} positions=${f.positions.length} first win at position ${first === null ? "-" : first - n0 + 1}, best win score ${best}, last hp_now ${last ? last.hp_now : "?"}`);
}
nps.sort((a, b) => a - b);
console.log(`searched positions ${all}: kept-part-of-tree ${kept}, new tree ${fresh}, not in old tree ${miss}, NOT FOUND though all moves tried ${diverged}, no result ${none}; showing a win ${wins}, exhausted ${exhausted}; simulations/s median ${Math.round(nps[nps.length >> 1])} min ${Math.round(nps[0])} max ${Math.round(nps[nps.length - 1])}`);
const log = path.join(dir, "solver.log");
if (fs.existsSync(log)) {
  const t = fs.readFileSync(log, "utf8").split(/\r?\n/);
  const own = t.filter(l => l.includes("DeepSpire"));
  const errs = own.filter(l => l.startsWith("[ERROR]"));
  console.log(`solver log: ${t.length} lines, DeepSpire errors ${errs.length}`);
  for (const e of errs.slice(0, 8)) console.log("   " + e.slice(0, 300));
  const stats = own.filter(l => l.includes("tree dropped") || l.includes("exhausted at") || l.includes("paused"));
  for (const s of stats.slice(-6)) console.log("   " + s.slice(0, 520));
}
