using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using C7Engine.Pathing;
using C7GameData;
using Serilog;

namespace C7Engine.AI.Advanced {
	// Workers that join our towns for good (see MapUnit.JoinCity), as players
	// have them do: "Often players disband old warriors and join workers to
	// create Size 7 Cities in Republic" (the project owner, 2026-12-29).
	//
	// A citizen takes 20 food in a town of up to 6, 40 up to 12 and 60 beyond,
	// so citizens are cheapest in the small towns, and free in those that are
	// full; but they bring the most in the big ones, where corruption leaves
	// more of what they make. And a town that reaches size 7 keeps more units
	// for free under most governments: 3 instead of 1 in the Republic. (On turn
	// 200 our better towns had 7 citizens and room for 12, but grew by one only
	// every 28 turns, while seventeen corrupt ones grew citizens who bring next
	// to nothing; measured with tools/ai-ladder.)
	//
	// So the towns where a citizen brings least make workers, and those we have
	// more of than there is work for join the towns where one brings most. What
	// he brings is what the town makes over the coming turns with him, growing
	// as its food lets it, less what it would have made without him: a town that
	// grows fast has him soon anyway, and one that is full grows the citizen it
	// gave again from the food it keeps in store.
	//
	// UNVERIFIED: who joins what is the AI's judgement, not Civ3's rules.
	internal static class Joiners {
		private static readonly ILogger log = Log.ForContext(typeof(Joiners));

		public const string Knob = "Joiners";
		public const string KeepKnob = "KeepWorkers";
		public const string CaptivesKnob = "CaptiveWork";

		public static bool On(Player player) => WorkerPlanner.On(player) && CitizenPlanner.On(player) && AdvancedTuning.Get(player, Knob) > 0;

		// Room for one more citizen, and what one brings there over the horizon,
		// in shields.
		public readonly record struct Place(CityFacts city, float worth);

		// The most of them that are on the way to one town at a time.
		private const int MostAtOnce = 3;
		// What one must bring at least.
		private const float LeastWorth = 5;

		private sealed class State {
			// Who is on the way to which town.
			public readonly Dictionary<MapUnit, City> bound = new(ReferenceEqualityComparer.Instance);
		}

		private static readonly ConditionalWeakTable<Player, State> states = new();

		// The workers that go on working when there is work for so many.
		public static int Kept(Player player, int needed) => (int)Math.Ceiling(needed * AdvancedTuning.Get(player, KeepKnob) - .001);

		public static bool IsBound(MapUnit unit) => unit.owner != null && states.TryGetValue(unit.owner, out State s) && s.bound.ContainsKey(unit);

		public static int Bound(Player player) => states.TryGetValue(player, out State s) ? s.bound.Count : 0;

		// How many workers of our own would do what the captives and those we
		// bought leave undone: they work half as fast (see MapUnit's
		// SlaveWorkerFactor).
		public static float Shortfall(Player player) {
			float slower = 1 - (float)AdvancedTuning.Get(player, CaptivesKnob);
			return slower <= 0 ? 0 : slower * player.units.Count(u => u.unitType.isWorker && u.IsCaptive() && !IsBound(u));
		}

		////////////////////////////////////////////////////////////////////
		// What a citizen brings

		// The places in our towns on a landmass, best first, those left out that
		// someone is on the way to.
		public static List<Place> PlacesOn(Empire empire, int continent) {
			List<Place> places = new();
			states.TryGetValue(empire.player, out State s);
			foreach (CityFacts c in empire.cities) {
				if (c.city.location.continent != continent || c.city.IsInResistance || c.food < 0 || c.EnemyNear) {
					continue;
				}
				int coming = s?.bound.Values.Count(x => x == c.city) ?? 0;
				if (coming >= MostAtOnce || c.size + coming >= c.cap) {
					continue;
				}
				Course course = new(empire, c);
				float before = course.Made(coming);
				for (int more = coming + 1; more <= MostAtOnce && c.size + more <= c.cap; ++more) {
					float made = course.Made(more);
					if (made - before < LeastWorth) {
						break;
					}
					places.Add(new Place(c, made - before));
					before = made;
				}
			}
			return places.OrderByDescending(p => p.worth).ThenBy(p => p.city.city.id.ToString()).ToList();
		}

		// What the town loses with a citizen, over the same time.
		public static float LossOf(Empire empire, CityFacts c) {
			Course course = new(empire, c);
			return c.size <= 1 ? course.Made(0) : course.Made(0) - course.Made(-1);
		}

		// How a town gets on over the horizon.
		private sealed class Course {
			private readonly CityFacts c;
			private readonly Player player;
			private readonly float horizon;
			private readonly bool granary;
			// What a unit kept for free saves a turn.
			private readonly float pay;
			// What it makes a turn at each size, and its food to spare then.
			private readonly Dictionary<int, (float worth, int food)> turns = new();

			public Course(Empire empire, CityFacts c) {
				this.c = c;
				player = empire.player;
				horizon = (float)AdvancedTuning.Get(player, BuildPlanner.HorizonKnob);
				granary = c.city.HasGranary();
				(int total, int free, int _) = empire.Support;
				pay = player.government == null || player.government.allUnitsFree || total <= free ? 0 : player.government.unitCost * BuildPlanner.CommerceWorth(player);
			}

