using System.Collections.Generic;
using System.Linq;
using C7Engine.AI.UnitAI;
using C7GameData;
using Serilog;
using static C7GameData.PlayerRelationship;

namespace C7Engine.AI.Advanced {
	// The United Nations' votes: the civ they elect has won the game. So the
	// Advanced AI doesn't give a rival the vote that elects it. And on the turn of
	// a vote that a rival is about to win, it goes to war with that rival and pays
	// others to join it: "An AI will not vote for a civ with whom it is at war"
	// (Catt, https://forums.civfanatics.com/threads/diplomatic-victory.53460/).
	// The votes are counted once everyone has played the turn (see UnitedNations).
	//
	// UNVERIFIED: this is the AI's judgement, not what Civ3's AI does.
	internal static class Votes {
		private static readonly ILogger log = Log.ForContext(typeof(Votes));

		public const string Knob = "SwayVotes";

		private static bool On(Player us) => Broker.On(us) && AdvancedTuning.Get(us, Knob) >= .5;

		// Whether the voter keeps its vote to itself because it would be the one
		// that elects the civ it likes best. Where that one has votes enough
		// without it, or not enough with it, it votes as others do.
		internal static bool WontElect(GameData gameData, Player voter, Player choice, Player[] candidates) {
			if (choice == null || choice == voter || !On(voter)) {
				return false;
			}
			int voters = 0, votes = 0;
			foreach (Player p in UnitedNations.Voters(gameData)) {
				++voters;
				votes += p != voter && UnitedNations.Favourite(gameData, p, candidates) == choice ? 1 : 0;
			}
			return 2 * votes <= voters && 2 * (votes + 1) > voters;
		}

		// Before the gold goes elsewhere.
		public static void PlayTurn(Player us, GameData gameData) {
			if (!On(us) || us.cities.Count == 0 || gameData.unitedNations?.votingTurn != gameData.turn
					|| UnitedNations.HoldElection(gameData) is not { winner: Player rival } vote || rival == us) {
				return;
			}
			List<Player> voters = vote.ballots.Where(b => b.Value == rival && b.Key != rival && b.Key != us && !Empire.IsPerson(b.Key) && !AtWar(us, b.Key) && Attitudes.Level(gameData, b.Key, rival) != AttitudeLevel.Gracious).Select(b => b.Key).ToList();
			// With one vote more than half of them it wins.
			int most = vote.TotalVotes / 2, needed = vote.VotesFor(rival) - (vote.ballots.GetValueOrDefault(us) == rival ? 1 : 0) - most;
			if (needed > voters.Count || !AtWar(us, rival) && !WarCampaign.CanDeclareWarOn(us, rival)) {
				log.Information("{Player} can't keep {Rival} from being elected with {Votes} of {All} votes: {Voters}", us, rival, vote.VotesFor(rival), vote.TotalVotes,
					string.Join("; ", vote.ballots.Where(b => b.Value == rival && b.Key != rival).Select(b => $"{b.Key} is {Attitudes.Level(gameData, b.Key, rival)} toward it ({UnitedNations.Attitude(gameData, b.Key, rival)}), {(AtWar(us, b.Key) ? "at war with us" : $"{UnitedNations.Attitude(gameData, b.Key, us)} toward us")}")));
				return;
			}
			log.Information("{Player} tries to keep {Rival} from being elected with {Votes} of {All} votes", us, rival, vote.VotesFor(rival), vote.TotalVotes);
			Civ3War.Declare(us, rival);
			foreach (Player voter in voters.Where(p => Broker.CanHire(gameData, us, p, rival)).OrderBy(p => Broker.PriceOf(gameData, us, p, rival)).ThenBy(p => p.id.ToString()).ToList()) {
				if (UnitedNations.HoldElection(gameData)?.winner != rival) {
					break;
				}
				Broker.Hire(gameData, us, voter, rival);
			}
		}
	}
}
