using Godot;
using System;
using C7GameData;
using C7Engine;
using Serilog;
using ConvertCiv3Media;
using System.Collections.Generic;


// A container for all the diplomacy-related screens that aren't simple popups.
public partial class Diplomacy : CenterContainer {
	private ILogger log = LogManager.ForContext<Diplomacy>();

	[Export]
	public PopupOverlay popupOverlay;

	private TalkScreen talkScreen;
	private DealScreen dealScreen;
	private TerritoryDemandScreen territoryDemandScreen;
	private TributeDemandScreen tributeDemandScreen;

	// Popups the talk and deal screens put up. Their answers go to the
	// screen, so they are taken down along with it.
	private readonly List<Popup> screenPopups = new();

	public override void _Ready() {
		this.Hide();
		Hidden += () => {
			GetNodeOrNull<AudioManager>("/root/GlobalAudioManager")?.InGameMusic.StopDiplomacyMusic();
			ID ai = AiAsking;
			AiAsking = null;
			new MsgDiplomacyCompleted { ai = ai }.send();
		};
	}

	// The AI whose offer or demand the screen was opened for, until it's
	// closed, or null if the player opened it (see C7Engine.AI.HumanTalks).
	public ID AiAsking { get; set; }

	// Civ3 plays the other civ's theme while its diplomacy screen is up, by
	// the human player's era and whether the two are at war (FUN_0050f970).
	private void PlayMusic(ID humanPlayer, ID opponentPlayer) {
		AudioManager audio = GetNodeOrNull<AudioManager>("/root/GlobalAudioManager");
		if (audio == null) {
			return;
		}
		GameData gd = EngineStorage.gameData;
		Player human = gd.players.Find(x => x.id == humanPlayer);
		Player opponent = gd.players.Find(x => x.id == opponentPlayer);
		if (human == null || opponent == null) {
			return;
		}
		bool atWar = human.playerRelationships.TryGetValue(opponent.id, out PlayerRelationship relationship) && relationship.AtWar();
		audio.InGameMusic.PlayDiplomacyMusic(Math.Max(human.EraIndex(), 0), opponent.civilization?.cultureGroup?.index ?? 0, atWar);
	}

	/// <summary>
	/// Shows a popup for the talk or deal screen (or a part of it), which
	/// is taken down if the screen is replaced before it is answered.
	/// </summary>
	public void ShowScreenPopup(Popup popup) {
		// Forget popups that have closed and been freed.
		screenPopups.RemoveAll(p => !IsInstanceValid(p));
		screenPopups.Add(popup);
		popupOverlay.ShowPopup(popup, PopupOverlay.PopupCategory.Advisor);
	}

	private void RemoveOtherScreens() {
		foreach (Popup popup in screenPopups) {
			if (IsInstanceValid(popup)) {
				popupOverlay.Dismiss(popup);
			}
		}
		screenPopups.Clear();

		// Freeing is deferred, so a screen can safely replace itself from one
		// of its own button handlers.
		if (talkScreen != null) {
			RemoveChild(talkScreen);
			talkScreen.QueueFree();
			talkScreen = null;
		}
		if (dealScreen != null) {
			RemoveChild(dealScreen);
			dealScreen.QueueFree();
			dealScreen = null;
		}
		if (territoryDemandScreen != null) {
			RemoveChild(territoryDemandScreen);
			territoryDemandScreen.QueueFree();
			territoryDemandScreen = null;
		}
		if (tributeDemandScreen != null) {
			RemoveChild(tributeDemandScreen);
			tributeDemandScreen.QueueFree();
			tributeDemandScreen = null;
		}
	}

	public void ShowDealScreenForPlayer(ID humanPlayer, ID opponentPlayer) {
		ShowDealScreenForPlayer(humanPlayer, opponentPlayer, new TradeOffer(), new TradeOffer());
	}

	public void ShowDealScreenForPlayer(ID humanPlayer, ID opponentPlayer, TradeOffer humanGives, TradeOffer humanWants, string greeting = null) {
		RemoveOtherScreens();

		dealScreen = new DealScreen(humanPlayer, opponentPlayer, humanGives, humanWants, greeting);
		AddChild(dealScreen);
		PlayMusic(humanPlayer, opponentPlayer);
		this.Show();
	}

	// Shows the answer to a deal, or returns false if the deal screen isn't up
	// for that opponent.
	public bool OnDealResult(MsgDealResult result) {
		if (!Visible || dealScreen == null || !dealScreen.IsFor(result.opponent.id)) {
			return false;
		}
		dealScreen.OnDealResult(result);
		return true;
	}

	public void OnDealReaction(MsgDealReaction answer) {
		dealScreen?.OnDealReaction(answer);
	}

