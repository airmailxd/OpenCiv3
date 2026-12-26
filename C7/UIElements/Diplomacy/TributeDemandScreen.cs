using System.Collections.Generic;
using System.Linq;
using C7Engine;
using C7GameData;
using Godot;

// An AI demands tribute from the human, or it may declare war.
public partial class TributeDemandScreen : TextureRect {
	private ID humanPlayerId;
	private ID opponentPlayerId;
	private TradeOffer tribute;

	Theme fontTheme = new();

	public TributeDemandScreen(ID humanPlayer, ID opponentPlayer, TradeOffer tribute) {
		this.humanPlayerId = humanPlayer;
		this.opponentPlayerId = opponentPlayer;
		this.tribute = tribute;
	}

	public override void _Ready() {
		fontTheme.DefaultFont = FixedSizeFonts.Get("res://Fonts/NotoSans-Regular.ttf", 14);
		this.Texture = TextureLoader.Load("diplomacy.offer");

		string adjective = "";
		string wanted = "";
		EngineStorage.ReadGameData((GameData gD) => {
			Player opponent = gD.GetPlayer(opponentPlayerId);
			GetParent<Diplomacy>().AddLeaderHeadAndLabel(this, gD, opponent, gD.GetPlayer(humanPlayerId), fontTheme);
			adjective = opponent.civilization.noun;
			wanted = Describe(gD, tribute);
		});

		string demand = $"Our armies are mighty, and yours are few.\nGive us {wanted} as tribute, or face the wrath of the {adjective}!";
		Label message = new();
		message.Theme = fontTheme;
		message.SetPosition(new Vector2(0, 400));
		AddChild(message);
		message.SetTextAndCenterLabel(demand);

		int offset = 500;
		int gap = 20;
		AddAnswer("Very well, we will pay.", offset, pay: true);
		AddAnswer("We will never pay you tribute!", offset + gap, pay: false);
	}

	private static string Describe(GameData gD, TradeOffer tribute) {
		List<string> pieces = [
			.. tribute.contacts.Select(id => $"an introduction to the {gD.GetPlayer(id)?.civilization.noun}"),
			.. gD.Resources.Where(r => tribute.resources.Contains(r.Key)).Select(r => $"your {r.Name}"),
			.. tribute.techs.Select(t => $"the secret of {t.Name}"),
		];
		if (tribute.territoryMap) {
			pieces.Add("your territory map");
		}
		if (tribute.worldMap) {
			pieces.Add("your world map");
		}
		if (tribute.gold > 0) {
			pieces.Add($"{tribute.gold} gold");
		}
		return pieces.Count < 2 ? string.Concat(pieces) : string.Join(", ", pieces.SkipLast(1)) + " and " + pieces[^1];
	}

	private void AddAnswer(string text, int y, bool pay) {
		Button answer = new();
		answer.Text = text;
		answer.SetPosition(new Vector2(512 - 205, y));
		answer.Theme = fontTheme;
		answer.Pressed += () => {
			// Answer for the human this was put to, who in a hotseat game
			// may not be the player the UI is following.
			new MsgRespondToTributeDemand(pay) { playerID = humanPlayerId }.send();
			GetParent<Diplomacy>().Hide();
		};
		AddChild(answer);
	}
}
