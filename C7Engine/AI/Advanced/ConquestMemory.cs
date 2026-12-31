using System;
using System.Collections.Generic;
using System.Linq;
using C7GameData;
using C7GameData.Save;

namespace C7Engine.AI.Advanced {
	// What the war planner remembers, saved with the game (see AiSaveState).
	// Without it a game reloaded forgot every war it meant to win: the soldiers
	// on the march turned back, and those at sea never came ashore again. Not
	// saved is what is worked out anew each turn.
	internal static partial class Conquest {
		internal static SaveConquest Save(Player player) {
			// (A person has no plans, though the play log may have asked the
			// planner what it would do in their place.)
			if (player.isHuman || !states.TryGetValue(player, out State s)) {
				return null;
			}
			List<ID> Ids(IEnumerable<MapUnit> units) => units.Where(u => PlayerAI.IsStillOurs(u, player)).Select(u => u.id).ToList();
			static bool Stands(City c) => c?.location?.cityAtTile == c && c != null;
			static TileLocation? At(Tile t) => t != null ? new TileLocation(t) : null;
			static Dictionary<string, float> ById(Dictionary<Player, float> of) => of.ToDictionary(x => x.Key.id.ToString(), x => x.Value);
			return new SaveConquest {
				wars = s.wars.Select(w => new SaveConquestWar {
					enemy = w.enemy.id,
					chosen = w.chosen,
					atWar = w.atWar,
					lastGain = w.lastGain,
					since = w.since,
					gains = w.gains.Select(g => new[] { g.turn, g.size }).ToList(),
					losses = w.losses.Select(g => new[] { g.turn, g.size }).ToList(),
				}).ToList(),
				// (A stack on its way home has no target.)
				stacks = s.stacks.Select(k => new SaveConquestStack {
					target = Stands(k.target) ? k.target.id : null,
					enemy = k.enemy?.id,
					at = At(k.at),
					phase = (Stands(k.target) ? k.phase : Phase.Withdraw).ToString(),
					since = k.since,
					due = k.due,
					march = k.march,
					struck = k.struck,
					heldBy = At(k.heldBy),
					heldSince = k.heldSince,
					units = Ids(k.units),
				}).ToList(),
				convoys = s.convoys.Where(c => Stands(c.target)).Select(c => new SaveConvoy {
					ships = Ids(c.ships),
					units = Ids(c.units),
					target = c.target.id,
					enemy = c.enemy?.id,
					port = c.port?.id,
					water = At(c.water),
					landing = At(c.landing),
					sailing = c.sailing,
					returning = c.returning,
					since = c.since,
				}).ToList(),
				pool = Ids(s.pool),
				homing = Ids(s.homing),
				watch = Ids(s.watch),
				next = s.next?.id,
				idle = s.idle,
				idleLately = s.idleLately,
				lookedOverseas = s.lookedOverseas,
				barredUntil = s.barredUntil.ToDictionary(x => x.Key.id.ToString(), x => x.Value),
				noWayUntil = s.noWayUntil.Where(x => Stands(x.Key)).ToDictionary(x => x.Key.id.ToString(), x => x.Value),
				closed = s.closed.Where(x => Turn < x.Value).Select(x => new SaveClosedTile { at = new TileLocation(x.Key), until = x.Value }).ToList(),
				raised = s.raised.Where(x => PlayerAI.IsStillOurs(x.Key, player)).ToDictionary(x => x.Key.id.ToString(), x => x.Value),
				inPortSince = s.inPortSince.Where(x => PlayerAI.IsStillOurs(x.Key, player)).ToDictionary(x => x.Key.id.ToString(), x => x.Value),
				seen = s.seen.Where(x => Stands(x.Key)).Select(x => new SaveGarrison {
					city = x.Key.id,
					turn = x.Value.turn,
					strengths = x.Value.defenders.Select(d => d.strength).ToList(),
					hitPoints = x.Value.defenders.Select(d => d.hp).ToList(),
				}).ToList(),
				armies = s.armies.Select(a => new SaveArmies { turn = a.turn, strength = ById(a.strength) }).ToList(),
				rally = s.rally.Where(x => Stands(x.Value)).Select(x => new SaveRally { land = x.Key.land, wheels = x.Key.wheels, city = x.Value.id }).ToList(),
				shipyards = s.shipyards.Where(Stands).Select(c => c.id).ToList(),
			};
		}

