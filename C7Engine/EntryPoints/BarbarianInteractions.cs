using System;
using System.Collections.Generic;
using System.Linq;
using C7GameData;

namespace C7Engine;

public class BarbarianInteractions {
	// The gold a civ earns for dispersing a barbarian camp.
	// TODO: make this configurable
	public const int CampDispersalGold = 25;

	// The name of the barbarian tribe at the tile, for Civ3's news of huts
	// and camps ("We got $NUM0 gold from the $BARBARIAN0 tribe's village.",
	// Conquests' Text/script.txt, #GOODY_MONEY). Civ3's tribe names are the
	// barbarians' list in the BIQ, where other civs have city names: "in the
	// "Civilizations" tab of the editor, you can select "Barbarians" from
	// the dropdown"
	// (https://forums.civfanatics.com/threads/names-of-barb-tribed.30374/),
	// 76 of them in Conquests ("Chanca" to "Kushite", then "Barbarian"),
	// and "the names of tribes are chosen at random from the list"
	// (https://civilization.fandom.com/wiki/Barbarian_tribes_(Civ3)).
	// UNVERIFIED: how Civ3 picks one for a hut or camp. Here it is picked by
	// the tile, so that the same hut or camp always has the same tribe and
	// the game's random numbers are left alone. "Barbarian" if the rules
	// have no list.
	public static string TribeName(GameData gameData, Tile tile) {
		List<string> names = gameData?.civilizations.FirstOrDefault(c => c.isBarbarian)?.cityNames;
		if (names == null || names.Count == 0) {
			names = gameData?.players.FirstOrDefault(p => p.isBarbarians)?.civilization?.cityNames;
		}
		if (names == null || names.Count == 0) {
			return "Barbarian";
		}
		long x = tile?.XCoordinate ?? 0;
		long y = tile?.YCoordinate ?? 0;
		long hash = Math.Abs(x * 7919 + y * 104729);
		return names[(int)(hash % names.Count)];
	}

	// Removes the barbarian camp on the tile, if any, and pays the player who
	// dispersed it. Returns whether there was a camp to disperse.
	public static bool DisperseCamp(GameData gameData, Tile tile, Player player) {
		if (!tile.hasBarbarianCamp || player.IsIndependent) {
			return false;
		}
		gameData.map.barbarianCamps.Remove(tile);
		tile.hasBarbarianCamp = false;
		player.gold += CampDispersalGold;
		return true;
	}

	// Barbarian camps can't stand within a civ's borders, so any that have
	// come to be inside them, by borders growing with culture or a city
	// changing hands, are dispersed. As when a new city's borders take in a
	// camp, the owner of the borders is paid for each one. Call this after
	// updating tile owners. (Founding a city does its own dispersal, to name
	// the city in its message.)
	public static void DisperseCampsWithinBorders(GameData gameData) {
		Dictionary<Player, int> dispersedBy = new();
		foreach (Tile camp in gameData.map.barbarianCamps.ToList()) {
			Player owner = camp.owningCity?.owner;
			if (owner == null || !DisperseCamp(gameData, camp, owner)) {
				continue;
			}
			dispersedBy.TryGetValue(owner, out int count);
			dispersedBy[owner] = count + 1;
		}
		foreach ((Player owner, int count) in dispersedBy) {
			if (owner.IsToldNews) {
				string camps = count == 1 ? "a barbarian encampment" : $"{count} barbarian encampments";
				new MsgShowMilitaryAdvisorPopup(owner, $"Our borders have taken in {camps}, dispersing them and earning {count * CampDispersalGold} gold!", happy: true).send();
			}
		}
	}

	// Civ3's rules for camps and the barbarians that come out of them, read
	// from the Conquests 1.22 executable: 0x56c5a0 each turn, 0x56ba60 for a
	// new camp and 0x56bda0 for an uprising. By activity level (1 Roaming, 2
	// Restless, 3 Raging), with civs the number still in the game:
	//   - Nothing happens on Sedentary, nor until the map has two cities per
	//     civ.
	//   - A camp sends out a land unit with a chance of 1 in 8, while the
	//     barbarians have fewer than 2 * level * civs.
	//   - Once the map has more than four cities per civ that is their
	//     advanced unit, and a camp by the sea launches a ship with the same
	//     chance, while they have fewer than level * civs / 2.
	//   - Then, while there are fewer camps than civs, a new one appears (see
	//     TryToAddCamp).
	// This agrees with what players had found by testing (TimBentley,
	// https://forums.civfanatics.com/threads/barbarian-information.267101/),
	// but for the most barbarians on Restless and Raging, 3 and 4 per civ by
	// that account.
	private const int SpawnOdds = 8;
	private const int CitiesPerCivForCamps = 2;
	private const int CitiesPerCivForAdvancedBarbarians = 4;

