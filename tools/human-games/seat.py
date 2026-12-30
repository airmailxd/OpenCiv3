"""seat.py: the Advanced AI in a person's seat.

Takes the Civ3 saves of someone's own games, plays each game again from its first turn with the Advanced AI where
the person sat (the same world, civs, starts and level: tools/ai-ladder --like), and sets what it had beside what
they had at the same turns.

  python tools/human-games/seat.py read WORK --saves DIR --biq CONQUESTS.BIQ
      reads every save below DIR with GotmReader into WORK/saves.jsonl (the saves are only read)
  python tools/human-games/seat.py play WORK [--dice 0] [--jobs 3] [--most 300] [--share person] [--tuning a=1,b=2] [--only=SEED,SEED]
      plays each game to the turn of its last save, into WORK/games; what is there already isn't played again
  python tools/human-games/seat.py compare WORK [--level Demigod] [--games DIR,DIR] [--without WORD,WORD]
      what both had, as tables: turn by turn, at each of the saves, and how often each was the biggest

Build both tools first:
  dotnet build tools/human-games/GotmReader -c Release
  dotnet build tools/ai-ladder -c Release

- A person has none of an AI's bonuses, so the AI plays by a person's rules here (--share person).
- Only games with one person, by the rules of the usual game, are played. A game is known by its map's seed and its
  civs, so several saves of one game count as one, and each of them as a point to compare at.
- A game that the AI has won stands still from then on. At the saves only games that still went on are compared; turn by
  turn the winner keeps what it had.
- --without leaves out the games with one of these words in the name of a save (one-city challenges and the like).
"""
import argparse
import collections
import json
import subprocess
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path

HERE = Path(__file__).resolve().parent
READER = HERE / 'GotmReader/bin/Release/net8.0/GotmReader.exe'
RUNNER = HERE.parent / 'ai-ladder/bin/Release/net8.0/AiLadder.exe'
IDLE = getattr(subprocess, 'IDLE_PRIORITY_CLASS', 0)
BUILDINGS = ('Temple', 'Library', 'Marketplace', 'Barracks', 'Granary', 'Aqueduct', 'Courthouse', 'Harbor', 'University', 'Walls')


def mean(x):
	return sum(x) / len(x) if x else float('nan')


def read(work, saves, biq):
	files = sorted(p for p in Path(saves).rglob('*') if p.suffix.lower() == '.sav')
	with open(work / 'saves.jsonl', 'w', encoding='utf-8', newline='\n') as out:
		for i in range(0, len(files), 40):
			some = files[i:i + 40]
			told = subprocess.run([READER, '--every', '5', '--civs', biq, *some], capture_output=True, text=True, encoding='utf-8', creationflags=IDLE)
			for path, line in zip(some, told.stdout.splitlines()):
				out.write(json.dumps(dict(json.loads(line), path=str(path))) + '\n')
	print(len(files), 'saves,', len(games(work)), 'games')


def person(save):
	return next(p for p in save['setup']['players'] if p['human'])


def games(work):
	"""{name: its saves, the earliest first}. The name is the map's seed, with a letter where several games were played on one map."""
	found = collections.defaultdict(list)
	for line in open(work / 'saves.jsonl', encoding='utf-8'):
		save = json.loads(line)
		if save.get('error') or not save.get('series'):
			continue
		s = save['setup']
		if sum(p['human'] for p in s['players']) != 1 or (s['rulesBytes'] or 0) > 20000 or s['scenario'] or s['accelerated'] or s['regicide'] or s['cityElimination'] or s['victoryLocations']:
			continue
		found[(s['seed'], s['width'], tuple(p['civ'] for p in s['players']))].append(save)
	named, seen = {}, collections.Counter()
	for key in sorted(found):
		seen[key[0]] += 1
		named[f'{key[0]}' + ('' if seen[key[0]] == 1 else chr(96 + seen[key[0]]))] = sorted(found[key], key=lambda r: r['turn'])
	return named


