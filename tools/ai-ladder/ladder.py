#!/usr/bin/env python3
"""Runs many AiLadder games side by side and reports how the Advanced AI did.

  ladder.py snapshot DIR
      Builds the runner and copies it, with the rules, to DIR, so that a long
      run isn't disturbed by later builds.

  ladder.py run NAME --build DIR --advanced Monarch --standard Regent --seeds 1-20 --out DIR
      Plays a game for each seed and prints a summary. Results already in
      DIR/NAME/results.jsonl aren't played again. With --saves DIR2 each game
      is saved as it ended, to DIR2/NAME/NAME-seed-N.json.

  ladder.py show DIR/NAME [DIR/NAME ...]
      Prints the summaries of runs again, side by side.

  ladder.py exam RUNG ... [--spares 1041-1100]
      Plays a rung of the owner's ladder (see RUNGS), as run does. With --spares
      a map that is too hard for the Advanced AI is replaced by the first of
      those of its kind (see too_hard), and the result without that is told too.

Games are headless: no window opens. Start it through
tools/advanced-ai-training/run-throttled.ps1 so that it only gets idle time.
"""
import argparse
import concurrent.futures
import json
import math
import os
import shutil
import statistics
import subprocess
import sys
import threading
import time
from pathlib import Path

HERE = Path(__file__).resolve().parent
ROOT = HERE.parent.parent

# The owner's ladder (2026-12-27): the Advanced AI's level, the Standard AIs'.
RUNGS = {
	1: ("Monarch", "Chieftain"),
	2: ("Monarch", "Regent"),
	3: ("Monarch", "Monarch"),
	4: ("Monarch", "Emperor"),
	5: ("Emperor", "Demigod"),
	6: ("Demigod", "Deity"),
}
PASS_RATE = 0.75
# "Some maps may just not be winnable as difficulty increases. Take liberty in
# rerolling random seeds if a seed is too hard for the advanced AI" (the owner,
# 2026-12-29). A map is too hard if it fails this many times, each time with
# other dice.
TRIES = 3

# No window, and only the time nothing else wants.
FLAGS = 0x08000000 | 0x40 if os.name == "nt" else 0


def parse_seeds(spec):
	seeds = []
	for part in spec.split(","):
		if "-" in part:
			a, b = part.split("-")
			seeds += range(int(a), int(b) + 1)
		else:
			seeds.append(int(part))
	return seeds


def snapshot(target):
	target = Path(target)
	subprocess.run(["dotnet", "build", str(HERE), "-c", "Release", "-v", "q", "--nologo"], check=True,
		stdout=subprocess.DEVNULL)
	if target.exists():
		shutil.rmtree(target)
	shutil.copytree(HERE / "bin" / "Release" / "net8.0", target)
	shutil.copytree(ROOT / "C7" / "Lua", target / "Lua")
	head = subprocess.run(["git", "-C", str(ROOT), "rev-parse", "--short", "HEAD"], capture_output=True, text=True).stdout.strip()
	(target / "SNAPSHOT.txt").write_text(f"{head} {time.strftime('%Y-%m-%d %H:%M:%S')}\n")
	print(f"snapshot of {head} in {target}")


def read(folder, file="results.jsonl"):
	path = Path(folder) / file
	if not path.exists():
		return []
	return [json.loads(line) for line in path.read_text(encoding="utf-8").splitlines() if line.strip()]


def run(args):
	play(args, parse_seeds(args.seeds))
	return show([Path(args.out) / args.name])


def play(args, seeds, dice=0):
	"""Plays the seeds that haven't been played yet; with other dice than the
	map's own the results go to replays.jsonl."""
	folder = Path(args.out) / args.name
	folder.mkdir(parents=True, exist_ok=True)
	exe = Path(args.build) / "AiLadder.exe"
	file_of_results = "replays.jsonl" if dice else "results.jsonl"
	done = {r["seed"] for r in read(folder, file_of_results) if "error" not in r and r.get("dice", 0) == dice}
	seeds = [s for s in seeds if s not in done]
	lock = threading.Lock()
	started = time.time()
	finished = [0]

	def play_one(seed):
		label = f"{seed}-{dice}" if dice else str(seed)
		part = folder / f"part-{label}.jsonl"
		part.unlink(missing_ok=True)
		command = [str(exe), "--advanced", args.advanced, "--standard", args.standard, "--seed", str(seed), "--out", str(part)]
		if dice:
			command += ["--dice", str(dice)]
		if not args.no_state:
			for kind in ("state", "events", "fights"):
				file = folder / f"{kind}-{label}.jsonl"
				file.unlink(missing_ok=True)
				command += [f"--{kind}", str(file)]
		for name in ("tuning", "share", "map", "world", "civs", "turns", "water", "field", "seat"):
			value = getattr(args, name)
			if value is not None:
				command += [f"--{name}", str(value)]
		if args.saves:
			command += ["--save", str(Path(args.saves) / args.name / f"{args.name}-seed-{seed}{f'-replay-{dice}' if dice else ''}.json")]
		try:
			process = subprocess.run(command, stdout=subprocess.DEVNULL, stderr=subprocess.PIPE, creationflags=FLAGS, timeout=args.timeout)
			error = process.stderr.decode(errors="replace")[-2000:]
		except subprocess.TimeoutExpired:
			error = f"took more than {args.timeout} s"
		text = part.read_text(encoding="utf-8") if part.exists() else json.dumps({"seed": seed, "dice": dice, "error": error or "no result"}) + "\n"
		with lock:
			with open(folder / file_of_results, "a", encoding="utf-8") as results:
				results.write(text)
			finished[0] += 1
			r = json.loads(text)
			if not args.quiet:
				what = "ERROR" if "error" in r else ("WON " if r["won"] else "lost") + f" turn {r['turn']} {r.get('victory')} by {r.get('winner')}"
				print(f"[{finished[0]}/{len(seeds)} {time.time() - started:.0f}s] seed {label} {r.get('map')} {r.get('civ')}: {what}", flush=True)
		part.unlink(missing_ok=True)
		return r

	with concurrent.futures.ThreadPoolExecutor(args.parallel) as pool:
		list(pool.map(play_one, seeds))


