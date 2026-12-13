// Fellowship - walk the world together (with 1-2 hero sub-parties per player).
//
// A network mod: every OpenFF client with this mod on the same LAN becomes a traveller in
// the same world. No server - each client speaks UDP to the network's broadcast address a
// few times a second and listens for the others (fellowship.json beside the mod sets the
// port and your name; two clients on one machine work too via FELLOWSHIP_NAME).

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using OpenFF;
using OpenFF.Events;

namespace Fellowship
{
	public enum SessionRole { None, Host, Guest }

	/// <summary>Another traveller as last heard.</summary>
	public sealed class Traveller
	{
		public string Id;
		public string Name = "?";
		public string Map;
		public string Model = "j101";
		public Vector3 Position;
		public float Yaw;
		public int Hp, MaxHp, Level;
		public string Job = "";
		/// <summary>The heroes they journey as (Journey).</summary>
		public List<int> Heroes = new List<int>();
		/// <summary>Primary hero id, or -1.</summary>
		public int Hero => Heroes.Count > 0 ? Heroes[0] : -1;
		/// <summary>Per-hero level and job summary carried over S packets.</summary>
		public Dictionary<int, (int Level, string Job)> HeroStats = new Dictionary<int, (int, string)>();
		public SessionRole Role = SessionRole.None;
		public string CampaignId = "";
		public bool IsHost => Role == SessionRole.Host;
		/// <summary>0 on the field, 1 in battle, 2 in a menu.</summary>
		public int State;
		public DateTime LastHeard;
		public IPEndPoint From;
		/// <summary>The figure on our map, while they share it.</summary>
		public Npc Figure;
		/// <summary>The last line they said and when, for the bubble over the head.</summary>
		public string Said;
		public DateTime SaidAt;
		/// <summary>The place as their game names it (Ur, Altar Cave), from the wire; the map's id until it has come.</summary>
		public string Place;
		public bool Announced;
		public string Where => Place ?? Map ?? "title";
		public string Standing => State == 1 ? "in battle" : State == 2 ? "in a menu" : "walking";
	}

	public sealed class FellowshipService : GameService, ISaveable
	{
		public const string Version = "1";
		private const int DefaultPort = 47474;
		private static readonly string[] QuickLines = { "Hello!", "Follow me!", "Help!", "Well done!" };
		private static readonly string[] QuickKeys = { "F5", "F6", "F7", "F8" };

		public static FellowshipService Instance { get; private set; }

		private UdpClient _socket;
		private IPEndPoint _broadcast;
		private int _port = DefaultPort;
		private string _id = Guid.NewGuid().ToString("N").Substring(0, 8);
		private string _name;
		private readonly Dictionary<string, Traveller> _travellers = new Dictionary<string, Traveller>();
		private int _frames;
		private DateTime _lastAid = DateTime.MinValue;
		private bool _hudOn = true;
		private int _lastState = -1;

		public override bool WantsUpdate => true;

		private bool _onOverworld;
		private string _lastOverworldMap = "f01";
		public bool IsOnOverworld =>
			_onOverworld
			|| Journey.IsWorldMap(Game.Field.Map)
			|| (!Game.Battle.InBattle
				&& Journey != null
				&& !Journey.Choosing
				&& !Game.Title.IsShowing
				&& Game.Hero != null
				&& Game.Hero.Present
				&& !string.IsNullOrEmpty(Game.Field.Map)
				&& Game.Field.Map != Journey.ShrineMap
				&& Game.Field.Map.StartsWith("b"));

		public string EffectiveMap =>
			Game.Title.IsShowing
				? ""
				: (Journey != null && Journey.Choosing
					? Journey.ShrineMap
					: (IsOnOverworld ? _lastOverworldMap : (Game.Field.Map ?? "")));

		/// <summary>Everyone heard from lately, nearest map first.</summary>
		public IReadOnlyList<Traveller> Travellers => _travellers.Values.OrderBy(t => t.Map == EffectiveMap ? 0 : 1).ThenBy(t => t.Name).ToList();
		public Traveller FindLiveHost()
		{
			DateTime now = DateTime.UtcNow;
			return _travellers.Values
				.Where(t => t.IsHost && (now - t.LastHeard).TotalSeconds < 6.0)
				.OrderByDescending(t => t.LastHeard)
				.FirstOrDefault();
		}
		public string MyName => _name;
		public string Id => _id;
		public bool AidReady => (DateTime.UtcNow - _lastAid).TotalSeconds >= 30;
		/// <summary>The journey together: 1-2 heroes each (Journey.cs).</summary>
		public Journey Journey { get; private set; }
		/// <summary>Fighting together: a battle two travellers near each other compute as one (SharedFight.cs).</summary>
		public SharedFight Fight { get; private set; }
		/// <summary>Global shared world progress (WorldSync.cs).</summary>
		public WorldSync World { get; private set; }
		/// <summary>Shared Gil treasury (GilSync.cs).</summary>
		public GilSync Gil { get; private set; }
		/// <summary>Circular walking/combat-reach indicator (WalkIndicator.cs).</summary>
		public WalkIndicator Indicator { get; private set; }
		private readonly List<int> _claims = new List<int>();
		/// <summary>The heroes this client holds on the wire: the journey's, or the ones being claimed at the shrine.</summary>
		private IReadOnlyList<int> HeroesOnWire => Journey != null && !Journey.Choosing && Journey.MyHeroes.Count > 0 ? (IReadOnlyList<int>)Journey.MyHeroes : _claims;
		/// <summary>The shrine's claims (empty to let go): everyone hears at once.</summary>
		public void Claim(IEnumerable<int> heroes)
		{
			_claims.Clear();
			if (heroes != null)
			{
				foreach (int h in heroes)
				{
					if (h >= 0 && h < 4 && !_claims.Contains(h)) _claims.Add(h);
				}
			}
			SendState(_lastState < 0 ? 0 : _lastState);
		}
		/// <summary>The story reached another player's hero here: R|hero|map to everyone.</summary>
		public void SendStoryReached(int hero, string map) => Send("R|" + hero + "|" + (map ?? ""));