			// What it makes in all if it has so many more citizens from now on
			// than it has today, in shields: the units' pay it saves included, and
			// the citizens it grows by itself.
			public float Made(int more) {
				int size = c.size + more;
				float made = 0, stored = c.city.foodStored;
				for (float left = horizon; left > 0;) {
					if (!turns.TryGetValue(size, out (float worth, int food) turn)) {
						turns[size] = turn = c.Model.Turn(player.luxuryRate, player.scienceRate, size - c.size);
					}
					int box = c.city.FoodNeededToGrow(size);
					float missing = Math.Max(0, box - stored);
					float time = size >= c.cap || turn.food < 0 || turn.food == 0 && missing > 0 ? left
						: Math.Clamp(missing == 0 ? 1 : MathF.Ceiling(missing / turn.food), 1, left);
					made += time * (turn.worth + pay * Free(size));
					left -= time;
					stored = granary ? box / 2 : 0;
					++size;
				}
				return made;
			}

			// The units a town of this size keeps for free.
			private int Free(int size) {
				Government g = player.government;
				Rules rules = c.empire.gameData.rules;
				return size <= rules.MaximumLevel1CitySize ? g.freeUnitsPerTown : size <= rules.MaximumLevel2CitySize ? g.freeUnitsPerCity : g.freeUnitsPerMetropolis;
			}
		}

		////////////////////////////////////////////////////////////////////
		// The way there

		private const int MostTurnsAway = 10;

		// Before the workers go to work.
		public static async Task PlayTurn(Player player) {
			if (!On(player) || player.cities.Count == 0) {
				return;
			}
			State s = states.GetOrCreateValue(player);
			foreach ((MapUnit u, City city) in s.bound.ToList()) {
				if (!PlayerAI.IsStillOurs(u, player) || city.owner != player || city.IsInResistance || !city.CanBeJoined()) {
					s.bound.Remove(u);
				}
			}
			Choose(s, player);
			foreach ((MapUnit u, City city) in s.bound.ToList()) {
				await Walk(player, u, city.location);
				if (!PlayerAI.IsStillOurs(u, player)) {
					s.bound.Remove(u);
				} else if (u.location == city.location && u.CanJoinCity()) {
					log.Information("{Player}'s {Unit} joins {City} of {Size}", player, u, city, city.residents.Count);
					s.bound.Remove(u);
					u.JoinCity();
				}
			}
		}

		// Of the workers we have more of than there is work for, the nearest go
		// to the best places. Captives cost no pay, so ours go first.
		private static void Choose(State s, Player player) {
			float spare = BuildPlanner.SpareWorkers(player) - s.bound.Count;
			log.Debug("{Player} has {Workers} workers, {Captives} of them captives and {Bound} on the way to join a town, and {Spare:0} to spare", player,
				player.units.Count(u => u.unitType.isWorker), player.units.Count(u => u.unitType.isWorker && u.IsCaptive()), s.bound.Count, spare);
			if (spare < 1) {
				return;
			}
			float captive = (float)AdvancedTuning.Get(player, CaptivesKnob);
			Empire empire = Empire.Of(player);
			List<MapUnit> free = player.units.Where(u => u.unitType.isWorker && u.WorkerJob == null && !u.IsLoaded() && u.movementPoints.canMove && !s.bound.ContainsKey(u)
				&& u.unitType.actions.Contains(UnitAction.JoinCity)).ToList();
			foreach (IGrouping<int, MapUnit> land in free.GroupBy(u => u.location.continent).OrderBy(g => g.Key).ToList()) {
				List<MapUnit> here = land.ToList();
				foreach (Place place in PlacesOn(empire, land.Key)) {
					MapUnit best = null;
					float bestTurns = MostTurnsAway;
					foreach (MapUnit u in here) {
						float turns = WorkerPlanner.Travel(u, place.city.city.location) + (u.IsCaptive() ? MostTurnsAway / 2f : 0);
						if (turns < bestTurns) {
							(best, bestTurns) = (u, turns);
						}
					}
					if (best == null) {
						continue;
					}
					here.Remove(best);
					s.bound[best] = place.city.city;
					log.Debug("{Player}'s {Unit} sets out to join {City}, worth {Worth:0}", player, best, place.city.city, place.worth);
					spare -= best.IsCaptive() ? captive : 1;
					if (spare < 1) {
						return;
					}
				}
			}
		}

		// Goes as far as it can this turn, unless it would spend the night where
		// someone could catch it.
		private static async Task Walk(Player player, MapUnit u, Tile to) {
			if (u.location == to || !u.movementPoints.canMove) {
				return;
			}
			TilePath path = PathingAlgorithmChooser.GetAlgorithm(u).PathFrom(u.location, to, u);
			if (path == null || path == TilePath.NONE || WorkerPlanner.EndsUnsafe(player, u, path)) {
				return;
			}
			u.Wake();
			while (path.PathLength() > 0 && u.movementPoints.canMove && PlayerAI.IsStillOurs(u, player)) {
				Tile before = u.location, next = path.Next();
				if (!u.CanEnter(next) || !await u.Move(before.DirectionTo(next)) || u.location == before) {
					return;
				}
			}
		}
	}
}
