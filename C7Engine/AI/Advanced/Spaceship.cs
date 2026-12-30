using System;
using System.Collections.Generic;
using System.Linq;
using C7GameData;
using Serilog;
using static C7GameData.PlayerRelationship;

namespace C7Engine.AI.Advanced {
	// The Advanced AI's ship to Alpha Centauri: how it wins when the land can't
	// all be taken. (It never built a part of one. On the fifth and sixth rungs
	// of the ladder a rival's ship ended a quarter of the games; in two of five
	// of those we held our whole continent and made twice what the winner made,
	// and in most we had the resources and, some twenty turns before, all the
	// techs. All ten parts cost what our cities make in two to five turns;
	// measured with tools/ai-ladder.)
	//
	// UNVERIFIED: when it is begun and which city builds what is the AI's
	// judgement, not Civ3's rules (see SpaceRace for those).
	internal static class Spaceship {
		public const string Knob = "Spaceship";

		private static readonly ILogger log = Log.ForContext(typeof(Spaceship));

		public static bool On(Player player, GameData gameData) => player != null && player.IsAdvancedAi && BuildPlanner.On(player)
			&& AdvancedTuning.Get(player, Knob) >= .5 && SpaceRace.SpaceRaceAllowed(gameData);

		// The parts our ship still lacks, the dearest first.
		private static List<Building> Missing(Player player, GameData gameData) => SpaceRace.PartTypes(gameData)
			.Where(p => SpaceRace.PartsBuilt(player, p.spaceshipPart) < SpaceRace.PartsNeeded(gameData, p.spaceshipPart))
			.OrderByDescending(p => p.shieldCost).ToList();

		// What lets everyone build parts (the Apollo Program), if no one has
		// built it yet.
		private static Building Opener(GameData gameData) => SpaceRace.ApolloProgramBuilt(gameData) ? null : gameData.Buildings.Find(b => b.buildSpaceshipParts);

		// The techs we still have to learn for the ship; null if it isn't for us
		// or they are more than an era away.
		public static HashSet<Tech> Way(Player player, GameData gameData) {
			if (!On(player, gameData)) {
				return null;
			}
			HashSet<Tech> way = new();
			foreach (Building b in Missing(player, gameData).Append(Opener(gameData))) {
				if (b?.requiredTech == null) {
					continue;
				}
				if (ResearchPlanner.PathTo(player, gameData, b.requiredTech) is not HashSet<Tech> path) {
					return null;
				}
				way.UnionWith(path);
			}
			return way;
		}

		// Those of them we go straight for: all, once we are in the era of the
		// last. They bring the best soldiers of that era too.
		public static HashSet<Tech> Steps(Player player, GameData gameData) => Way(player, gameData) is HashSet<Tech> way && way.Count > 0
			&& way.All(t => Player.EraIndex(t.EraCivilopediaName) <= player.EraIndex()) ? way : null;

		// Whether parts of our ship are built or under way: all are lost with the
		// capital.
		public static bool IsBegun(Player player, GameData gameData) => On(player, gameData)
			&& (player.spaceshipParts.Exists(n => n > 0) || player.cities.Exists(c => c.itemBeingProduced is Building { IsSpaceshipPart: true }));

		// Whether we lack what one of the parts is made of.
		private static bool LacksGoods(Player player, GameData gameData, List<Building> parts) {
			if (player.cities.Find(c => c.IsCapital()) is not City capital) {
				return true;
			}
			Dictionary<Resource, int> have = capital.GetAvailableResources(gameData);
			return parts.Exists(p => p.requiredResources.Any(r => !have.ContainsKey(r)));
		}

		private static float TurnsToLearn(Player player, GameData gameData, HashSet<Tech> way) => way.Sum(t => gameData.TechCostFor(t, player)) / (float)Math.Max(1, player.BeakersPerTurn());