def too_hard(folder, seed):
	"""Whether the map failed in all its tries, the first one included. (A game
	that broke off says nothing about the map.)"""
	tries = {r.get("dice", 0): r for r in read(folder) + read(folder, "replays.jsonl") if r["seed"] == seed and "error" not in r}
	return len(tries) >= TRIES and not any(goal(r) for r in tries.values())


def exam(args):
	"""Plays a rung's exam; returns whether it is passed."""
	args.advanced, args.standard = RUNGS[args.rung]
	args.name = args.name or f"rung{args.rung}-{args.advanced.lower()}-vs-{args.standard.lower()}"
	folder = Path(args.out) / args.name
	first = parse_seeds(args.seeds)
	spares = [s for s in parse_seeds(args.spares) if s not in first] if args.spares else []
	kept, replaced = list(first), {}
	succeeded = lambda seed: any(r["seed"] == seed and goal(r) for r in read(folder))
	while True:
		play(args, kept)
		if not args.spares:
			break
		for dice in range(1, TRIES):
			play(args, [s for s in kept if not succeeded(s) and not any(r["seed"] == s and goal(r) for r in read(folder, "replays.jsonl"))], dice)
		again = False
		for i, seed in enumerate(kept):
			if too_hard(folder, seed) and (spare := next((n for n in spares if n % 2 == seed % 2), None)) is not None:
				spares.remove(spare)
				kept[i], replaced[seed], again = spare, spare, True
		(folder / "exam.json").write_text(json.dumps({"first": first, "kept": kept, "replaced": replaced}) + "\n", encoding="utf-8")
		if not again:
			break
	show([folder])
	# A game that broke off counts as played, and not as a success.
	needed = math.ceil(PASS_RATE * len(kept))
	count = lambda seeds: sum(1 for s in seeds if succeeded(s))
	won = {r["seed"] for r in read(folder) if r.get("won")}
	passed = count(kept) >= needed
	print(f"RUNG {args.rung} {'PASSED' if passed else 'FAILED'}: {count(kept)} successes in {len(kept)} games ({len(won & set(kept))} won), {needed} needed")
	if args.spares:
		print("   maps too hard, and what took their place: " + (", ".join(f"{a} -> {b}" for a, b in replaced.items()) or "none")
			+ f"; without that {count(first)} of {len(first)} ({len(won & set(first))} won)")
	return passed


def interval(wins, n):
	"""Wilson's 80% interval of a win rate, in percent."""
	if n == 0:
		return (0, 100)
	z = 1.2816
	p = wins / n
	middle = (p + z * z / (2 * n)) / (1 + z * z / n)
	half = z * math.sqrt(p * (1 - p) / n + z * z / (4 * n * n)) / (1 + z * z / n)
	return (100 * (middle - half), 100 * (middle + half))


def mean(values):
	values = [v for v in values if v is not None]
	return statistics.mean(values) if values else float("nan")


# The share of the home continent still to be ours at the end if a rival has
# landed there again since we cleared it.
HOME_KEPT = 90


def conquered_home(r):
	"""The turn by which it had conquered its whole home continent, on a map of
	continents: no rival had a city left there. -1 if it never had, or lost
	much of it again."""
	if r["map"] == "Pangaea":
		return -1
	if r.get("homeCleared", -1) >= 0:
		return r["homeCleared"]
	first = r.get("homeFirst", -1)
	return first if first >= 0 and r["end"]["homeLand"] >= HOME_KEPT else -1


def goal(r):
	"""Whether the game is a success: won, or on a map of continents the whole
	home continent conquered, whoever wins the game later (the owner's
	decision, 2026-12-28). A game that broke off is none."""
	return not r.get("error") and (r["won"] or conquered_home(r) >= 0)