		/// <summary>Broadcasts a single hero's record immediately.</summary>
		public void SendRecord(int hero, string record)
		{
			if (hero < 0 || hero > 3 || string.IsNullOrEmpty(record)) return;
			Send("E|" + hero + "|" + record);
		}

		/// <summary>Broadcasts full records for every hero in the local sub-party and any unowned released heroes.</summary>
		public void SendRecordsNow()
		{
			if (Journey == null) return;
			foreach (KeyValuePair<int, string> rec in Journey.MyRecords())
			{
				Send("E|" + rec.Key + "|" + rec.Value);
			}
			foreach (KeyValuePair<int, string> rec in Journey.ReleasedRecords())
			{
				Send("E|" + rec.Key + "|" + rec.Value);
			}
		}

		public override void OnGameStart()
		{
			Instance = this;
			Journey = new Journey(this);
			Journey.OnGameStart();
			Fight = new SharedFight(this);
			Fight.OnGameStart();
			World = new WorldSync(this);
			World.OnGameStart();
			Gil = new GilSync(this);
			Indicator = new WalkIndicator(this);
			Indicator.OnGameStart();
			ReadSettings();
			try
			{
				_socket = new UdpClient();
				_socket.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
				_socket.ExclusiveAddressUse = false;
				_socket.EnableBroadcast = true;
				_socket.Client.Bind(new IPEndPoint(IPAddress.Any, _port));
				_broadcast = new IPEndPoint(IPAddress.Broadcast, _port);
				Game.Log("fellowship: " + _name + " (" + _id + ") on UDP " + _port + " - F5..F8 to speak, the Fellowship screen in the main menu");
			}
			catch (Exception ex)
			{
				Game.Warn("fellowship: no network - " + ex.Message);
				_socket = null;
			}
			Game.Events.Subscribe<BattleEnded>(e =>
			{
				DropAllFigures();
				if (Journey?.Role == SessionRole.Guest)
				{
					SendRecordsNow();
					Journey.SendGuestStashNow();
				}
				if (e.Result == BattleResult.Won) Send("W|" + Game.Party.Gil.ToString(CultureInfo.InvariantCulture));
				else if (e.Result == BattleResult.Lost) Send("L|");
			});
			Game.Events.Subscribe<PartChanged>(e =>
			{
				string to = (e.To ?? "").ToUpperInvariant();
				if (to.Contains("TITLE")) _onOverworld = false;
			});
			Game.Events.Subscribe<MapEntered>(e =>
			{
				UpdateOverworldFromScene(e.Scene);
				OnSafeMapEntered();
			});
			Game.Events.Subscribe<TitleShown>(e => { _onOverworld = false; _hasEntrySafePos = false; _hasLastSafePos = false; _safeMap = null; DropAllFigures(); Gil?.Reset(); });
			Game.Events.Subscribe<MapLeaving>(e => { _hasEntrySafePos = false; _hasLastSafePos = false; _safeMap = null; DropAllFigures(); });
		}

		private void UpdateOverworldFromScene(SceneInfo scene)
		{
			if (scene == null) return;
			string name = scene.Name ?? "";
			string type = (scene.Type ?? "").ToUpperInvariant();
			if (Journey.IsWorldMap(name))
			{
				_lastOverworldMap = name;
				_onOverworld = true;
			}
			else if (type == "FIELD" || type == "WORLD" || type == "OVERWORLD")
			{
				_onOverworld = true;
			}
			else if (type == "TOWN" || type == "DUNGEON" || type == "SHOP" || name == Journey.ShrineMap)
			{
				_onOverworld = false;
			}
			Game.Log("fellowship: scene " + name + " (type=" + type + ", overworld=" + _onOverworld + ", fieldMap=" + (Game.Field.Map ?? "") + ")");
		}

		public override void OnSceneLoaded(SceneInfo scene) => UpdateOverworldFromScene(scene);