		// Whether we keep the tech to ourselves: with it a rival could build a
		// part of its own ship.
		public static bool Keeps(Player player, GameData gameData, Tech tech) => On(player, gameData)
			&& gameData.Buildings.Exists(b => (b.IsSpaceshipPart || b.buildSpaceshipParts) && b.requiredTech == tech);

		// The turns until the city would have built it.
		private static int TurnsFor(Player player, CityFacts c, Building b) {
			int left = player.ShieldCost(b) - c.city.shieldsStored, made = Math.Max(1, c.shields);
			return left <= 0 ? 1 : (left + made - 1) / made;
		}

		// Which cities build for the ship now, and what: what is under way stays
		// where it is, and each other part goes to the city that has it soonest,
		// the dearest first.
		public static List<(CityFacts city, IProducible item, int turns)> Assign(Empire empire, Dictionary<CityFacts, List<IProducible>> options) {
			List<(CityFacts city, IProducible item, int turns)> result = new();
			Player player = empire.player;
			GameData gameData = empire.gameData;
			if (!On(player, gameData)) {
				return result;
			}
			List<Building> parts = Missing(player, gameData);
			if (Opener(gameData) is Building opener) {
				parts = OpensNow(empire, options, opener, parts) ? [opener] : [];
			}
			HashSet<CityFacts> taken = new();
			foreach (CityFacts c in options.Keys.Where(c => c.city.itemBeingProduced is Building b && parts.Contains(b)).ToList()) {
				Building part = (Building)c.city.itemBeingProduced;
				parts.Remove(part);
				taken.Add(c);
				result.Add((c, part, TurnsFor(player, c, part)));
			}
			foreach (Building part in parts) {
				CityFacts best = options.Where(o => !taken.Contains(o.Key) && o.Value.Contains(part) && o.Key.city.CanChangeProduction(part)).Select(o => o.Key)
					.OrderBy(c => TurnsFor(player, c, part) * (c.EnemyNear ? 2 : 1)).ThenBy(c => c.city.id.ToString()).FirstOrDefault();
				if (best != null) {
					taken.Add(best);
					result.Add((best, part, TurnsFor(player, best, part)));
				}
			}
			if (result.Count > 0 && log.IsEnabled(Serilog.Events.LogEventLevel.Debug)) {
				(int built, int needed) = SpaceRace.Progress(gameData, player);
				log.Debug("{Player} builds its ship, {Built} of {Needed} parts done: {Parts}", player, built, needed,
					string.Join(", ", result.Select(r => $"{r.item.name} in {r.city.city.name} in {r.turns} turns")));
			}
			return result;
		}

		// The turns by which we begin it earlier than we must.
		private const int Leeway = 4;

		// Whether to build what opens the race now: from then on every civ may
		// build its ship, so not before it would hold ours up, nor if we lack
		// what a part is made of.
		private static bool OpensNow(Empire empire, Dictionary<CityFacts, List<IProducible>> options, Building opener, List<Building> parts) {
			Player player = empire.player;
			GameData gameData = empire.gameData;
			List<CityFacts> builders = options.Where(o => o.Value.Contains(opener)).Select(o => o.Key).ToList();
			if (builders.Count == 0 || Way(player, gameData) is not HashSet<Tech> way || LacksGoods(player, gameData, parts)) {
				return false;
			}
			// (What others know we can have on credit once it costs little enough.)
			float learn = TurnsToLearn(player, gameData, way);
			if (AdvancedTuning.Get(player, Broker.LastCreditKnob) > 0 && way.All(t => gameData.players.Exists(p => p != player && !p.defeated && p.knownTechs.Contains(t.id) && TryGetRelationship(player, p, out _) && !AtWar(player, p)))) {
				learn -= Broker.LastTurns;
			}
			int build = builders.Min(c => TurnsFor(player, c, opener)) + builders.Min(c => player.ShieldCost(parts[0]) / Math.Max(1, c.shields));
			return learn <= build + Leeway;
		}
	}
}