def play(work, dice, jobs, most, share, tuning, only):
	out = work / 'games'
	out.mkdir(exist_ok=True)

	def one(item):
		game, saves = item
		name = out / f'{game}-{dice}'
		if name.with_suffix('.out').exists():
			return
		subprocess.run([RUNNER, '--like', saves[-1]['path'], '--dice', str(dice), '--turns', str(min(most, saves[-1]['turn'])), '--every', '5', '--share', share, '--tuning', tuning,
			'--out', name.with_suffix('.out'), '--state', name.with_suffix('.state')], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, creationflags=IDLE)

	todo = [(game, saves) for game, saves in games(work).items() if not only or game in only]
	with ThreadPoolExecutor(jobs) as pool:
		list(pool.map(one, todo))
	print(len(todo), 'games')


class Game:
	"""One of the AI's games beside the person's: its states, ours and the rivals', by turn."""

	def __init__(self, name, saves, path):
		self.name, self.saves, self.last = name, saves, saves[-1]
		self.lead = str(person(self.last)['lead'])
		self.ours, self.rivals = [], collections.defaultdict(list)
		for line in open(path, encoding='utf-8'):
			row = json.loads(line)
			if row['trial']:
				self.ours.append(row)
			elif row['cities']:
				self.rivals[row['turn']].append(row)

	def at(self, turn):
		"""Our state at the turn, or the last one if the game was over by then."""
		known = [r for r in self.ours if r['turn'] <= turn]
		return known[-1] if known else None

	def goes_on(self, turn):
		return bool(self.ours) and self.ours[-1]['turn'] + 5 >= turn


def table(heads, rows):
	print('| ' + ' | '.join(heads) + ' |')
	print('|' + '---|' * len(heads))
	for r in rows:
		print('| ' + ' | '.join(str(x) for x in r) + ' |')
	print()


def pair(values, digits=0):
	return f'{mean([a for a, _ in values]):.{digits}f} / {mean([b for _, b in values]):.{digits}f}'


def by_turn(found):
	"""Cities, land and towns taken at the same turns, and how often each had the most cities in the world."""
	rows = []
	for turn in range(25, 301, 25):
		cities, land, taken, most, civ3, here = [], [], [], [], [], []
		for g in found:
			theirs = next((x for x in g.last['series'] if x['turn'] == turn), None)
			mine = g.at(turn)
			if not theirs or not mine:
				continue
			cities.append((theirs['cities'], mine['cities']))
			land.append((theirs['land'], mine['land']))
			taken.append((theirs['captured'] + theirs['otherGained'], mine['captured']))
			real = [v[0] for lead, v in theirs['each'].items() if lead != g.lead and v[0]]
			ours = [r['cities'] for r in g.rivals.get(mine['turn'], [])]
			most.append((100 * (theirs['cities'] >= max(real, default=0)), 100 * (mine['cities'] >= max(ours, default=0))))
			civ3.append(mean(real))
			here.append(mean(ours))
		if len(cities) >= 3:
			rows.append((turn, len(cities), pair(cities, 1), pair(land), pair(taken, 1), pair(most), f'{mean([x for x in civ3 if x == x]):.1f} / {mean([x for x in here if x == x]):.1f}'))
	print('Turn by turn, the person / the AI in the same seat:\n')
	table(['Turn', 'Games', 'Cities', 'Land tiles', 'Towns taken', 'Most cities in the world, % of the games', 'Cities of a rival: in Civ3 / in OpenCiv3'], rows)


def economy(save, state):
	"""What each made, had built and worked: {name: (the person, the AI)}."""
	h = next(c for c in save['civs'] if c['human'])
	e, r = h['economy'], state
	towns, ours = h['cities'], r['cities']
	worked, ours_worked = max(1, e['worked']), max(1, r['worked'])
	made, kept = e['shields'] + e['waste'], e['commerce'] - e['corrupted']
	tax, science, luxury = save['have']['rates']
	rates = [int(x) for x in r['rates'].split('/')]  # science, luxury, taxes
	row = {
		'Cities': (towns, ours), 'Citizens a city': (h['citizens'] / towns, r['citizens'] / ours), 'Techs': (h['techs'], r['techs']), 'Gold': (h['gold'], r['gold']),
		'Shields a turn': (e['shields'], r['shields']), 'Shields wasted, %': (100 * e['waste'] / max(1, made), 100 * r['waste'] / max(1, r['shields'] + r['waste'])),
		'Trade a turn': (kept, r['commerce'] - r['corrupted']), 'Science, %': (10 * science, 10 * rates[0]), 'Luxuries, %': (10 * luxury, 10 * rates[1]), 'Taxes, %': (10 * tax, 10 * rates[2]),
		'Worked tiles with a mine, %': (100 * e['workedMines'] / worked, 100 * r['workedMines'] / ours_worked),
		'Worked tiles with irrigation, %': (100 * e['workedIrrigated'] / worked, 100 * r['workedIrrigated'] / ours_worked),
		'Worked tiles with a road, %': (100 * e['workedRoads'] / worked, 100 * r['workedRoads'] / ours_worked),
		'Specialists, % of the citizens': (100 * (e['entertainers'] + e['scientists'] + e['taxmen']) / max(1, h['citizens']), 100 * r['specialists'] / max(1, r['citizens'])),
		'Workers a city': (h['kinds']['workers'] / towns, r['workers'] / ours), 'Soldiers a city': (h['kinds']['soldiers'] / towns, r['soldiers'] / ours),
	}
	for b in BUILDINGS:
		row[f'Cities with a {b}, %'] = (100 * e['buildings'].get(b, 0) / towns, 100 * r['buildings'].get(b, 0) / ours)
	return row