		private void ReadSettings()
		{
			_name = Game.Party.Members.FirstOrDefault()?.Name ?? Environment.UserName;
			try
			{
				string path = Path.Combine(Mod.Directory, "fellowship.json");
				if (File.Exists(path))
				{
					using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(path));
					if (doc.RootElement.TryGetProperty("port", out JsonElement p) && p.TryGetInt32(out int port) && port > 0) _port = port;
					if (doc.RootElement.TryGetProperty("name", out JsonElement n) && n.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(n.GetString())) { _name = n.GetString().Trim(); _nameFixed = true; }
				}
			}
			catch (Exception ex) { Game.Warn("fellowship.json: " + ex.Message); }
			// FELLOWSHIP_NAME names this traveller for a run - two clients on one machine, two names.
			string env = Environment.GetEnvironmentVariable("FELLOWSHIP_NAME");
			if (!string.IsNullOrWhiteSpace(env)) { _name = env.Trim(); _nameFixed = true; }
		}

		private void DropAllFigures()
		{
			foreach (Traveller t in _travellers.Values) DropFigure(t);
		}

		public override void OnQuit()
		{
			if (Journey?.Role == SessionRole.Guest)
			{
				SendRecordsNow();
				Journey.SendGuestStashNow();
			}
			Send("Q|");
			Indicator?.OnQuit();
			DropAllFigures();
			try { _socket?.Close(); } catch (Exception) { }
			_socket = null;
		}

		public override object OnHandOver()
		{
			DropAllFigures();
			return new
			{
				OnOverworld = _onOverworld,
				LastOverworldMap = _lastOverworldMap,
				Journey = Journey?.HandOver(),
			};
		}

		public override void OnTakeOver(JsonElement data)
		{
			if (data.ValueKind != JsonValueKind.Object)
			{
				Journey?.TakeOver(data);
				return;
			}
			if (data.TryGetProperty("Journey", out JsonElement j))
			{
				_onOverworld = data.TryGetProperty("OnOverworld", out JsonElement ow) && ow.ValueKind == JsonValueKind.True;
				if (data.TryGetProperty("LastOverworldMap", out JsonElement lom) && lom.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(lom.GetString()))
					_lastOverworldMap = lom.GetString();
				Journey?.TakeOver(j);
			}
			else
			{
				Journey?.TakeOver(data);
			}
		}

		// ---- each frame ----

		public override void OnUpdate()
		{
			Journey.OnUpdate();
			Journey.Draw();
			Fight.Draw();
			Indicator?.OnUpdate();
			if (_socket == null) return;
			_frames++;
			Receive();
			Fight.OnUpdate();
			World.OnUpdate();
			Gil.OnUpdate();
			// Our state a few times a second, and at once when it changes (a battle begins).
			int state = Game.Battle.InBattle
				? 1
				: (Game.Menus.Showing || Game.Menus.Current != null || Game.Dialogue.IsOpen || Game.Field.Busy || Journey.Choosing)
					? 2
					: 0;
			bool returnedToField = _lastState == 2 && state == 0;
			if (_frames % 6 == 0 || state != _lastState) { SendState(state); _lastState = state; }
			Expire();
			Resend();
			if (_frames % 30 == 0
				&& Game.Hero != null
				&& Game.Hero.Present
				&& !Game.Battle.InBattle
				&& !Game.Title.IsShowing
				&& !Journey.Choosing
				&& !Game.Field.Busy
				&& !string.IsNullOrEmpty(Game.Field.Map)
				&& Game.Field.Map != Journey.ShrineMap)
			{
				Vector3 cur = Game.Hero.Position;
				if (IsGroundedSafe(cur, out Vector3 sp) && Math.Abs(sp.Y - cur.Y) <= 4f)
				{
					_safeMap = Game.Field.Map;
					_lastSafePos = sp;
					_hasLastSafePos = true;
					if (!_hasEntrySafePos) { _entrySafePos = sp; _hasEntrySafePos = true; }
				}
			}
			if (_frames % 180 == 120)
			{
				SendRecordsNow();
				if (Journey?.Role == SessionRole.Guest) Journey.SendGuestStashNow();
			}
			else if (returnedToField && Journey?.Role == SessionRole.Guest)
			{
				SendRecordsNow();
				Journey.SendGuestStashNow();
			}
			Keys();
			Travel();
			Figures();
			Hud();
		}

		private void SendState(int state)
		{
			PartyMember lead = Game.Party.Members.FirstOrDefault();
			if (lead != null && !_nameFixed && !string.IsNullOrWhiteSpace(lead.Name)) _name = lead.Name;
			Vector3 p = Game.Hero.Present ? Game.Hero.Position : default;
			IReadOnlyList<int> heroes = HeroesOnWire;
			string heroField = heroes.Count > 0 ? string.Join(",", heroes) : "-1";
			string statsField = Journey != null && Journey.MyHeroes.Count > 0
				? string.Join(";", Journey.MyHeroes.Select(h =>
				{
					PartyMember m = Game.Party.Member(h);
					string job = (m?.JobTitle ?? "").Replace('|', ' ').Replace(';', ' ').Replace(':', ' ');
					return h + ":" + (m?.Level ?? 0) + ":" + job;
				}))
				: "";
			string roleCode = Journey?.Role == SessionRole.Host ? "H" : Journey?.Role == SessionRole.Guest ? "G" : "N";
			string campaignId = Journey?.CampaignId ?? "";
			string mapOut = EffectiveMap;
			string placeOut = IsOnOverworld ? "World Map" : (Game.Field.Place ?? "").Replace('|', ' ');
			Send(string.Join("|", "S", _name, mapOut, F(p.X), F(p.Y), F(p.Z), F(Game.Hero.Present ? Game.Hero.Yaw : 0), Game.Hero.Present ? Game.Hero.Model ?? "j101" : "j101",
				lead?.Hp ?? 0, lead?.MaxHp ?? 0, lead?.Level ?? 0, lead?.JobTitle ?? "", state, heroField, placeOut, statsField, roleCode, campaignId));
		}

