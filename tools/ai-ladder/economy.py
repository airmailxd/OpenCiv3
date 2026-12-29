#!/usr/bin/env python3
"""economy.py DIR [--seed N] [--turns 50,100,...]: what the Advanced civ earns and spends, averaged
over a run's games (or one game's), beside its rivals. It reads the state logs."""
import collections
import json
import statistics
import sys
from pathlib import Path

args = sys.argv[1:]
turns = [50, 80, 100, 120, 150, 180, 200, 225, 250, 300, 350, 400]
seed = None
if "--turns" in args:
	i = args.index("--turns")
	turns = [int(t) for t in args[i + 1].split(",")]
	del args[i:i + 2]
if "--seed" in args:
	i = args.index("--seed")
	seed = args[i + 1]
	del args[i:i + 2]
for folder in map(Path, args):
	files = [folder / f"state-{seed}.jsonl"] if seed else sorted(folder.glob("state-*.jsonl"))
	ours, theirs = collections.defaultdict(list), collections.defaultdict(list)
	for f in files:
		for line in f.read_text(encoding="utf-8").splitlines():
			r = json.loads(line)
			if not r["defeated"]:
				(ours if r["trial"] else theirs)[r["turn"]].append(r)
	print(f"== {folder.name}: {len(files)} games")
	print(f"{'turn':>4} {'n':>2} {'city':>5} {'citz':>5} {'shld':>5} {'beak':>5} {'gold':>5} {'gpt':>4} {'upk':>4} {'supp':>4} {'unit':>4} {'mil':>4} {'wrk':>4} {'tech':>5} {'sci':>3} {'lux':>3} {'tax':>3} "
		f"| rivals {'city':>4} {'citz':>5} {'shld':>5} {'beak':>5} {'gold':>5} {'upk':>4} {'supp':>4} {'mil':>4} {'wrk':>4} {'tech':>5} {'best':>4} | governments")
	for t in turns:
		if not ours[t]:
			continue
		m = lambda rows, k: statistics.mean([r[k] for r in rows]) if rows else 0
		o, v = ours[t], theirs[t]
		rate = lambda i: statistics.mean([int(r["rates"].split("/")[i]) for r in o])
		govs = collections.Counter(r["government"] for r in o).most_common()
		print(f"{t:>4} {len(o):>2} {m(o, 'cities'):>5.1f} {m(o, 'citizens'):>5.0f} {m(o, 'shields'):>5.0f} {m(o, 'beakers'):>5.0f} {m(o, 'gold'):>5.0f} {m(o, 'gpt'):>4.0f} {m(o, 'upkeep'):>4.0f} {m(o, 'support'):>4.0f} {m(o, 'units'):>4.0f} {m(o, 'military'):>4.0f} {m(o, 'workers'):>4.0f} {m(o, 'techs'):>5.1f} {rate(0):>3.0f} {rate(1):>3.0f} {rate(2):>3.0f} "
			f"| {'':>6} {m(v, 'cities'):>4.1f} {m(v, 'citizens'):>5.0f} {m(v, 'shields'):>5.0f} {m(v, 'beakers'):>5.0f} {m(v, 'gold'):>5.0f} {m(v, 'upkeep'):>4.0f} {m(v, 'support'):>4.0f} {m(v, 'military'):>4.0f} {m(v, 'workers'):>4.0f} {m(v, 'techs'):>5.1f} {max([r['techs'] for r in v] or [0]):>4} | {', '.join(f'{n} {g}' for g, n in govs)}")
	last = max(t for t in turns if ours[t])
	for t in [x for x in turns if ours[x]][-4:]:
		for key, label, top in (("buildings", "buildings a city", 12), ("types", "units", 12), ("builds", "building now", 10)):
			total = collections.Counter()
			for r in ours[t]:
				for name, n in (r.get(key) or {}).items():
					total[name.split(" (")[0]] += n
			per = sum(r["cities"] for r in ours[t]) if key == "buildings" else len(ours[t])
			print(f"  turn {t} {label}: " + ", ".join(f"{n} {c / max(1, per):.{2 if key == 'buildings' else 1}f}" for n, c in total.most_common(top)))