def at_saves(found):
	bands = [(0, 75), (75, 110), (110, 145), (145, 190), (190, 240), (240, 301)]
	points, ended = collections.defaultdict(list), collections.Counter()
	for g in found:
		for save in g.saves:
			band = next((b for b in bands if b[0] <= save['turn'] < b[1]), None)
			if not band or not save['have']['cities']:
				continue
			mine = g.at(save['turn'])
			if not g.goes_on(save['turn']):
				ended[band] += 1
			elif mine and mine['cities']:
				points[band].append(economy(save, mine))
	shown = [b for b in bands if len(points[b]) >= 3]
	print('At the saves, the person / the AI in the same seat:\n')
	heads = [f'Turns {lo} to {hi - 1}: {len(points[(lo, hi)])} saves' + (f' ({ended[(lo, hi)]} more after the AI\'s game was over)' if ended[(lo, hi)] else '') for lo, hi in shown]
	table([''] + heads, [[name] + [pair([p[name] for p in points[b]], 1 if ' a city' in name else 0) for b in shown] for name in (points[shown[0]][0] if shown else [])])


def compare(work, level, folders, without):
	mine = games(work)
	found = []
	for folder in folders or [work / 'games']:
		for path in sorted(Path(folder).glob('*.state')):
			name = path.stem.rsplit('-', 1)[0]
			if not path.with_suffix('.out').exists() or name not in mine:
				continue
			if any(w.lower() in s['file'].lower() for w in without for s in mine[name]) or level and mine[name][-1]['setup']['level'] != level:
				continue
			game = Game(name, mine[name], path)
			if not game.ours or game.ours[0]['civ'] != person(game.last)['civ']:
				print(path, 'is not a game of', person(game.last)['civ'], '- left out')
				continue
			found.append(game)
	ends = collections.Counter()
	for g in found:
		over = g.ours and g.ours[-1]['turn'] + 5 < min(300, g.last['turn'])
		ends['over before the last save' if over else 'still going on at the last save'] += 1
	print(f'{len(found)} games of the AI on {len({g.name for g in found})} maps:', ', '.join(f'{v} {k}' for k, v in ends.items()), '\n')
	by_turn(found)
	at_saves(found)


def main():
	words = lambda s: [x for x in s.split(',') if x]
	p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
	p.add_argument('what', choices=['read', 'play', 'compare'])
	p.add_argument('work', type=Path)
	p.add_argument('--saves', type=Path)
	p.add_argument('--biq', type=Path)
	p.add_argument('--dice', type=int, default=0)
	p.add_argument('--jobs', type=int, default=3)
	p.add_argument('--most', type=int, default=300)
	p.add_argument('--share', default='person')
	p.add_argument('--tuning', default='')
	p.add_argument('--only', type=words, default=[])
	p.add_argument('--level')
	p.add_argument('--games', type=words, default=[])
	p.add_argument('--without', type=words, default=[])
	a = p.parse_args()
	a.work.mkdir(parents=True, exist_ok=True)
	if a.what == 'read':
		if not a.saves or not a.biq:
			p.error('read needs --saves and --biq')
		read(a.work, a.saves, a.biq)
	elif a.what == 'play':
		play(a.work, a.dice, a.jobs, a.most, a.share, a.tuning, a.only)
	else:
		compare(a.work, a.level, a.games, a.without)


if __name__ == '__main__':
	main()