def show(folders):
	"""Prints what became of each run's games; returns each run's wins, successes
	and games."""
	rows = []
	for folder in folders:
		results = {r["seed"]: r for r in read(folder)}
		games = [r for r in results.values() if "error" not in r]
		errors = [r for r in results.values() if "error" in r]
		wins = [r for r in games if r["won"]]
		low, high = interval(len(wins), len(games))
		print(f"== {Path(folder).name}: won {len(wins)} of {len(games)} ({100 * len(wins) / max(1, len(games)):.0f}%, 80% interval {low:.0f}-{high:.0f}%)"
			+ (f", {len(errors)} ERRORS" if errors else ""))
		for e in errors[:3]:
			print("   error, seed", e["seed"], e["error"].splitlines()[0][:300])
		if not games:
			continue
		for label, group in (("won", wins), ("lost", [r for r in games if not r["won"]])):
			kinds = {}
			for r in group:
				kinds.setdefault(r.get("victory") or "unfinished", []).append(r["turn"])
			if kinds:
				print(f"   {label}: " + ", ".join(f"{k} {len(t)} (turn {statistics.median(t):.0f})" for k, t in sorted(kinds.items(), key=lambda kv: -len(kv[1]))))
		maps = {}
		for r in games:
			maps.setdefault(r["map"], []).append(r["won"])
		print("   by map: " + ", ".join(f"{m} {sum(w)}/{len(w)}" for m, w in sorted(maps.items())))
		if "homeCleared" in games[0]:
			met = [r for r in games if goal(r)]
			low, high = interval(len(met), len(games))
			print(f"   successes (won, or on Continents the whole home continent conquered): {len(met)} of {len(games)} ({100 * len(met) / len(games):.0f}%, 80% interval {low:.0f}-{high:.0f}%)")
			for m in sorted(maps):
				there = [r for r in games if r["map"] == m]
				cleared = [conquered_home(r) if m != "Pangaea" else r["homeCleared"] for r in there]
				cleared = [t for t in cleared if t >= 0]
				print(f"      {m}: home continent cleared in {len(cleared)} of {len(there)}" + (f" (turn {statistics.median(cleared):.0f})" if cleared else "")
					+ f", {mean([r['end']['homeLand'] for r in there]):.0f}% of its land at the end")
		print(f"   {'turn':>5} {'games':>5} {'cities':>7} {'rivals':>7} {'best':>5} {'techs':>6} {'rivals':>7} {'best':>5} {'shields':>8} {'rivals':>7} {'land%':>6} {'pop%':>5} {'capt':>5} {'lost':>5} {'rank':>5}")
		for turn in ("50", "100", "150", "200", "250", "300", "400", "500"):
			at = [r["milestones"][turn] for r in games if turn in r["milestones"]]
			if at:
				print(f"   {turn:>5} {len(at):>5} " + " ".join(f"{mean([m[k] for m in at]):>{w}.1f}" for k, w in (
					("cities", 7), ("rivalCities", 7), ("rivalCitiesMax", 5), ("techs", 6), ("rivalTechs", 7), ("rivalTechsMax", 5),
					("shields", 8), ("rivalShields", 7), ("landPct", 6), ("popPct", 5), ("captured", 5), ("lost", 5), ("rank", 5))))
		firsts = [r["firstCapture"] for r in games if r["firstCapture"] >= 0]
		print(f"   first capture: turn {statistics.median(firsts):.0f} in {len(firsts)} games" if firsts else "   no captures", end="")
		print(f"; {mean([r['seconds'] for r in games]):.0f} s and {mean([r['memoryMB'] for r in games]):.0f} MB a game")
		rows.append((len(wins), sum(1 for r in games if goal(r)), len(games)))
	return rows


def main():
	parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
	commands = parser.add_subparsers(dest="command", required=True)
	s = commands.add_parser("snapshot")
	s.add_argument("target")
	s = commands.add_parser("show")
	s.add_argument("folders", nargs="+")
	for name in ("run", "exam"):
		s = commands.add_parser(name)
		if name == "run":
			s.add_argument("name")
			s.add_argument("--advanced", default="Monarch")
			s.add_argument("--standard", default="Monarch")
		else:
			s.add_argument("rung", type=int, choices=RUNGS)
			s.add_argument("--name")
			s.add_argument("--spares")
		s.add_argument("--build", required=True)
		s.add_argument("--out", required=True)
		s.add_argument("--seeds", default="1-20")
		s.add_argument("--parallel", type=int, default=10)
		s.add_argument("--timeout", type=int, default=5400)
		s.add_argument("--saves")
		s.add_argument("--no-state", action="store_true")
		s.add_argument("--quiet", action="store_true")
		for option in ("tuning", "share", "map", "world", "civs", "turns", "water", "field", "seat"):
			s.add_argument("--" + option)
	args = parser.parse_args()
	if args.command == "snapshot":
		snapshot(args.target)
	elif args.command == "show":
		show(args.folders)
	elif args.command == "run":
		run(args)
	else:
		sys.exit(0 if exam(args) else 1)


if __name__ == "__main__":
	main()