	// Barbarian ships and a landmass's camps need this much sea and land.
	private const int SmallestSea = 21;
	private const int SmallestLandmass = 75;

	// How many barbarians a new camp has.
	internal const int NewCampUnits = 2;

	// The barbarians' part of the end of a turn.
	public static void DoTurn(GameData gameData) {
		if (!CampsAreActive(gameData)) {
			return;
		}
		SpawnBarbarians(gameData);
		if (gameData.map.barbarianCamps.Count < NumPlayers(gameData)) {
			TryToAddCamp(gameData);
		}
	}

	private static int Level(GameData gameData) => (int)gameData.barbarianInfo.barbarianActivity;

	// The civs still in the game, barbarians aside.
	public static int NumPlayers(GameData gameData) {
		return gameData.players.Count(p => !p.IsIndependent && !p.defeated && p.isIncludedInGame);
	}

	private static int Cities(GameData gameData) => gameData.players.Sum(p => p.cities.Count);

	public static bool CampsAreActive(GameData gameData) {
		return Level(gameData) > 0 && Cities(gameData) >= CitiesPerCivForCamps * NumPlayers(gameData);
	}

	// Whether barbarians field their advanced unit yet.
	public static bool AdvancedBarbariansAvailable(GameData gameData) {
		return Cities(gameData) > CitiesPerCivForAdvancedBarbarians * NumPlayers(gameData);
	}

	public static int MaxLandUnits(GameData gameData) => 2 * Level(gameData) * NumPlayers(gameData);

	public static int MaxShips(GameData gameData) => Level(gameData) * NumPlayers(gameData) / 2;

	// Sends barbarians out of the camps. Returns how many.
	public static int SpawnBarbarians(GameData gameData) {
		Player barbarians = gameData.players.Find(p => p.isBarbarians);
		if (barbarians == null || !CampsAreActive(gameData)) {
			return 0;
		}
		BarbarianInfo info = gameData.barbarianInfo;
		bool advanced = AdvancedBarbariansAvailable(gameData);
		UnitPrototype land = (advanced ? info.advancedBarbarian : null) ?? info.basicBarbarian;
		int spawned = 0;
		foreach (Tile camp in gameData.map.barbarianCamps.ToList()) {
			if (land != null && barbarians.units.Count(u => u.IsLandUnit()) < MaxLandUnits(gameData) && GameData.rng.Next(SpawnOdds) == 0) {
				gameData.SpawnUnit(barbarians, land, camp);
				++spawned;
			}
			if (advanced && info.barbarianSeaUnitProto != null && barbarians.units.Count(u => u.IsWaterUnit()) < MaxShips(gameData)
					&& GameData.rng.Next(SpawnOdds) == 0 && LaunchShip(gameData, barbarians, camp)) {
				++spawned;
			}
		}
		return spawned;
	}

	private static bool LaunchShip(GameData gameData, Player barbarians, Tile camp) {
		UnitPrototype ship = gameData.barbarianInfo.barbarianSeaUnitProto;
		Tile berth = ship == null ? null : camp.FindInRing(1, t => t.IsWater() && gameData.map.ContinentSize(t.continent) >= SmallestSea
			&& t.unitsOnTile.TrueForAll(u => u.owner == barbarians));
		if (berth == null) {
			return false;
		}
		gameData.SpawnUnit(barbarians, ship, berth);
		return true;
	}

	// Looks at one tile in sixteen, at random, for a site for a camp, and
	// places it on the first that will do. Returns its tile, or null. So a
	// camp that is dispersed soon stands somewhere else: "the survivors will
	// move to a new site in explored or unexplored territory and begin
	// raiding from there" (Conquests Civilopedia, GCON_Barbarians).
	public static Tile TryToAddCamp(GameData gameData) {
		List<Tile> tiles = gameData.map.tiles;
		for (int i = tiles.Count / 16; i > 0; --i) {
			Tile tile = tiles[GameData.rng.Next(tiles.Count)];
			if (IsCampSite(gameData, tile)) {
				AddCamp(gameData, tile);
				return tile;
			}
		}
		return null;
	}