		// Takes the plans up again. What concerns a civ or a city that is no
		// more is left out, and so are units that are gone. (A person has none,
		// even if they play on for an AI.)
		internal static void Restore(Player player, GameData gameData, SaveConquest saved) {
			states.Remove(player);
			if (saved == null || player.isHuman) {
				return;
			}
			State s = new();
			Dictionary<string, Player> civs = gameData.players.ToDictionary(p => p.id.ToString());
			Dictionary<string, City> cities = gameData.cities.ToDictionary(c => c.id.ToString());
			Dictionary<string, MapUnit> ours = player.units.ToDictionary(u => u.id.ToString());
			Player Civ(ID id) => id == null ? null : civs.GetValueOrDefault(id.ToString());
			City Town(ID id) => id == null ? null : cities.GetValueOrDefault(id.ToString());
			Tile At(TileLocation? l) => l is TileLocation at && gameData.map.tileAt(at.X, at.Y) is Tile t && Tile.IsTileValid(t) ? t : null;
			// Unit AIs aren't saved: they are soldiers of the campaign again.
			List<MapUnit> Members(List<ID> ids) {
				List<MapUnit> units = (ids ?? []).Select(id => ours.GetValueOrDefault(id.ToString())).Where(u => u != null).ToList();
				units.ForEach(u => u.currentAI = new WarCampaign.MemberAI());
				return units;
			}
			static void Take<K>(Dictionary<K, int> into, Dictionary<string, int> from, Dictionary<string, K> by) {
				foreach ((string id, int turn) in from ?? []) {
					if (by.TryGetValue(id, out K key)) {
						into[key] = turn;
					}
				}
			}
			foreach (SaveConquestWar w in saved.wars ?? []) {
				if (Civ(w.enemy) is Player enemy) {
					War war = new() { enemy = enemy, chosen = w.chosen, atWar = w.atWar, lastGain = w.lastGain, since = w.since };
					war.gains.AddRange((w.gains ?? []).Select(g => (g[0], g[1])));
					war.losses.AddRange((w.losses ?? []).Select(g => (g[0], g[1])));
					s.wars.Add(war);
				}
			}
			foreach (SaveConquestStack k in saved.stacks ?? []) {
				City target = Town(k.target);
				if (At(k.at) is Tile at && Enum.TryParse(k.phase, out Phase phase) && (target != null || phase == Phase.Withdraw)) {
					Stack stack = new() { target = target, enemy = Civ(k.enemy) ?? target?.owner, at = at, phase = phase, since = k.since, due = k.due, march = k.march, struck = k.struck, heldBy = At(k.heldBy), heldSince = k.heldSince };
					stack.units.AddRange(Members(k.units));
					s.stacks.Add(stack);
				}
			}
			foreach (SaveConvoy c in saved.convoys ?? []) {
				if (Town(c.target) is City target && Town(c.port) is City port && At(c.water) is Tile water) {
					Convoy convoy = new() { target = target, enemy = Civ(c.enemy), port = port, water = water, landing = At(c.landing), sailing = c.sailing, returning = c.returning, since = c.since };
					convoy.ships.AddRange(Members(c.ships));
					convoy.units.AddRange(Members(c.units));
					s.convoys.Add(convoy);
				}
			}
			s.pool.AddRange(Members(saved.pool));
			s.homing.AddRange(Members(saved.homing));
			s.watch.UnionWith((saved.watch ?? []).Select(id => ours.GetValueOrDefault(id.ToString())).Where(u => u != null));
			(s.next, s.idle, s.idleLately, s.lookedOverseas) = (Civ(saved.next), saved.idle, saved.idleLately, saved.lookedOverseas);
			Take(s.barredUntil, saved.barredUntil, civs);
			Take(s.noWayUntil, saved.noWayUntil, cities);
			foreach (SaveClosedTile c in saved.closed ?? []) {
				if (At(c.at) is Tile tile) {
					s.closed[tile] = c.until;
				}
			}
			Take(s.raised, saved.raised, ours);
			Take(s.inPortSince, saved.inPortSince, ours);
			foreach (SaveGarrison g in saved.seen ?? []) {
				if (Town(g.city) is City city) {
					s.seen[city] = (g.turn, g.strengths.Zip(g.hitPoints, (strength, hp) => new Defender(strength, hp)).ToList());
				}
			}
			foreach (SaveArmies a in saved.armies ?? []) {
				s.armies.Add((a.turn, (a.strength ?? []).Where(x => civs.ContainsKey(x.Key)).ToDictionary(x => civs[x.Key], x => x.Value)));
			}
			foreach (SaveRally r in saved.rally ?? []) {
				if (Town(r.city) is City city) {
					s.rally[(r.land, r.wheels)] = city;
				}
			}
			s.shipyards.UnionWith((saved.shipyards ?? []).Select(Town).Where(c => c != null));
			s.ours.UnionWith(player.cities);
			states.AddOrUpdate(player, s);
		}
	}
}