		private bool _nameFixed;
		private static string F(float v) => v.ToString("0.#", CultureInfo.InvariantCulture);
		private static float P(string s) => float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out float v) ? v : 0;
		private static int I(string s) => int.TryParse(s, out int v) ? v : 0;

		private static List<int> ParseHeroes(string s)
		{
			List<int> list = new List<int>();
			if (string.IsNullOrWhiteSpace(s)) return list;
			foreach (string part in s.Split(','))
			{
				if (int.TryParse(part.Trim(), out int h) && h >= 0 && h < 4 && !list.Contains(h)) list.Add(h);
			}
			return list;
		}

		private static Dictionary<int, (int Level, string Job)> ParseHeroStats(string s)
		{
			Dictionary<int, (int Level, string Job)> stats = new Dictionary<int, (int, string)>();
			if (string.IsNullOrWhiteSpace(s)) return stats;
			foreach (string entry in s.Split(';'))
			{
				string[] p = entry.Split(':');
				if (p.Length >= 2 && int.TryParse(p[0], out int h) && h >= 0 && h < 4)
				{
					int lvl = I(p[1]);
					string job = p.Length > 2 ? p[2] : "";
					stats[h] = (lvl, job);
				}
			}
			return stats;
		}

		public void Send(string body)
		{
			if (_socket == null) return;
			try
			{
				byte[] bytes = Encoding.UTF8.GetBytes("FF3F|" + Version + "|" + _id + "|" + body);
				_socket.Send(bytes, bytes.Length, _broadcast);
			}
			catch (Exception ex) { Game.Warn("fellowship: send - " + ex.Message); }
		}

		private void Receive()
		{
			try
			{
				while (_socket.Available > 0)
				{
					IPEndPoint from = new IPEndPoint(IPAddress.Any, 0);
					byte[] data = _socket.Receive(ref from);
					string text = Encoding.UTF8.GetString(data);
					string[] f = text.Split('|');
					if (f.Length < 4 || f[0] != "FF3F" || f[2] == _id) continue;
					Handle(f, from);
				}
			}
			catch (SocketException) { }
			catch (Exception ex) { Game.Warn("fellowship: receive - " + ex.Message); }
		}

		private void Handle(string[] f, IPEndPoint from)
		{
			string id = f[2], kind = f[3];
			if (!_travellers.TryGetValue(id, out Traveller t))
			{
				if (kind == "Q") return;
				t = new Traveller { Id = id, From = from };
				_travellers[id] = t;
			}
			t.LastHeard = DateTime.UtcNow;
			switch (kind)
			{
				case "S":
					if (f.Length < 16) return;
					bool arrived = !t.Announced;
					string wasMap = t.Map;
					t.Name = f[4]; t.Map = f[5] == "" ? null : f[5];
					t.Position = new Vector3(P(f[6]), P(f[7]), P(f[8])); t.Yaw = P(f[9]); t.Model = f[10];
					t.Hp = I(f[11]); t.MaxHp = I(f[12]); t.Level = I(f[13]); t.Job = f[14]; t.State = I(f[15]);
					t.Heroes = ParseHeroes(f.Length > 16 ? f[16] : "");
					t.Place = f.Length > 17 && f[17].Length > 0 ? f[17] : null;
					t.HeroStats = ParseHeroStats(f.Length > 18 ? f[18] : "");
					t.Role = f.Length > 19 ? (f[19] == "H" ? SessionRole.Host : f[19] == "G" ? SessionRole.Guest : SessionRole.None) : SessionRole.None;
					t.CampaignId = f.Length > 20 ? f[20] : "";
					Journey.Heard(t);
					if (arrived) { t.Announced = true; Game.Log("fellowship: " + t.Name + " is here (" + t.Where + ")"); Game.Screen.Notice(t.Name + " joined the fellowship"); World.OnPeerJoined(); SendRecordsNow(); }
					else if (wasMap != t.Map && t.Map != null && t.Map == EffectiveMap) Game.Screen.Notice(t.Name + " arrives");
					break;
				case "C":
					t.Said = f.Length > 4 ? f[4] : ""; t.SaidAt = DateTime.UtcNow;
					if (t.Map != EffectiveMap) Game.Screen.Notice(t.Name + ": " + t.Said);
					t.Figure?.PlayMotion(1001);
					break;
				case "A":   // aid for us
					if (f.Length > 4 && f[4] == _id)
					{
						foreach (PartyMember m in Game.Party.Members) if (m.Hp > 0) Game.Party.Heal(m.Id, Math.Max(1, m.MaxHp / 4));
						Game.Screen.Notice(t.Name + " sends aid! The party is healed.");
						Game.Log("fellowship: aid from " + t.Name);
					}
					break;
				case "G":   // items for us: G|us|item|count|number
					if (f.Length > 7 && f[4] == _id)
					{
						Send("K|" + id + "|" + f[7]);
						if (!_taken.Add(f[7])) break;
						int item = I(f[5]), count = Math.Max(1, I(f[6]));
						Game.Party.AddItem(item, count);
						Game.Screen.Notice(t.Name + " gives you " + Counted(Game.Items.Find(item)?.Name ?? ("item " + item), count) + "!");
						Game.Log("fellowship: " + t.Name + " gave " + item + " x" + count);
					}
					break;
				case "M":   // gil for us: M|us|amount|number
					if (f.Length > 6 && f[4] == _id)
					{
						Send("K|" + id + "|" + f[6]);
						if (!_taken.Add(f[6])) break;
						int amount = I(f[5]);
						Game.Party.Gil += amount;
						Game.Screen.Notice(t.Name + " gives you " + amount.ToString("N0", CultureInfo.InvariantCulture) + " gil!");
						Game.Log("fellowship: " + t.Name + " gave " + amount + " gil");
					}
					break;
				case "K":   // a gift of ours arrived
					if (f.Length > 5 && f[4] == _id) _gifts.Remove(f[5]);
					break;
				case "E":   // a hero's whole record: E|hero|<Game.Party.Export>
					if (f.Length > 5) Journey.RecordHeard(I(f[4]), string.Join("|", f.Skip(5)), t.Name);
					break;
				case "EL":  // a hero's metadata when no record is exported yet: EL|hero|level|job
					if (f.Length > 6) Journey.HeroMetaHeard(I(f[4]), I(f[5]), f[6]);
					break;
				case "JR":  // Guest -> Host join request: JR|hostId|token
					Journey.OnJoinRequest(t, f);
					break;
				case "JH":  // Host -> Guest join handshake: JH|guestId|token|campaignId|map|x|y|z|hasRecMask
					Journey.OnJoinHandshake(t, f);
					break;
				case "JC":  // Guest -> Host hero claim: JC|hostId|token|heroesCsv
					Journey.OnJoinClaim(t, f);
					break;
				case "JOK": // Host -> Guest claim approved: JOK|guestId|token|heroesCsv
					Journey.OnJoinApproved(t, f);
					break;
				case "JNO": // Host -> Guest claim denied: JNO|guestId|token|heroId|owner
					Journey.OnJoinDenied(t, f);
					break;
				case "ST":  // Guest -> Host stash sync: ST|leaderHero|gil|bag|keys
					Journey.OnStashHeard(t, f);
					break;
				case "SD":  // Host -> Guest stash delivery: SD|guestId|token|hasStash|gil|bag|keys
					Journey.OnStashDelivered(t, f);
					break;
				case "BR":  // a record for a battle to come: BR|battle|hero|<record>
					if (f.Length > 6) Fight.RecordFor(f[4], I(f[5]), string.Join("|", f.Skip(6)));
					break;
				case "B":   // a battle begins with us in it
					Fight.Join(t, f);
					break;
				case "BC":  // a hero's command in the shared battle
					Fight.Command(f);
					break;
				case "BA":  // peer accepted the shared battle
					Fight.Accepted(t, f);
					break;
				case "BD":  // peer declined the shared battle
					Fight.Declined(t, f);
					break;
				case "BF":  // peer finished/left the shared battle
					Fight.PeerFinished(t, f);
					break;
				case "F":   // a world flag changed
					World.OnFlagPacket(t, f);
					break;
				case "FS":  // world progress snapshot
					World.OnSnapshotPacket(t, f);
					break;
				case "GL":  // Host -> Guest shared Gil total
					Gil.OnGilTotal(t, f);
					break;
				case "GD":  // Guest -> Host shared Gil delta
					Gil.OnGilDelta(t, f);
					break;
				case "GA":  // Host -> Guest shared Gil delta ack
					Gil.OnGilAck(t, f);
					break;
				case "W":
					if (t.Map == Game.Field.Map) Game.Screen.Notice(t.Name + " won a battle!");
					break;
				case "L":
					Game.Screen.Notice(t.Name + " has fallen...");
					break;
				case "R":   // the story reached a hero over there: R|hero|map
					if (f.Length > 5)
					{
						int rh = I(f[4]);
						if (rh >= 0 && rh < Journey.HeroNames.Length && Journey.MyHeroes.Contains(rh))
							Game.Screen.Notice("The story has reached " + Journey.HeroNames[rh] + " where " + t.Name + " is (" + f[5] + ") - travel to them to take it up.");
					}
					break;
				case "Q":
					Game.Screen.Notice(t.Name + " left the fellowship");
					DropFigure(t);
					_travellers.Remove(id);
					Journey?.OnPeerDisconnected(t);
					break;
			}
		}

		private void Expire()
		{
			foreach (Traveller t in _travellers.Values.Where(t => (DateTime.UtcNow - t.LastHeard).TotalSeconds > 6).ToList())
			{
				Game.Screen.Notice(t.Name + " is gone");
				DropFigure(t);
				_travellers.Remove(t.Id);
				Journey?.OnPeerDisconnected(t);
			}
		}

		// ---- the save chunk: the journey's heroes ride with the save (ISaveable) ----

		public string ChunkId => "Fellowship/Journey";
		public int ChunkVersion => 1;
		public object Save() => Journey?.Save();
		public void Load(int version, JsonElement data) => Journey?.Load(version, data);

		// ---- the keys ----

		private void Keys()
		{
			for (int i = 0; i < QuickKeys.Length; i++)
			{
				if (Game.Input.KeyPressed(QuickKeys[i])) Say(QuickLines[i]);
			}
			if (Game.Input.KeyPressed("F9")) _hudOn = !_hudOn;
		}

		public void Say(string line)
		{
			Send("C|" + line.Replace('|', '/'));
			Game.Screen.Notice("You: " + line);
			Game.Hero.PlayMotion(1001);
		}

		/// <summary>Aid to a traveller in battle: their party heals a quarter. Once every thirty seconds.</summary>
		public bool SendAid(Traveller t)
		{
			if (t == null || !AidReady) return false;
			_lastAid = DateTime.UtcNow;
			Send("A|" + t.Id);
			Game.Screen.Notice("Aid sent to " + t.Name);
			return true;
		}

		// ---- gifts: items and gil, acknowledged ----

		private sealed class Gift { public string Body; public DateTime Sent; public int Tries; public int ItemId, Count, Gil; public string To; }
		private readonly Dictionary<string, Gift> _gifts = new Dictionary<string, Gift>();
		private readonly HashSet<string> _taken = new HashSet<string>();
		private int _giftSeq;

		/// <summary>Items from our bag into theirs.</summary>
		public bool Give(Traveller t, int itemId, int count)
		{
			Item item = Game.Items.Find(itemId);
			if (t == null || item == null || count <= 0 || !Game.Party.RemoveItem(itemId, count)) return false;
			string number = _id + "-" + (++_giftSeq);
			Post(number, new Gift { To = t.Id, ItemId = itemId, Count = count, Body = "G|" + t.Id + "|" + itemId + "|" + count + "|" + number });
			Game.Screen.Notice(Counted(item.Name, count) + " sent to " + t.Name);
			return true;
		}

		/// <summary>Gil from our purse into theirs.</summary>
		public bool GiveGil(Traveller t, int amount)
		{
			if (t == null || amount <= 0 || Game.Party.Gil < amount) return false;
			Game.Party.Gil -= amount;
			string number = _id + "-" + (++_giftSeq);
			Post(number, new Gift { To = t.Id, Gil = amount, Body = "M|" + t.Id + "|" + amount + "|" + number });
			Game.Screen.Notice(amount.ToString("N0", CultureInfo.InvariantCulture) + " gil sent to " + t.Name);
			return true;
		}

		private void Post(string number, Gift g)
		{
			g.Sent = DateTime.UtcNow; g.Tries = 1;
			_gifts[number] = g;
			Send(g.Body);
		}

		/// <summary>Gifts not yet acknowledged go out again; after five tries they come back.</summary>
		private void Resend()
		{
			if (_gifts.Count == 0) return;
			foreach (KeyValuePair<string, Gift> kv in _gifts.ToList())
			{
				Gift g = kv.Value;
				if ((DateTime.UtcNow - g.Sent).TotalSeconds < 1) continue;
				if (g.Tries < 5) { g.Tries++; g.Sent = DateTime.UtcNow; Send(g.Body); continue; }
				_gifts.Remove(kv.Key);
				if (g.Gil > 0) Game.Party.Gil += g.Gil; else Game.Party.AddItem(g.ItemId, g.Count);
				string to = _travellers.TryGetValue(g.To, out Traveller t) ? t.Name : "the traveller";
				Game.Screen.Notice("Could not reach " + to + " - the gift is back with you.");
			}
		}

		/// <summary>"Potion x3", "Phoenix Down" - the game's own way of counting.</summary>
		public static string Counted(string name, int count) => count == 1 ? name : name + " x" + count;

		/// <summary>Warp to a traveller's map and side - once the menus have closed and the field is back.</summary>
		public bool TravelTo(Traveller t)
		{
			if (t == null || t.Map == null) return false;
			if (t.Map != EffectiveMap && !Journey.IsWarpableMap(t.Map))
			{
				Game.Screen.Notice(t.Name + " is on the world map - meet them in a town or dungeon.");
				return false;
			}
			_travel = t;
			Game.Screen.Notice("Travelling to " + t.Name);
			return true;
		}

		private Traveller _travel;
		private string _safeMap;
		private Vector3 _entrySafePos;
		private bool _hasEntrySafePos;
		private Vector3 _lastSafePos;
		private bool _hasLastSafePos;
		private bool _unstuckPending;
		private DateTime _lastUnstuckAt = DateTime.MinValue;
		private bool _snapGroundAfterWarp;
		private static readonly Vector3 EmergencyTownPos = new Vector3(0f, 0f, 155f);

		private static bool IsGroundedSafe(Vector3 p, out Vector3 snapped)
		{
			snapped = p;
			float? gh = Game.Field.GroundHeight(new Vector3(p.X, p.Y + 12f, p.Z));
			if (!gh.HasValue) return false;
			snapped = new Vector3(p.X, gh.Value, p.Z);
			return Game.Field.Walkable(snapped);
		}

		private static bool TryFindNearbyWalkable(Vector3 origin, out Vector3 safe)
		{
			foreach (float lift in new[] { 24f, 120f })
			{
				float? gh = Game.Field.GroundHeight(new Vector3(origin.X, origin.Y + lift, origin.Z));
				if (gh.HasValue)
				{
					Vector3 candidate = new Vector3(origin.X, gh.Value, origin.Z);
					if (Game.Field.Walkable(candidate)) { safe = candidate; return true; }
				}
			}
			foreach (float r in new[] { 4f, 8f, 14f, 22f })
			{
				for (int step = 0; step < 8; step++)
				{
					double a = Math.PI * 2.0 * step / 8.0;
					Vector3 probe = new Vector3(origin.X + (float)Math.Cos(a) * r, origin.Y, origin.Z + (float)Math.Sin(a) * r);
					foreach (float lift in new[] { 24f, 120f })
					{
						float? gh = Game.Field.GroundHeight(new Vector3(probe.X, probe.Y + lift, probe.Z));
						if (gh.HasValue)
						{
							Vector3 candidate = new Vector3(probe.X, gh.Value, probe.Z);
							if (Game.Field.Walkable(candidate)) { safe = candidate; return true; }
						}
					}
				}
			}
			safe = origin;
			return false;
		}

		private void OnSafeMapEntered()
		{
			if (Game.Hero == null || !Game.Hero.Present || string.IsNullOrEmpty(Game.Field.Map) || Game.Field.Map == Journey.ShrineMap) return;
			if (_snapGroundAfterWarp)
			{
				_snapGroundAfterWarp = false;
				if (!Game.Field.Walkable(Game.Hero.Position) && TryFindNearbyWalkable(Game.Hero.Position, out Vector3 fixedPos))
				{
					Game.Hero.Teleport(fixedPos);
				}
			}
			_safeMap = Game.Field.Map;
			if (IsGroundedSafe(Game.Hero.Position, out Vector3 sp))
			{
				_entrySafePos = sp;
				_hasEntrySafePos = true;
				_lastSafePos = sp;
				_hasLastSafePos = true;
			}
		}

		public bool RequestUnstuck()
		{
			if (Game.Battle.InBattle || Game.Title.IsShowing || Journey.Choosing || Game.Hero == null || !Game.Hero.Present) return false;
			_unstuckPending = true;
			return true;
		}

		private void Travel()
		{
			if (_unstuckPending && !Game.Field.Busy && Game.Menus.Current == null && Game.Hero.Present)
			{
				_unstuckPending = false;
				bool forceEmergency = (DateTime.UtcNow - _lastUnstuckAt).TotalSeconds <= 6.0;
				_lastUnstuckAt = DateTime.UtcNow;

				Vector3 cur = Game.Hero.Position;
				Vector3 dest = default;
				bool foundLocal = false;

				if (!forceEmergency)
				{
					if (!Game.Field.Walkable(cur) && TryFindNearbyWalkable(cur, out Vector3 nearby) && Vector3.Distance(cur, nearby) > 1f)
					{
						dest = nearby;
						foundLocal = true;
					}
					else if (_hasEntrySafePos && _safeMap == Game.Field.Map && Game.Field.Walkable(_entrySafePos) && Vector3.Distance(cur, _entrySafePos) > 3f)
					{
						dest = _entrySafePos;
						foundLocal = true;
					}
					else if (_hasLastSafePos && _safeMap == Game.Field.Map && Game.Field.Walkable(_lastSafePos) && Vector3.Distance(cur, _lastSafePos) > 3f)
					{
						dest = _lastSafePos;
						foundLocal = true;
					}
					else
					{
						string myMap = EffectiveMap;
						foreach (Traveller peer in _travellers.Values)
						{
							if (peer.Map == myMap && IsGroundedSafe(peer.Position, out Vector3 matePos))
							{
								dest = matePos;
								foundLocal = true;
								break;
							}
						}
					}
				}

				if (foundLocal)
				{
					Game.Hero.Teleport(dest);
					Game.Screen.Notice("Moved to a safe spot here. Use Unstuck again to warp to Ur.");
				}
				else
				{
					Game.Field.Warp("t01_01", EmergencyTownPos);
					Game.Screen.Notice("Emergency warp to Ur (safe town).");
				}
				return;
			}

			if (_travel == null || Game.Field.Busy || Game.Menus.Current != null || !Game.Hero.Present) return;
			Traveller t = _travel;
			_travel = null;
			if (t.Map == null) return;
			if (t.Map == EffectiveMap)
			{
				Vector3 dest = IsGroundedSafe(t.Position, out Vector3 gp) ? gp : Game.Field.OnGround(t.Position);
				Game.Hero.Teleport(dest);
			}
			else if (Journey.IsWarpableMap(t.Map))
			{
				_snapGroundAfterWarp = true;
				Game.Field.Warp(t.Map, t.Position);
			}
			else Game.Screen.Notice(t.Name + " is on the world map - meet them in a town or dungeon.");
		}

		// ---- the figures on our map ----

		private void Figures()
		{
			string myMap = EffectiveMap;
			if (!Game.Hero.Present || Game.Battle.InBattle || Journey.Choosing || string.IsNullOrEmpty(myMap) || myMap == Journey.ShrineMap) return;
			foreach (Traveller t in _travellers.Values)
			{
				bool here = t.Map != null && t.Map == myMap;
				if (!here) { DropFigure(t); continue; }
				if (t.Figure == null || !t.Figure.Alive)
				{
					t.Figure = Game.Npcs.Spawn(t.Model ?? "j101", t.Position, t.Yaw);
					if (t.Figure == null) continue;
					t.Figure.Owner = Mod;
					t.Figure.Solid = false;
					t.Figure.InteractRadius = 0;
					Game.Log("fellowship: " + t.Name + " appears on " + myMap);
				}
				Vector3 d = new Vector3(t.Position.X - t.Figure.Position.X, t.Position.Y - t.Figure.Position.Y, t.Position.Z - t.Figure.Position.Z);
				float dist = (float)Math.Sqrt(d.X * d.X + d.Y * d.Y + d.Z * d.Z);
				if (dist > 60) t.Figure.Teleport(t.Position);
				else if (dist > 0.5f) t.Figure.MoveTo(t.Position, 6);
				else if (!t.Figure.Moving && Math.Abs(t.Figure.Yaw - t.Yaw) > 5) t.Figure.Face(t.Yaw);
				t.Figure.Balloon = t.State == 1;
			}
		}

		private void DropFigure(Traveller t)
		{
			if (t.Figure == null) return;
			try { if (t.Figure.Alive) t.Figure.Remove(); } catch (Exception) { }
			t.Figure = null;
		}

		// ---- the tags and the corner ----

		private void Hud()
		{
			if (Journey != null && Journey.Role == SessionRole.Guest && Journey.HostDisconnected && !Journey.Choosing && !Game.Battle.InBattle)
			{
				Game.Draw.Banner("Host disconnected - progress won't be saved");
			}
			if (!_hudOn || _travellers.Count == 0 || Game.Menus.Current != null || Game.Dialogue.IsOpen || Journey.Choosing || Game.Field.Busy || Game.Battle.InBattle) return;
			Color name = new Color(255, 240, 160), dim = new Color(200, 200, 210), red = new Color(255, 120, 110), bubble = new Color(255, 255, 255);
			foreach (Traveller t in _travellers.Values)
			{
				if (t.Figure != null && t.Figure.Alive && !Game.Battle.InBattle)
				{
					Vector2? at = Game.Camera.WorldToScreen(new Vector3(t.Position.X, t.Position.Y + 22, t.Position.Z));
					if (at.HasValue)
					{
						string tag = t.Name + (t.IsHost ? " [HOST]" : "") + (t.State == 1 ? "  [battle]" : t.State == 2 ? "  [menu]" : "");
						Game.Draw.Text(tag, at.Value.X - Game.Draw.MeasureText(tag) / 2, at.Value.Y - 14, t.State == 1 ? red : name, 12);
						if (t.Said != null && (DateTime.UtcNow - t.SaidAt).TotalSeconds < 4)
						{
							float w = Game.Draw.MeasureText(t.Said) + 12;
							Game.Draw.Rect(at.Value.X - w / 2, at.Value.Y - 40, w, 20, new Color(20, 30, 60, 220));
							Game.Draw.Text(t.Said, at.Value.X - w / 2 + 6, at.Value.Y - 37, bubble, 12);
						}
					}
				}
			}
			List<Traveller> away = Travellers.Where(t => !InSight(t)).ToList();
			if (away.Count == 0) return;
			const float x = 12, line = 15, pad = 7;
			float widest = away.Max(t => Game.Draw.MeasureText(Line(t), 11));
			Game.Draw.Rect(x - pad, 58 - pad, widest + pad * 2, line * away.Count + pad * 2 - 3, new Color(10, 16, 40, 150));
			float y = 58;
			foreach (Traveller t in away)
			{
				string label = t.Name + (t.IsHost ? " [HOST]" : "");
				Game.Draw.Text(label, x, y, t.State == 1 ? red : name, 11);
				Game.Draw.Text(Line(t).Substring(label.Length), x + Game.Draw.MeasureText(label, 11), y, dim, 11);
				y += line;
			}
		}

		private bool InSight(Traveller t)
		{
			if (t.Map == null || t.Map != EffectiveMap || !Game.Hero.Present) return false;
			Vector3 me = Game.Hero.Position;
			return Vector3.Distance(new Vector3(t.Position.X, 0, t.Position.Z), new Vector3(me.X, 0, me.Z)) < 70f;
		}

		private string Line(Traveller t)
		{
			string at = t.State == 1 ? ", in battle" : t.State == 2 ? ", in a menu" : "";
			return t.Name + (t.IsHost ? " [HOST]" : "") + "  -  " + t.Where + at;
		}
	}
}