	// Whether a new camp may stand on the tile (0x56ba60 and 0x602cb0): empty
	// land of a landmass with a city on it, away from every civ's borders and
	// other camps, farther on larger maps, with no civ's soldiers within two
	// tiles. That a civ can see the tile doesn't matter.
	// UNVERIFIED: that it can't be on mountains or volcanoes; the executable
	// tests a flag of the tile we haven't identified.
	public static bool IsCampSite(GameData gameData, Tile tile) {
		GameMap map = gameData.map;
		if (!tile.IsLand() || tile.hasBarbarianCamp || tile.hasGoodyHut || tile.HasCity() || tile.HasColony() || tile.unitsOnTile.Count > 0
				|| tile.YCoordinate == 0 || tile.YCoordinate == map.numTilesTall - 1
				|| tile.overlayTerrainType.Key is "volcano" or "mountains" || map.ContinentSize(tile.continent) < SmallestLandmass) {
			return false;
		}
		int size = (map.numTilesWide + map.numTilesTall) / 2;
		if (tile.GetTilesWithinTileSquare(Math.Min(4, size / 100) + 1).Any(t => t.OwningPlayer() != null)
				|| tile.GetTilesWithinTileSquare(Math.Min(4, size / 25) + 2).Any(t => t.hasBarbarianCamp)
				|| tile.GetTilesWithinTileSquare(2).Any(t => t.unitsOnTile.Any(u => !u.owner.isBarbarians && u.unitType.attack + u.unitType.defense > 0))) {
			return false;
		}
		return gameData.cities.Any(c => c.location.continent == tile.continent);
	}

	public static void AddCamp(GameData gameData, Tile tile) {
		tile.hasBarbarianCamp = true;
		gameData.map.barbarianCamps.Add(tile);
		Player barbarians = gameData.players.Find(p => p.isBarbarians);
		if (barbarians != null && gameData.barbarianInfo.basicBarbarian != null) {
			for (int i = 0; i < NewCampUnits; ++i) {
				gameData.SpawnUnit(barbarians, gameData.barbarianInfo.basicBarbarian, tile);
			}
		}
	}

	// The barbarians each camp gets in an uprising: 8, 16 or 24, as players
	// report ("each encampment will put out 24 horsemen on 'raging.'",
	// https://codehappy.net/apolyton/threads/57058-1.htm).
	public static int UprisingUnitsPerCamp(BarbarianActivity activity) => Math.Max(0, 8 * (int)activity);

	// Barbarian uprisings: when a civ enters an era that makes it one of
	// exactly two there (0x56a220), "at the time the 2nd civ advances to a new
	// age, per Soren" (Jaybe, in the thread above). Returns the number of
	// barbarians.
	public static int OnNewEra(GameData gameData, Player player) {
		if (gameData.turn <= 0 || player.IsIndependent) {
			return 0;
		}
		int there = gameData.players.Count(p => !p.IsIndependent && !p.defeated && p.isIncludedInGame && p.eraCivilopediaName == player.eraCivilopediaName);
		return there == 2 ? StartUprising(gameData) : 0;
	}

	// New camps appear, up to one per civ, and then every camp gets a band of
	// advanced barbarians (normally horsemen) and by the sea a ship. Each civ
	// with a city nearest one of the camps hears of it.
	public static int StartUprising(GameData gameData) {
		Player barbarians = gameData.players.Find(p => p.isBarbarians);
		BarbarianInfo info = gameData.barbarianInfo;
		int perCamp = UprisingUnitsPerCamp(info.barbarianActivity);
		UnitPrototype unitType = info.advancedBarbarian ?? info.basicBarbarian;
		if (barbarians == null || perCamp <= 0 || unitType == null) {
			return 0;
		}
		for (int i = NumPlayers(gameData) - gameData.map.barbarianCamps.Count; i > 0; --i) {
			TryToAddCamp(gameData);
		}

		int spawned = 0;
		Dictionary<Player, City> toldOf = new();
		foreach (Tile camp in gameData.map.barbarianCamps.ToList()) {
			for (int i = 0; i < perCamp; ++i) {
				gameData.SpawnUnit(barbarians, unitType, camp);
				++spawned;
			}
			if (LaunchShip(gameData, barbarians, camp)) {
				++spawned;
			}
			City nearest = gameData.cities.Where(c => !c.owner.IsIndependent).MinBy(c => c.location.DistanceTo(camp));
			if (nearest != null) {
				toldOf.TryAdd(nearest.owner, nearest);
			}
		}

		// Civ3's news: "We have heard reports of a massive barbarian uprising
		// near $CITY0!" (script.txt, SUMMARY_BARBARIAN_EXPLOSION_CITY).
		foreach ((Player player, City city) in toldOf) {
			if (player.IsToldNews) {
				new MsgShowMilitaryAdvisorPopup(player, $"We have heard reports of a massive barbarian uprising near {city.name}!", happy: false).send();
			}
		}
		return spawned;
	}
}
