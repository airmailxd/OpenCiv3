#!/usr/bin/env python3
"""timeline.py DIR SEED [--rivals]: the Advanced civ's game, every 10 turns or so, from a run's state log,
beside the average and the best of its rivals. Events (wars, cities won and lost) follow."""
import json
import sys
from pathlib import Path

folder, seed = Path(sys.argv[1]), sys.argv[2]
rows = {}
for line in (folder / f"state-{seed}.jsonl").read_text(encoding="utf-8").splitlines():
	r = json.loads(line)
	rows.setdefault(r["turn"], []).append(r)
print(f"{'turn':>4} {'city':>4} {'cit':>4} {'mil':>4} {'wrk':>3} {'set':>3} {'shp':>3} {'unit':>4} {'tech':>4} {'gold':>5} {'gpt':>5} {'beak':>5} {'shld':>5} {'dis':>3} {'land%':>5} {'pop%':>5} {'capt':>4} {'lost':>4} {'kill':>4} {'died':>4} {'gov':<11}"
	f"| {'rivals: city':>12} {'mil':>4} {'tech':>5} {'beak':>5} {'shld':>5} | best {'city':>4} {'tech':>4} {'mil':>4} | at war with")
for turn in sorted(rows):
	ours = next(r for r in rows[turn] if r["trial"])
	rivals = [r for r in rows[turn] if not r["trial"] and not r["defeated"]]
	n = max(1, len(rivals))
	a = lambda k: sum(r[k] for r in rivals) / n
	m = lambda k: max([r[k] for r in rivals] or [0])
	print(f"{turn:>4} {ours['cities']:>4} {ours['citizens']:>4} {ours['military']:>4} {ours['workers']:>3} {ours['settlers']:>3} {ours['ships']:>3} {ours['units']:>4} {ours['techs']:>4} {ours['gold']:>5} {ours['gpt']:>5} {ours['beakers']:>5} {ours['shields']:>5} {ours['unhappy']:>3} {ours['landPct']:>5} {ours['popPct']:>5} {ours['captured']:>4} {ours['lost']:>4} {ours['kills']:>4} {ours['unitsLost']:>4} {ours['government'] or '':<11}"
		f"| {len(rivals):>2} {a('cities'):>9.1f} {a('military'):>4.0f} {a('techs'):>5.1f} {a('beakers'):>5.0f} {a('shields'):>5.0f} | {m('cities'):>9} {m('techs'):>4} {m('military'):>4} | {', '.join(ours['atWarWith'])}")
events = folder / f"events-{seed}.jsonl"
if events.exists() and "--events" in sys.argv:
	for line in events.read_text(encoding="utf-8").splitlines():
		e = json.loads(line)
		print(f"  turn {e['turn']}: {e['kind']} {e['text']}")