	// An AI's answer to our asking what it wants for peace, or for a
	// counter-offer: its terms put on the table ("How about this?",
	// Conquests diplomacy.txt #AICOUNTERPEACE), or none ("Regrettably, we
	// don't see how a deal could be worked out...", #AINOCOUNTERPEACE), in
	// its words for its mood.
	public void OnPeaceTerms(ID human, ID opponent, TradeOffer humanGives, TradeOffer humanWants) {
		if (dealScreen == null || !dealScreen.IsFor(opponent)) {
			return;
		}
		GameData gd = EngineStorage.gameData;
		Player ai = gd?.GetPlayer(opponent);
		Player player = gd?.GetPlayer(human);
		int pick = System.Random.Shared.Next(1000);
		if (humanGives == null || humanWants == null) {
			dealScreen.ShowResponse(ai == null ? "Regrettably, we don't see how a deal could be worked out..."
				: DiplomacyLines.Say(gd, "AINOCOUNTERPEACE", ai, player, pick));
			return;
		}
		string line = ai == null ? "How about this?" : DiplomacyLines.Say(gd, "AICOUNTERPEACE", ai, player, pick);
		ShowDealScreenForPlayer(human, opponent, humanGives, humanWants, line);
	}

	// Shows the answer to a demand to withdraw, or returns false if the talk
	// screen isn't up for that opponent.
	public bool OnWithdrawalDemandResult(ID opponent, bool withdrew) {
		if (!Visible || talkScreen == null || !talkScreen.IsFor(opponent)) {
			return false;
		}
		talkScreen.OnWithdrawalDemandResult(opponent, withdrew);
		return true;
	}

	public void ShowTerritoryDemand(ID humanPlayer, ID opponentPlayer, int unitCount, bool ultimatum, string cityName) {
		RemoveOtherScreens();

		territoryDemandScreen = new TerritoryDemandScreen(humanPlayer, opponentPlayer, unitCount, ultimatum, cityName);
		AddChild(territoryDemandScreen);
		PlayMusic(humanPlayer, opponentPlayer);
		this.Show();
	}

	public void ShowTributeDemand(ID humanPlayer, ID opponentPlayer, TradeOffer tribute) {
		RemoveOtherScreens();

		tributeDemandScreen = new TributeDemandScreen(humanPlayer, opponentPlayer, tribute);
		AddChild(tributeDemandScreen);
		PlayMusic(humanPlayer, opponentPlayer);
		this.Show();
	}

	public void ShowTalkScreenForPlayer(ID humanPlayer, ID opponentPlayer) {
		RemoveOtherScreens();

		GameData gd = EngineStorage.gameData;

		Player opponent = gd.players.Find(x => x.id == opponentPlayer);
		Player human = gd.players.Find(x => x.id == humanPlayer);
		// The AI may refuse to talk, but another human player (in a hotseat
		// game) is right there to answer for themselves.
		if (!opponent.isHuman && !opponent.WillAcceptCommunicationFrom(human, gd.turn)) {
			popupOverlay.ShowPopup(
				new InformationalPopup(
					$"The {opponent.civilization.noun} refused to acknowledge our envoy!"),
				PopupOverlay.PopupCategory.Advisor);
			return;
		}

		talkScreen = new TalkScreen(humanPlayer, opponentPlayer);
		AddChild(talkScreen);
		PlayMusic(humanPlayer, opponentPlayer);
		this.Show();
	}

	// The AI's leader head, and its civ's name with its attitude toward the
	// human it is talking to, as in Civ3.
	public void AddLeaderHeadAndLabel(TextureRect node, GameData gameData, Player player, Player human, Theme fontTheme) {
		ColorRect headBackground = new();
		headBackground.Color = Colors.Black;
		headBackground.Size = new Vector2(200, 240);
		headBackground.SetPosition(new Vector2(512 - 100, 59));
		node.AddChild(headBackground);

		TextureRect leaderHead = new();
		leaderHead.Texture = LeaderHeadTextures.Get(player);
		leaderHead.Scale = new Vector2(1.7f, 1.7f);
		leaderHead.SetPosition(new Vector2(512 - (115 * 1.7f) / 2, 59 + 120 - (115 * 1.7f) / 2));
		node.AddChild(leaderHead);

		AttitudeLevel attitude = (human == null ? null : Attitudes.Level(gameData, player, human)) ?? AttitudeLevel.Cautious;
		string civNameText = $"{player.civilization.name} ({attitude})";
		Label civName = new();
		civName.SetPosition(new Vector2(0, 330));
		node.AddChild(civName);
		civName.Theme = fontTheme;
		civName.SetTextAndCenterLabel(civNameText);
	}
}
