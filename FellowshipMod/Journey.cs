// Journey together (v2.0 Host-Authoritative):
// Host owns and saves the campaign (1-4 heroes) plus per-hero records and Bag/Gil stashes.
// Guests join an active Host as stateless temporary controllers (1-2 heroes) without overwriting saves.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using OpenFF;
using OpenFF.Events;

namespace Fellowship
{
	/// <summary>A hero as last known: whose, standing, exported record, and stashed Bag/Gil on Host.</summary>
	public sealed class KnownHero
	{
		public int Level;
		public string Job = "";
		public string Owner = "";
		/// <summary>Game.Party.Export of them, or null while actively held locally.</summary>
		public string Record;
		public DateTime Seen;
		/// <summary>Serialized non-key inventory items ("id:count,...") when controlled/stashed off-host.</summary>
		public string Bag = "";
		/// <summary>Gil carried by this hero's sub-party when stashed off-host.</summary>
		public int Gil;
	}

	/// <summary>The choosing, Host/Guest session lifecycle, and per-hero stash persistence.</summary>
	public sealed class Journey
	{
		public const string GuestProfile = "fellowship-guest";
		public static string HostProfile => string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("FELLOWSHIP_NAME"))
			? "fellowship"
			: "fellowship-" + Environment.GetEnvironmentVariable("FELLOWSHIP_NAME").Trim().ToLowerInvariant();
		// Kept for backwards reference compatibility.
		public static string Profile => RoleForStaticProfile == SessionRole.Guest ? GuestProfile : HostProfile;
		private static SessionRole RoleForStaticProfile => FellowshipService.Instance?.Journey?.Role ?? SessionRole.None;

		public const string ShrineMap = "b16";
		public const string OpeningMap = "d01_05";
		public static bool IsWorldMap(string map) =>
			!string.IsNullOrEmpty(map) && map.Length >= 2 && map[0] == 'f' && char.IsDigit(map[1]);
		public static bool IsWarpableMap(string map) =>
			!string.IsNullOrEmpty(map) && map != ShrineMap && !map.StartsWith("b") && !IsWorldMap(map);

		public static readonly string[] HeroNames = { "Luneth", "Arc", "Refia", "Ingus" };
		public static string Model(int hero) => "j" + (hero + 1) + "01";

		private readonly FellowshipService _service;
		public SessionRole Role { get; private set; } = SessionRole.None;
		public string CampaignId { get; private set; } = "";
		public int CurrentMaxHeroes => Role == SessionRole.Host ? 4 : 2;
		public bool HostDisconnected => Role == SessionRole.Guest && _hostLost && !string.IsNullOrEmpty(_hostId);

		/// <summary>The heroes this player journeys as.</summary>
		public readonly List<int> MyHeroes = new List<int>();
		/// <summary>Primary hero (leader) id, or -1 when not in a journey.</summary>
		public int MyHero => MyHeroes.Count > 0 ? MyHeroes[0] : -1;
		/// <summary>Every hero as last known (Host save, wire records, stashes).</summary>
		public readonly KnownHero[] Known = { new KnownHero(), new KnownHero(), new KnownHero(), new KnownHero() };

		private string _savedMap;
		private Vector3 _savedPos;
		private bool _resume;
		private bool _loadedFromSave;
		private bool _openedFromField;
		private bool _autosaveOnField;

		private readonly List<int> _picked = new List<int>();
		private int _claiming = -1;
		private DateTime _claimedAt;

		// Guest join handshake & stash delivery state.
		private string _hostId;
		private string _hostName;
		private bool _hostLost;
		private string _hostMap;
		private Vector3 _hostPos;
		private string _joinToken = "";
		private bool _guestGotHandshake;
		private bool _guestGotWorldSync;
		private int _expectedRecordMask;
		private int _receivedRecordMask;
		private bool _guestSynced;
		private DateTime _lastJoinRequestSent = DateTime.MinValue;

		private bool _waitingApproval;
		private DateTime _approvalSentAt;
		private DateTime _lastApprovalResend;
		private bool _guestApproved;
		private bool _gotStashDelivery;
		private bool _hasDeliveredStash;
		private int _deliveredGil;
		private string _deliveredBag = "";
		private string _deliveredKeys = "";

		private sealed class ApprovalCache
		{
			public string JokPacket;
			public string SdPacket;
			public DateTime CreatedAt;
		}
		private readonly Dictionary<string, ApprovalCache> _recentApprovals = new Dictionary<string, ApprovalCache>();

		// The choosing scene.
		private bool _choosing;
		/// <summary>Whether the shrine's choosing is up.</summary>
		public bool Choosing => _choosing;
		private readonly Npc[] _figures = new Npc[4];
		private int _cursor;
		private int _leaveIn = -1;
		private bool _saveAfterOpening;
		private int _warpIn = -1;
		private bool _continuing;
		private bool _chosen;
		private int _toShrineIn = -1;
		private bool _hostNewMode;
		private bool _startingNewHost;

		private static readonly Vector3[] Places = { new Vector3(-27, 0, 16), new Vector3(-9, 0, 20), new Vector3(9, 0, 20), new Vector3(27, 0, 16) };
		private static readonly Vector3 CameraAt = new Vector3(0, 30, 108);
		private static readonly Vector3 CameraLook = new Vector3(0, 10, 10);
		private static readonly Vector3 Aside = new Vector3(0, 0, 130);
		private static readonly Vector3 SafeTownPos = new Vector3(0f, 0f, 155f);

		public Journey(FellowshipService service)
		{
			_service = service;
		}

		private string ExpectedProfile => Role == SessionRole.Guest ? GuestProfile : HostProfile;
		private static string F(float v) => v.ToString("0.##", CultureInfo.InvariantCulture);
		private static float P(string s) => float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out float v) ? v : 0f;
		private static int I(string s) => int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) ? v : 0;

		/// <summary>On the title: Host Game (Continue/New) and Join Game (OpenFF supports 2 mod title entries).</summary>
		public void OnGameStart()
		{
			Game.Title.AddEntry("Host Game", TryStartHost);
			Game.Title.AddEntry("Join Game", TryStartGuestJoin);

			RecoverHeroesFromPartyIfEmpty();

			// FELLOWSHIP_HERO=<0..3> or "0,1" with a --map start: skip the shrine for quick local tests.
			List<int> testHeroes = ParseHeroList(Environment.GetEnvironmentVariable("FELLOWSHIP_HERO"), 4);
			Game.Events.Subscribe<MapEntered>(e =>
			{
				if (testHeroes.Count > 0 && MyHeroes.Count == 0 && e.Scene?.Name != ShrineMap)
				{
					if (Role == SessionRole.None) Role = SessionRole.Host;
					if (string.IsNullOrEmpty(CampaignId)) CampaignId = Guid.NewGuid().ToString("N").Substring(0, 8);
					Game.Party.Restrict(null);
					Game.Party.Protagonist = testHeroes[0];
					Game.Party.Reset(testHeroes[0]);
					foreach (int h in testHeroes.Skip(1))
					{
						Game.Party.AddMember(h);
						PartyMember m = Game.Party.Member(h);
						if (m != null && m.Level < 1) Game.Party.SetLevel(h, 1);
					}
					Game.Party.HealAll();
					Game.Party.Arrange(testHeroes);
					Hold(testHeroes);
					_service.Claim(MyHeroes);
					_service.SendRecordsNow();
					Game.Log("fellowship: FELLOWSHIP_HERO - journeying as " + string.Join(", ", MyHeroes.Select(h => HeroNames[h])));
					return;
				}
				if (e.Scene?.Name == ShrineMap) { Begin(); return; }
				if (_resume)
				{
					_resume = false;
					if (Role == SessionRole.Guest) return;
					RecoverHeroesFromPartyIfEmpty();
					if (!IsWarpableMap(_savedMap))
					{
						if (IsWarpableMap(e.Scene?.Name))
						{
							_savedMap = e.Scene.Name;
							if (Game.Hero.Present) _savedPos = Game.Hero.Position;
						}
						else _savedMap = null;
					}
					bool conflict = MyHeroes.Any(h => Taken(h, out _));
					if (MyHeroes.Count > 0 && !conflict)
					{
						Hold(MyHeroes);
						_service.Claim(MyHeroes);
						_service.SendRecordsNow();
						Game.Log("fellowship: resumed Host journey as " + string.Join(", ", MyHeroes.Select(h => HeroNames[h])));
						return;
					}
					_toShrineIn = 8;
					Game.Screen.FadeOut(1);
				}
			});
			Game.Events.Subscribe<MapLeaving>(e => End());
			Game.Events.Subscribe<TitleShown>(e => Forget(true));
			Game.Events.Subscribe<PartyJoinRefused>(e =>
			{
				if (MyHeroes.Count == 0) return;
				Game.Screen.Notice("The story reaches " + HeroNames[e.HeroId] + " here - their player can join you.");
				_service.SendStoryReached(e.HeroId, Game.Field.Map);
			});
		}

		private void TryStartHost()
		{
			bool startNew = !Game.Title.HasSave(HostProfile) || _hostNewMode;
			Forget(true);
			Role = SessionRole.Host;
			if (startNew)
			{
				_startingNewHost = true;
				CampaignId = Guid.NewGuid().ToString("N").Substring(0, 8);
				Game.Title.NewGame(0, ShrineMap, Aside, HostProfile);
			}
			else
			{
				_startingNewHost = false;
				Game.Title.Continue(HostProfile);
			}
		}

		private void TryStartGuestJoin()
		{
			Traveller host = _service.FindLiveHost();
			Forget(true);
			Role = SessionRole.Guest;
			CampaignId = host?.CampaignId ?? "";
			PrepareGuestJoinState(host);
			Game.Title.NewGame(0, ShrineMap, Aside, GuestProfile);
		}

		private void PrepareGuestJoinState(Traveller host)
		{
			_hostId = host?.Id;
			_hostName = host?.Name ?? "Host";
			_hostLost = false;
			_hostMap = host != null && IsWarpableMap(host.Map) ? host.Map : null;
			_hostPos = host != null ? host.Position : SafeTownPos;
			_joinToken = Guid.NewGuid().ToString("N").Substring(0, 8);
			_guestGotHandshake = false;
			_guestGotWorldSync = false;
			_expectedRecordMask = 0;
			_receivedRecordMask = 0;
			_guestSynced = false;
			_lastJoinRequestSent = DateTime.MinValue;
			_waitingApproval = false;
			_guestApproved = false;
			_gotStashDelivery = false;
			_hasDeliveredStash = false;
			_deliveredGil = 0;
			_deliveredBag = "";
			_deliveredKeys = "";
			_service.World.ClearPendingInitialSnapshot();
		}

		private static List<int> ParseHeroList(string raw, int max)
		{
			List<int> list = new List<int>();
			if (string.IsNullOrWhiteSpace(raw)) return list;
			foreach (string part in raw.Split(','))
			{
				if (int.TryParse(part.Trim(), out int h) && h >= 0 && h < 4 && !list.Contains(h))
				{
					list.Add(h);
					if (list.Count >= max) break;
				}
			}
			return list;
		}

		/// <summary>What the wire says of a traveller's heroes.</summary>
		public void Heard(Traveller t)
		{
			if (Role == SessionRole.Guest && (t.Id == _hostId || t.IsHost))
			{
				_hostLost = false;
				if (string.IsNullOrEmpty(_hostId) && t.IsHost)
				{
					_hostId = t.Id;
					_hostName = t.Name;
				}
			}
			foreach (int h in t.Heroes)
			{
				if (h < 0 || h > 3) continue;
				KnownHero k = Known[h];
				k.Owner = t.Name;
				k.Seen = DateTime.UtcNow;
				if (t.HeroStats != null && t.HeroStats.TryGetValue(h, out (int Level, string Job) st) && st.Level > 0)
				{
					k.Level = st.Level;
					k.Job = st.Job ?? "";
				}
				else if (h == t.Hero && t.Level > 0)
				{
					k.Level = t.Level;
					k.Job = t.Job ?? "";
				}
			}
		}

		public void HeroMetaHeard(int hero, int level, string job)
		{
			if (hero < 0 || hero > 3 || MyHeroes.Contains(hero) || level <= 0) return;
			if (Known[hero].Level < level || string.IsNullOrEmpty(Known[hero].Job))
			{
				Known[hero].Level = level;
				Known[hero].Job = job ?? "";
			}
		}

		/// <summary>A traveller's hero's whole record came over.</summary>
		public void RecordHeard(int hero, string record, string from)
		{
			if (hero < 0 || hero > 3 || string.IsNullOrEmpty(record) || MyHeroes.Contains(hero)) return;
			Known[hero].Record = record;
			Known[hero].Owner = from;
			Known[hero].Seen = DateTime.UtcNow;
			_receivedRecordMask |= (1 << hero);
			CheckGuestSyncReady();
		}

		/// <summary>Our own heroes as we know them, for the chunk and the shrine.</summary>
		private void NoteMine()
		{
			foreach (int h in MyHeroes)
			{
				PartyMember m = Game.Party.Member(h);
				if (m == null) continue;
				KnownHero k = Known[h];
				k.Level = m.Level; k.Job = m.JobTitle ?? ""; k.Owner = _service.MyName; k.Seen = DateTime.UtcNow; k.Record = null;
			}
		}

		/// <summary>All local sub-party hero records to send on the wire.</summary>
		public IEnumerable<KeyValuePair<int, string>> MyRecords()
		{
			foreach (int h in MyHeroes)
			{
				string rec = Game.Party.Export(h);
				if (rec != null) yield return new KeyValuePair<int, string>(h, rec);
			}
		}

		/// <summary>Records of heroes held by Host save that are not currently taken by any traveller.</summary>
		public IEnumerable<KeyValuePair<int, string>> ReleasedRecords()
		{
			if (Role != SessionRole.Host) yield break;
			for (int h = 0; h < 4; h++)
			{
				if (MyHeroes.Contains(h) || Taken(h, out _)) continue;
				string rec = Known[h].Record;
				if (!string.IsNullOrEmpty(rec)) yield return new KeyValuePair<int, string>(h, rec);
			}
		}

		// ---- Guest stash sync & Host authority ----

		private static string SerializeBag(bool includeKeys, out string keysOut)
		{
			List<string> bag = new List<string>();
			List<string> keys = new List<string>();
			foreach (ItemStack s in Game.Party.Items)
			{
				if (s.Count <= 0) continue;
				Item item = Game.Items.Find(s.ItemId);
				if (item != null && item.Category == ItemCategory.Key)
				{
					if (includeKeys) keys.Add(s.ItemId + ":" + s.Count);
					continue;
				}
				bag.Add(s.ItemId + ":" + s.Count);
			}
			keysOut = string.Join(",", keys);
			return string.Join(",", bag);
		}

		private static List<(int ItemId, int Count)> ParseItemList(string raw)
		{
			List<(int, int)> items = new List<(int, int)>();
			if (string.IsNullOrWhiteSpace(raw)) return items;
			foreach (string entry in raw.Split(','))
			{
				string[] p = entry.Split(':');
				if (p.Length == 2 && int.TryParse(p[0], out int id) && int.TryParse(p[1], out int cnt) && id > 0 && cnt > 0)
				{
					items.Add((id, cnt));
				}
			}
			return items;
		}

		private static string MergeBagStrings(string a, string b)
		{
			Dictionary<int, int> totals = new Dictionary<int, int>();
			foreach ((int id, int cnt) in ParseItemList(a)) totals[id] = totals.TryGetValue(id, out int prev) ? prev + cnt : cnt;
			foreach ((int id, int cnt) in ParseItemList(b)) totals[id] = totals.TryGetValue(id, out int prev) ? prev + cnt : cnt;
			return string.Join(",", totals.Where(kv => kv.Value > 0).Select(kv => kv.Key + ":" + kv.Value));
		}

		private static string CollectHostKeyItems()
		{
			List<string> keys = new List<string>();
			foreach (ItemStack s in Game.Party.Items)
			{
				if (s.Count <= 0) continue;
				Item item = Game.Items.Find(s.ItemId);
				if (item != null && item.Category == ItemCategory.Key) keys.Add(s.ItemId + ":" + s.Count);
			}
			return string.Join(",", keys);
		}

		private static void ReplaceNonKeyBag(string bag)
		{
			foreach (ItemStack s in Game.Party.Items.ToList())
			{
				if (s.Count <= 0) continue;
				Item item = Game.Items.Find(s.ItemId);
				if (item != null && item.Category == ItemCategory.Key) continue;
				Game.Party.RemoveItem(s.ItemId, s.Count);
			}
			foreach ((int id, int cnt) in ParseItemList(bag)) Game.Party.AddItem(id, cnt);
		}

		private static void MergeItemsAndKeys(string bag, string keys, bool replaceNonKey)
		{
			if (replaceNonKey)
			{
				ReplaceNonKeyBag(bag);
			}
			else
			{
				foreach ((int id, int cnt) in ParseItemList(bag)) Game.Party.AddItem(id, cnt);
			}
			foreach ((int id, int cnt) in ParseItemList(keys))
			{
				int have = Game.Party.ItemCount(id);
				if (have < cnt) Game.Party.AddItem(id, cnt - have);
			}
		}

		public void SendGuestStashNow()
		{
			if (Role != SessionRole.Guest || MyHero < 0 || _choosing || Game.Title.IsShowing) return;
			if (Game.Field.Map == ShrineMap) return;
			string bag = SerializeBag(true, out string keys);
			_service.Send("ST|" + MyHero + "|0|" + bag + "|" + keys);
		}

		public void OnStashHeard(Traveller guest, string[] f)
		{
			// ST|leaderHero|gil(unused)|bag|keys
			if (Role != SessionRole.Host || f.Length < 8) return;
			int leader = I(f[4]);
			if (leader < 0 || leader > 3 || MyHeroes.Contains(leader)) return;
			if (guest.Heroes.Count > 0 && !guest.Heroes.Contains(leader)) return;

			Known[leader].Bag = f[6] ?? "";

			foreach ((int id, int cnt) in ParseItemList(f[7]))
			{
				int have = Game.Party.ItemCount(id);
				if (have < cnt) Game.Party.AddItem(id, cnt - have);
			}
		}

		public void OnJoinRequest(Traveller guest, string[] f)
		{
			// JR|hostId|token
			if (Role != SessionRole.Host || f.Length < 6 || f[4] != _service.Id) return;
			string token = f[5];
			NoteMine();
			NoteField();

			int hasRecMask = 0;
			for (int h = 0; h < 4; h++)
			{
				string rec = null;
				if (MyHeroes.Contains(h))
				{
					rec = Game.Party.Export(h);
				}
				else if (!string.IsNullOrEmpty(Known[h].Record))
				{
					rec = Known[h].Record;
				}
				if (!string.IsNullOrEmpty(rec))
				{
					hasRecMask |= (1 << h);
					_service.SendRecord(h, rec);
				}
				if (Known[h].Level > 0 && (!string.IsNullOrEmpty(rec) || Taken(h, out _)))
				{
					string job = (Known[h].Job ?? "").Replace('|', ' ');
					_service.Send("EL|" + h + "|" + Known[h].Level + "|" + job);
				}
			}

			_service.World.SendSnapshotNow();

			string liveField = !_service.IsOnOverworld && IsWarpableMap(Game.Field.Map) ? Game.Field.Map : null;
			string map = liveField ?? (IsWarpableMap(_fieldMap) ? _fieldMap : IsWarpableMap(_savedMap) ? _savedMap : "t01_01");
			Vector3 pos = liveField != null && Game.Hero.Present ? Game.Hero.Position
				: IsWarpableMap(_fieldMap) ? _fieldPos
				: IsWarpableMap(_savedMap) ? _savedPos
				: SafeTownPos;

			_service.Send("JH|" + guest.Id + "|" + token + "|" + CampaignId + "|" + map + "|" + F(pos.X) + "|" + F(pos.Y) + "|" + F(pos.Z) + "|" + hasRecMask);
		}

		public void OnJoinHandshake(Traveller host, string[] f)
		{
			// JH|guestId|token|campaignId|map|x|y|z|hasRecMask
			if (Role != SessionRole.Guest || f.Length < 12 || f[4] != _service.Id || f[5] != _joinToken) return;
			_hostId = host.Id;
			_hostName = host.Name;
			_hostLost = false;
			CampaignId = f[6] ?? "";
			_hostMap = f[7];
			_hostPos = new Vector3(P(f[8]), P(f[9]), P(f[10]));
			_expectedRecordMask = I(f[11]);
			_guestGotHandshake = true;
			for (int h = 0; h < 4; h++)
			{
				if (!string.IsNullOrEmpty(Known[h].Record)) _receivedRecordMask |= (1 << h);
			}
			CheckGuestSyncReady();
		}

		public void OnGuestWorldSnapshotReceived()
		{
			if (Role != SessionRole.Guest) return;
			_guestGotWorldSync = true;
			CheckGuestSyncReady();
		}

		private void CheckGuestSyncReady()
		{
			if (Role != SessionRole.Guest || _guestSynced) return;
			if (!_guestGotHandshake || !_guestGotWorldSync) return;
			for (int h = 0; h < 4; h++)
			{
				if ((_expectedRecordMask & (1 << h)) != 0
					&& !MyHeroes.Contains(h)
					&& (_receivedRecordMask & (1 << h)) == 0
					&& string.IsNullOrEmpty(Known[h].Record))
				{
					return;
				}
			}
			_guestSynced = true;
			Game.Screen.Notice("Synced with " + (_hostName ?? "Host") + " - pick 1 or 2 heroes!");
		}

		public void OnJoinClaim(Traveller guest, string[] f)
		{
			// JC|hostId|token|heroesCsv
			if (Role != SessionRole.Host || f.Length < 7 || f[4] != _service.Id) return;
			string token = f[5];
			string cacheKey = guest.Id + "|" + token;
			if (_recentApprovals.TryGetValue(cacheKey, out ApprovalCache cached))
			{
				_service.Send(cached.JokPacket);
				if (cached.SdPacket != null) _service.Send(cached.SdPacket);
				return;
			}

			List<int> reqHeroes = ParseHeroList(f[6], 2);
			if (reqHeroes.Count == 0) return;

			foreach (int h in reqHeroes)
			{
				if (MyHeroes.Contains(h))
				{
					_service.Send("JNO|" + guest.Id + "|" + token + "|" + h + "|" + _service.MyName);
					return;
				}
				Traveller other = _service.Travellers.FirstOrDefault(t => t.Id != guest.Id && t.Heroes.Contains(h));
				if (other != null)
				{
					_service.Send("JNO|" + guest.Id + "|" + token + "|" + h + "|" + other.Name);
					return;
				}
			}

			int deliverGil = _service.Gil?.CurrentGil ?? Math.Max(0, Game.Party.Gil);
			string deliverBag = "";
			bool hasStash = false;
			foreach (int h in reqHeroes)
			{
				if (guest.Heroes.Contains(h)) continue;
				if (!string.IsNullOrEmpty(Known[h].Bag))
				{
					hasStash = true;
					deliverBag = MergeBagStrings(deliverBag, Known[h].Bag);
					Known[h].Bag = "";
				}
				Known[h].Owner = guest.Name;
				Known[h].Seen = DateTime.UtcNow;
			}

			string keys = CollectHostKeyItems();
			string jok = "JOK|" + guest.Id + "|" + token + "|" + string.Join(",", reqHeroes);
			string sd = "SD|" + guest.Id + "|" + token + "|" + (hasStash ? "1" : "0") + "|" + deliverGil.ToString(CultureInfo.InvariantCulture) + "|" + deliverBag + "|" + keys;

			if (_recentApprovals.Count > 12)
			{
				foreach (string old in _recentApprovals.OrderBy(kv => kv.Value.CreatedAt).Take(4).Select(kv => kv.Key).ToList())
					_recentApprovals.Remove(old);
			}
			_recentApprovals[cacheKey] = new ApprovalCache { JokPacket = jok, SdPacket = sd, CreatedAt = DateTime.UtcNow };

			_service.Send(jok);
			_service.Send(sd);
		}

		public void OnJoinApproved(Traveller host, string[] f)
		{
			// JOK|guestId|token|heroesCsv
			if (Role != SessionRole.Guest || !_waitingApproval || f.Length < 7 || f[4] != _service.Id || f[5] != _joinToken) return;
			_guestApproved = true;
			TryCompleteGuestJoin();
		}

		public void OnJoinDenied(Traveller host, string[] f)
		{
			// JNO|guestId|token|heroId|owner
			if (Role != SessionRole.Guest || !_waitingApproval || f.Length < 8 || f[4] != _service.Id || f[5] != _joinToken) return;
			_waitingApproval = false;
			_guestApproved = false;
			_gotStashDelivery = false;
			int hero = I(f[6]);
			string owner = f[7];
			_picked.Remove(hero);
			_service.Claim(CurrentShrineClaims());
			Game.Screen.Notice((hero >= 0 && hero < 4 ? HeroNames[hero] : "Hero") + " is already with " + owner + " - pick another.");
		}

		public void OnStashDelivered(Traveller host, string[] f)
		{
			// SD|guestId|token|hasStash|gil|bag|keys
			if (Role != SessionRole.Guest || f.Length < 10 || f[4] != _service.Id || f[5] != _joinToken) return;
			_gotStashDelivery = true;
			_hasDeliveredStash = f[6] == "1";
			_deliveredGil = Math.Max(0, I(f[7]));
			_deliveredBag = f[8] ?? "";
			_deliveredKeys = f[9] ?? "";
			TryCompleteGuestJoin();
		}

		private void TryCompleteGuestJoin()
		{
			if (!_waitingApproval || !_guestApproved || !_gotStashDelivery) return;
			CommitGuestJoin();
		}

		public void OnPeerDisconnected(Traveller t)
		{
			if (t == null) return;
			if (Role == SessionRole.Guest && (t.Id == _hostId || t.IsHost))
			{
				_hostLost = true;
				return;
			}
			if (Role == SessionRole.Host && t.Heroes.Count > 0)
			{
				foreach (int h in t.Heroes)
				{
					if (h >= 0 && h < 4 && !MyHeroes.Contains(h))
					{
						Known[h].Owner = "";
					}
				}
				string names = string.Join(" & ", t.Heroes.Where(h => h >= 0 && h < 4).Select(h => HeroNames[h]));
				if (names.Length > 0)
				{
					Game.Screen.Notice(t.Name + " left - " + names + " now free (F3 to take over).");
				}
			}
		}

		/// <summary>No journey under way: heroes let go, party and story unlocked.</summary>
		private void Forget(bool clearRole = false)
		{
			MyHeroes.Clear();
			_picked.Clear();
			_claiming = -1;
			_savedMap = null;
			_fieldMap = null;
			_resume = false;
			_loadedFromSave = false;
			_openedFromField = false;
			_autosaveOnField = false;
			_saveAfterOpening = false;
			_toShrineIn = -1;
			_warpIn = -1;
			_leaveIn = -1;
			_waitingApproval = false;
			_guestApproved = false;
			_gotStashDelivery = false;
			_guestGotHandshake = false;
			_guestGotWorldSync = false;
			_guestSynced = false;
			_service.World.ClearPendingInitialSnapshot();
			if (clearRole)
			{
				Role = SessionRole.None;
				_startingNewHost = false;
				_service.Gil?.Reset();
				CampaignId = "";
				_hostId = null;
				_hostName = null;
				_hostLost = false;
				_hostMap = null;
				_joinToken = "";
				_recentApprovals.Clear();
				for (int i = 0; i < 4; i++) Known[i] = new KnownHero();
			}
			Game.Party.Restrict(null);
			Game.Party.Protagonist = -1;
			_service.Claim(Array.Empty<int>());
		}

		private void CancelShrine()
		{
			if (_chosen) return;
			bool wasOpenedFromField = _openedFromField;
			bool canKeepHeroes = wasOpenedFromField
				&& MyHeroes.Count > 0
				&& !MyHeroes.Any(h => Taken(h, out _));
			string returnMap = IsWarpableMap(_savedMap) ? _savedMap : (Role == SessionRole.Guest && IsWarpableMap(_hostMap) ? _hostMap : null);
			Vector3 returnPos = IsWarpableMap(_savedMap) ? _savedPos : _hostPos;

			_openedFromField = false;
			_startingNewHost = false;
			_waitingApproval = false;
			_guestApproved = false;
			_gotStashDelivery = false;
			_claiming = -1;
			_picked.Clear();
			End();
			Game.Hero.Unfreeze();
			if (canKeepHeroes && returnMap != null)
			{
				_service.Claim(MyHeroes);
				Game.Field.Warp(returnMap, returnPos);
				return;
			}
			if (canKeepHeroes)
			{
				_service.Claim(MyHeroes);
				Game.Field.Warp("t01_01", SafeTownPos);
				return;
			}
			Forget(true);
			Game.Title.Return();
		}

		private static bool SafeFlag(uint group, uint index)
		{
			try { return Game.Flags.Get(group, index); }
			catch (Exception) { return false; }
		}

		private void RecoverHeroesFromPartyIfEmpty()
		{
			if (MyHeroes.Count > 0 || Game.Title.IsShowing || _choosing || string.IsNullOrEmpty(Game.Field.Map) || Game.Field.Map == ShrineMap) return;
			bool isHostProfile = Game.Title.SaveProfile == HostProfile;
			bool isGuestProfile = Game.Title.SaveProfile == GuestProfile;
			if (!isHostProfile && !isGuestProfile) return;
			bool heroPresent = Game.Hero != null && Game.Hero.Present;
			if (isHostProfile && !_loadedFromSave && !SafeFlag(0u, 1u) && !heroPresent) return;
			if (isGuestProfile && !heroPresent) return;

			if (Role == SessionRole.None)
			{
				Role = isGuestProfile ? SessionRole.Guest : SessionRole.Host;
			}
			if (Role == SessionRole.Host && string.IsNullOrEmpty(CampaignId))
			{
				CampaignId = Guid.NewGuid().ToString("N").Substring(0, 8);
			}

			IReadOnlyList<PartyMember> members = Game.Party.Members;
			if (members == null || members.Count == 0) return;
			int maxCount = Role == SessionRole.Guest ? 2 : 4;
			List<int> recovered = new List<int>();
			foreach (PartyMember m in members)
			{
				if (m != null && m.Id >= 0 && m.Id < 4 && !recovered.Contains(m.Id))
				{
					recovered.Add(m.Id);
					if (recovered.Count >= maxCount) break;
				}
			}
			if (recovered.Count > 0)
			{
				Hold(recovered);
				_service.Claim(MyHeroes);
				_service.SendRecordsNow();
				if (Role == SessionRole.Guest) SendGuestStashNow();
				Game.Log("fellowship: recovered " + Role + " sub-party from party state: " + string.Join(", ", MyHeroes.Select(id => HeroNames[id])));
			}
		}

		/// <summary>Hold the party to this sub-party of heroes.</summary>
		private void Hold(IEnumerable<int> heroes)
		{
			List<int> valid = new List<int>();
			if (heroes != null)
			{
				foreach (int h in heroes)
				{
					if (h >= 0 && h < 4 && !valid.Contains(h)) valid.Add(h);
				}
			}
			MyHeroes.Clear();
			MyHeroes.AddRange(valid);
			if (MyHeroes.Count == 0) return;
			Game.Party.Protagonist = MyHeroes[0];
			Game.Party.Restrict(MyHeroes);
		}

		/// <summary>Whether a traveller on the wire plays this hero.</summary>
		public bool Taken(int hero, out Traveller by)
		{
			by = _service.Travellers.FirstOrDefault(t => t.Heroes.Contains(hero));
			return by != null;
		}

		private List<int> CurrentShrineClaims()
		{
			List<int> list = new List<int>(_picked);
			if (_claiming >= 0 && !list.Contains(_claiming)) list.Add(_claiming);
			return list;
		}

		// ---- the choosing ----

		private void Begin()
		{
			if (Role == SessionRole.None)
			{
				Role = Game.Title.SaveProfile == GuestProfile ? SessionRole.Guest : SessionRole.Host;
			}
			if (_startingNewHost)
			{
				MyHeroes.Clear();
				_savedMap = null;
				_fieldMap = null;
				_loadedFromSave = false;
				_resume = false;
				for (int i = 0; i < 4; i++) Known[i] = new KnownHero();
			}
			else
			{
				RecoverHeroesFromPartyIfEmpty();
			}
			_choosing = true;
			_chosen = false;
			_waitingApproval = false;
			_guestApproved = false;
			_gotStashDelivery = false;
			_continuing = !_startingNewHost && (Role == SessionRole.Guest || MyHeroes.Count > 0 || _loadedFromSave || SafeFlag(0u, 1u));
			_picked.Clear();
			if (_continuing)
			{
				foreach (int h in MyHeroes)
				{
					if (!Taken(h, out _)) _picked.Add(h);
				}
			}
			_cursor = _picked.Count > 0 ? _picked[0] : 0;
			_claiming = -1;
			_leaveIn = -1;
			_toShrineIn = -1;
			_warpIn = -1;

			if (Role == SessionRole.Guest)
			{
				_guestGotHandshake = false;
				_guestGotWorldSync = false;
				_expectedRecordMask = 0;
				_receivedRecordMask = 0;
				_guestSynced = false;
				_joinToken = Guid.NewGuid().ToString("N").Substring(0, 8);
				_lastJoinRequestSent = DateTime.MinValue;
				_service.World.ClearPendingInitialSnapshot();
			}

			NoteMine();
			_service.Claim(CurrentShrineClaims());
			Game.Input.Capture = true;
			Game.Hero.Teleport(Aside);
			Game.Hero.Freeze();
			for (int i = 0; i < 4; i++)
			{
				_figures[i]?.Remove();
				_figures[i] = Game.Npcs.Spawn(Model(i), Places[i], 0f);
			}
			Game.Camera.MoveTo(CameraAt);
			Game.Camera.LookAt(CameraLook);
			Game.Screen.FadeIn(20);
			Game.Log("fellowship: the choosing (" + Role + ") - pick 1.." + CurrentMaxHeroes + " hero(es)");
			Pose();
		}

		private void End()
		{
			if (!_choosing) return;
			_choosing = false;
			for (int i = 0; i < 4; i++) { _figures[i]?.Remove(); _figures[i] = null; }
			Game.Input.Capture = false;
			Game.Camera.Follow();
		}

		private void Pose()
		{
			for (int i = 0; i < 4; i++) if (i == _cursor) _figures[i]?.PlayMotion(1001);
		}

		public void OnUpdate()
		{
			if (Game.Time.Frame % 30 == 0)
			{
				NoteField();
				if (MyHeroes.Count == 0) RecoverHeroesFromPartyIfEmpty();
			}
			if (Role == SessionRole.Host)
			{
				if (_saveAfterOpening && MyHeroes.Count > 0 && !_choosing && Game.Field.Map == OpeningMap && Game.Hero.Present && !Game.Field.Busy)
				{
					_saveAfterOpening = false;
					Game.Field.Autosave();
					Game.Log("fellowship: the opening is over - the Host journey is saved");
				}
				if (_autosaveOnField && MyHeroes.Count > 0 && !_choosing && Game.Field.Map != ShrineMap && Game.Hero.Present && !Game.Field.Busy)
				{
					_autosaveOnField = false;
					Game.Field.Autosave();
					Game.Log("fellowship: Host hero change - autosaved");
				}
			}
			if (_toShrineIn > 0 && --_toShrineIn == 0)
			{
				if (Game.Field.Busy) { _toShrineIn = 10; return; }
				_toShrineIn = -1;
				Game.Field.Warp(ShrineMap, Aside);
				return;
			}
			if (!_choosing)
			{
				if (Game.Title.IsShowing && Game.Title.HasSave(HostProfile))
				{
					if (Game.Input.KeyPressed("Tab") || Game.Input.KeyPressed("N"))
					{
						_hostNewMode = !_hostNewMode;
						Game.Screen.Notice("Host Game: " + (_hostNewMode ? "NEW GAME" : "CONTINUE"));
						return;
					}
					if (Game.Input.PointerPressed && Game.Input.PointerY >= 338f && Game.Input.PointerY <= 366f)
					{
						float px = Game.Input.PointerX;
						if (px >= 560f && px <= 664f)
						{
							_hostNewMode = false;
							Game.Screen.Notice("Host Game: CONTINUE");
							return;
						}
						if (px >= 672f && px <= 776f)
						{
							_hostNewMode = true;
							Game.Screen.Notice("Host Game: NEW GAME");
							return;
						}
					}
				}
				if (_toShrineIn <= 0
					&& MyHeroes.Count > 0
					&& Game.Input.KeyPressed("F3")
					&& !Game.Battle.InBattle
					&& !Game.Field.Busy
					&& !Game.Menus.Showing
					&& Game.Menus.Current == null
					&& !Game.Dialogue.IsOpen
					&& !string.IsNullOrEmpty(Game.Field.Map)
					&& Game.Field.Map != ShrineMap
					&& Game.Hero.Present)
				{
					if (_service.IsOnOverworld || IsWorldMap(Game.Field.Map))
					{
						Game.Screen.Notice("Enter a town or dungeon first to change heroes (F3).");
						return;
					}
					if (!IsWarpableMap(Game.Field.Map)) return;
					if (Role == SessionRole.Guest)
					{
						if (_service.FindLiveHost() == null)
						{
							Game.Screen.Notice("Host not connected - cannot swap heroes right now.");
							return;
						}
						SendGuestStashNow();
					}
					NoteMine();
					NoteField();
					_savedMap = Game.Field.Map;
					_savedPos = Game.Hero.Position;
					_openedFromField = true;
					_service.SendRecordsNow();
					Game.Screen.FadeOut(10);
					_toShrineIn = 12;
				}
				return;
			}
			if (_warpIn > 0) { if (--_warpIn == 0) WarpOn(); return; }
			if (_leaveIn > 0 && --_leaveIn == 0) { Leave(); return; }
			if (_chosen) return;

			if (Role == SessionRole.Guest && !_guestSynced)
			{
				DateTime now = DateTime.UtcNow;
				if ((now - _lastJoinRequestSent).TotalSeconds >= 0.5)
				{
					Traveller host = _service.FindLiveHost();
					if (host != null && IsWarpableMap(host.Map))
					{
						_hostId = host.Id;
						_hostName = host.Name;
						_service.Send("JR|" + host.Id + "|" + _joinToken);
					}
					_lastJoinRequestSent = now;
				}
			}

			if (_waitingApproval)
			{
				DateTime now = DateTime.UtcNow;
				if ((now - _approvalSentAt).TotalSeconds > 4.0)
				{
					_waitingApproval = false;
					Game.Screen.Notice("Host did not respond - try confirming again.");
				}
				else if ((now - _lastApprovalResend).TotalSeconds >= 0.5)
				{
					SendJoinClaimPacket();
					_lastApprovalResend = now;
				}
				if (Game.Input.KeyPressed("Escape") || Game.Input.KeyPressed("Back")) CancelShrine();
				return;
			}

			if (_claiming >= 0) { Claiming(); return; }

			if (Game.Input.KeyPressed("Escape") || Game.Input.KeyPressed("Back"))
			{
				CancelShrine();
				return;
			}
			if (Game.Input.PointerPressed)
			{
				float px = Game.Input.PointerX, py = Game.Input.PointerY;
				if ((px >= 12f && px <= 148f && py >= 22f && py <= 52f) || (px >= 680f && py <= 76f))
				{
					CancelShrine();
					return;
				}
			}

			if (Game.Input.Pressed(Pad.Left) || Game.Input.KeyPressed("Left")) { _cursor = (_cursor + 3) % 4; Pose(); }
			if (Game.Input.Pressed(Pad.Right) || Game.Input.KeyPressed("Right")) { _cursor = (_cursor + 1) % 4; Pose(); }

			if (Game.Input.Pressed(Pad.A) || Game.Input.KeyPressed("Z"))
			{
				if (Role == SessionRole.Guest && !_guestSynced)
				{
					Game.Screen.Notice("Syncing with " + (_hostName ?? "Host") + "... please wait.");
					return;
				}
				if (_picked.Contains(_cursor))
				{
					_picked.Remove(_cursor);
					_service.Claim(CurrentShrineClaims());
					Game.Screen.Notice("Released " + HeroNames[_cursor] + ".");
					return;
				}
				int max = CurrentMaxHeroes;
				if (_picked.Count >= max)
				{
					Game.Screen.Notice("Sub-party full (max " + max + "). Press Z on a picked hero to release, or C/Start to begin.");
					return;
				}
				if (Taken(_cursor, out Traveller by))
				{
					Game.Screen.Notice(HeroNames[_cursor] + " journeys with " + by.Name + " already.");
					return;
				}
				_claiming = _cursor;
				_claimedAt = DateTime.UtcNow;
				_service.Claim(CurrentShrineClaims());
				Game.Log("fellowship: claiming " + HeroNames[_claiming]);
				return;
			}

			if (Game.Input.Pressed(Pad.B) || Game.Input.KeyPressed("X"))
			{
				if (_picked.Count > 0)
				{
					int removed = _picked[_picked.Count - 1];
					_picked.RemoveAt(_picked.Count - 1);
					_service.Claim(CurrentShrineClaims());
					Game.Screen.Notice("Released " + HeroNames[removed] + ".");
				}
				else CancelShrine();
				return;
			}

			if (Game.Input.Pressed(Pad.X) || Game.Input.Pressed(Pad.Start) || Game.Input.KeyPressed("C"))
			{
				if (Role == SessionRole.Guest && !_guestSynced)
				{
					Game.Screen.Notice("Syncing with " + (_hostName ?? "Host") + "... please wait.");
					return;
				}
				if (_picked.Count == 0)
				{
					Game.Screen.Notice("Pick at least 1 hero first (Z).");
					return;
				}
				if (Role == SessionRole.Guest) StartGuestClaim();
				else CommitHostSelection();
			}
		}

		private void SendJoinClaimPacket()
		{
			if (string.IsNullOrEmpty(_hostId)) return;
			_service.Send("JC|" + _hostId + "|" + _joinToken + "|" + string.Join(",", _picked));
		}

		private void StartGuestClaim()
		{
			Traveller host = _service.FindLiveHost();
			if (host == null)
			{
				Game.Screen.Notice("Host disconnected - cannot confirm.");
				return;
			}
			_hostId = host.Id;
			_hostName = host.Name;
			_waitingApproval = true;
			_guestApproved = false;
			_gotStashDelivery = false;
			_approvalSentAt = DateTime.UtcNow;
			_lastApprovalResend = _approvalSentAt;
			SendJoinClaimPacket();
		}

		private void Claiming()
		{
			Traveller other = _service.Travellers.FirstOrDefault(t => t.Heroes.Contains(_claiming) && string.CompareOrdinal(t.Id, _service.Id) < 0);
			if (other != null)
			{
				Game.Screen.Notice(other.Name + " chose " + HeroNames[_claiming] + " first.");
				_claiming = -1;
				_service.Claim(CurrentShrineClaims());
				return;
			}
			if ((DateTime.UtcNow - _claimedAt).TotalSeconds < 0.6) return;
			int hero = _claiming;
			_claiming = -1;
			if (!_picked.Contains(hero) && _picked.Count < CurrentMaxHeroes) _picked.Add(hero);
			_figures[hero]?.PlayMotion(1001);
			Game.Screen.Notice("Selected " + HeroNames[hero] + " (" + _picked.Count + "/" + CurrentMaxHeroes + ")");
		}

		private void CommitGuestJoin()
		{
			_waitingApproval = false;
			_service.World.ApplyPendingInitialSnapshot();

			Game.Party.Restrict(null);
			if (!_openedFromField)
			{
				Game.Party.Protagonist = _picked[0];
				Game.Party.Reset(_picked[0]);
				if (Known[_picked[0]].Record != null)
				{
					Game.Party.Import(_picked[0], Known[_picked[0]].Record);
					Known[_picked[0]].Record = null;
				}
				foreach (int h in _picked.Skip(1))
				{
					if (Known[h].Record != null)
					{
						Game.Party.Import(h, Known[h].Record);
						Known[h].Record = null;
					}
					Game.Party.AddMember(h);
					PartyMember m = Game.Party.Member(h);
					if (m != null && m.Level < 1)
					{
						Game.Party.SetLevel(h, 1);
						Game.Party.Heal(h, 9999, true);
					}
				}
				if (_hasDeliveredStash)
				{
					MergeItemsAndKeys(_deliveredBag, _deliveredKeys, replaceNonKey: true);
				}
				else
				{
					MergeItemsAndKeys("", _deliveredKeys, replaceNonKey: true);
				}
			}
			else
			{
				List<int> currentParty = Game.Party.Members?.Select(m => m.Id).Where(id => id >= 0 && id < 4).ToList() ?? new List<int>();
				foreach (int oldH in MyHeroes.Union(currentParty).Where(h => !_picked.Contains(h)).ToList())
				{
					string mine = Game.Party.Export(oldH);
					Game.Party.RemoveMember(oldH);
					if (mine != null)
					{
						Known[oldH].Record = mine;
						Known[oldH].Owner = "";
						_service.SendRecord(oldH, mine);
					}
				}
				foreach (int newH in _picked.Where(h => !MyHeroes.Contains(h)))
				{
					if (Known[newH].Record != null)
					{
						Game.Party.Import(newH, Known[newH].Record);
						Known[newH].Record = null;
					}
					if (!currentParty.Contains(newH)) Game.Party.AddMember(newH);
					PartyMember m = Game.Party.Member(newH);
					if (m != null && m.Level < 1)
					{
						Game.Party.SetLevel(newH, 1);
						Game.Party.Heal(newH, 9999, true);
					}
				}
				if (_hasDeliveredStash)
				{
					MergeItemsAndKeys(_deliveredBag, _deliveredKeys, replaceNonKey: false);
				}
				else
				{
					MergeItemsAndKeys("", _deliveredKeys, replaceNonKey: false);
				}
			}

			_service.Gil?.InitFromHost(_deliveredGil);
			Game.Party.Arrange(_picked);
			Hold(_picked);
			_saveAfterOpening = false;
			_autosaveOnField = false;
			_openedFromField = false;

			_chosen = true;
			_service.Claim(MyHeroes);
			_service.SendRecordsNow();
			Game.Screen.Notice("Joined " + (_hostName ?? "Host") + " as " + string.Join(" & ", MyHeroes.Select(h => HeroNames[h])) + ".");
			Game.Log("fellowship: guest joined as " + string.Join(", ", MyHeroes.Select(h => HeroNames[h])));
			foreach (int h in MyHeroes) _figures[h]?.PlayMotion(1001);
			_leaveIn = 35;
		}

		private void CommitHostSelection()
		{
			foreach (int h in _picked.ToList())
			{
				Traveller conflict = _service.Travellers.FirstOrDefault(t => t.Heroes.Contains(h));
				if (conflict != null)
				{
					_picked.Remove(h);
					_service.Claim(CurrentShrineClaims());
					Game.Screen.Notice(conflict.Name + " holds " + HeroNames[h] + " - pick another hero.");
					return;
				}
			}

			bool isExistingGame = !_startingNewHost && (_continuing || _loadedFromSave || SafeFlag(0u, 1u));
			_startingNewHost = false;
			if (!isExistingGame)
			{
				Game.Party.Restrict(null);
				Game.Party.Protagonist = _picked[0];
				Game.Party.Reset(_picked[0]);
				foreach (int h in _picked.Skip(1))
				{
					Game.Party.AddMember(h);
					PartyMember m = Game.Party.Member(h);
					if (m != null && m.Level < 1)
					{
						Game.Party.SetLevel(h, 1);
						Game.Party.Heal(h, 9999, true);
					}
				}
				Game.Party.HealAll();
				Game.Party.Arrange(_picked);
				Hold(_picked);
				_saveAfterOpening = true;
			}
			else
			{
				Game.Party.Restrict(null);
				List<int> currentParty = Game.Party.Members?.Select(m => m.Id).Where(id => id >= 0 && id < 4).ToList() ?? new List<int>();
				foreach (int oldH in MyHeroes.Union(currentParty).Where(h => !_picked.Contains(h)).ToList())
				{
					string mine = Game.Party.Export(oldH);
					Game.Party.RemoveMember(oldH);
					if (mine != null)
					{
						Known[oldH].Record = mine;
						Known[oldH].Owner = "";
						_service.SendRecord(oldH, mine);
					}
				}
				foreach (int newH in _picked.Where(h => !MyHeroes.Contains(h)))
				{
					if (Known[newH].Record != null)
					{
						Game.Party.Import(newH, Known[newH].Record);
						Known[newH].Record = null;
					}
					if (!currentParty.Contains(newH))
					{
						if (!string.IsNullOrEmpty(Known[newH].Bag))
						{
							MergeItemsAndKeys(Known[newH].Bag, "", replaceNonKey: false);
							Known[newH].Bag = "";
						}
						Known[newH].Gil = 0;
						Game.Party.AddMember(newH);
					}
					PartyMember m = Game.Party.Member(newH);
					if (m != null && m.Level < 1)
					{
						Game.Party.SetLevel(newH, 1);
						Game.Party.Heal(newH, 9999, true);
					}
				}
				Game.Party.Arrange(_picked);
				Hold(_picked);
				_saveAfterOpening = false;
				_openedFromField = false;
				_autosaveOnField = true;
			}

			_chosen = true;
			_service.Claim(MyHeroes);
			_service.SendRecordsNow();
			Game.Screen.Notice("Hosting as " + string.Join(" & ", MyHeroes.Select(h => HeroNames[h])) + ".");
			Game.Log("fellowship: hosting as " + string.Join(", ", MyHeroes.Select(h => HeroNames[h])));
			foreach (int h in MyHeroes) _figures[h]?.PlayMotion(1001);
			_leaveIn = 35;
		}

		private void Leave()
		{
			Game.Screen.FadeOut(15);
			_warpIn = 20;
		}

		private void WarpOn()
		{
			bool opening = _saveAfterOpening;
			bool existing = _loadedFromSave || SafeFlag(0u, 1u);
			End();
			Game.Hero.Unfreeze();

			if (Role == SessionRole.Guest)
			{
				Traveller host = _service.FindLiveHost();
				if (host != null && IsWarpableMap(host.Map))
				{
					Game.Field.Warp(host.Map, host.Position);
					return;
				}
				if (IsWarpableMap(_hostMap)) { Game.Field.Warp(_hostMap, _hostPos); return; }
				if (IsWarpableMap(_savedMap)) { Game.Field.Warp(_savedMap, _savedPos); return; }
				Game.Field.Warp("t01_01", SafeTownPos);
				return;
			}

			if (opening) Game.Field.Warp(OpeningMap, Vector3.Zero);
			else if (IsWarpableMap(_savedMap)) Game.Field.Warp(_savedMap, _savedPos);
			else if (!existing && !_autosaveOnField) Game.Field.Warp(OpeningMap, Vector3.Zero);
			else Game.Field.Warp("t01_01", SafeTownPos);
		}

		/// <summary>Over the shrine: the names under the figures, their standing, who has whom, the choice.</summary>
		public void Draw()
		{
			if (!_choosing)
			{
				if (Game.Title.IsShowing)
				{
					Color twBg = new Color(18, 26, 54, 230);
					Color twActive = new Color(55, 95, 175, 245);
					Color twIdle = new Color(32, 44, 82, 230);
					Color twWhite = new Color(255, 255, 255);
					Color twYellow = new Color(255, 230, 120);
					Color twDim = new Color(195, 200, 220);
					Color twGreen = new Color(160, 240, 170);

					Game.Draw.Rect(550, 296, 236, 134, twBg);
					Game.Draw.Text("FFOnline Co-op", 560, 304, twWhite, 12);

					bool hasSave = Game.Title.HasSave(HostProfile);
					if (hasSave)
					{
						Game.Draw.Text("Host Game mode (Tab):", 560, 322, twDim, 10);

						Game.Draw.Rect(560, 338, 104, 28, !_hostNewMode ? twActive : twIdle);
						string cLbl = "CONTINUE";
						Game.Draw.Text(cLbl, 612 - Game.Draw.MeasureText(cLbl, 11) / 2, 346, !_hostNewMode ? twYellow : twDim, 11);

						Game.Draw.Rect(672, 338, 104, 28, _hostNewMode ? twActive : twIdle);
						string nLbl = "NEW GAME";
						Game.Draw.Text(nLbl, 724 - Game.Draw.MeasureText(nLbl, 11) / 2, 346, _hostNewMode ? twYellow : twDim, 11);
					}
					else
					{
						Game.Draw.Text("Host Game: New Campaign", 560, 336, twDim, 11);
					}

					Traveller host = _service.FindLiveHost();
					string line1 = host != null ? "LAN Host: " + host.Name : "LAN Host: none";
					string line2 = host != null ? "At " + host.Where + " -> Join Game" : "Start Host Game first";
					Game.Draw.Text(line1, 560, 380, host != null ? twGreen : twDim, 11);
					Game.Draw.Text(line2, 560, 398, twDim, 10);
				}
				return;
			}
			Color white = new Color(255, 255, 255), yellow = new Color(255, 230, 120), dim = new Color(150, 150, 165), red = new Color(255, 120, 110), green = new Color(150, 230, 150), shade = new Color(0, 0, 0, 160);
			string title;
			if (Role == SessionRole.Guest && !_guestSynced)
			{
				Traveller liveHost = _service.FindLiveHost();
				if (liveHost == null)
					title = "Waiting for a Host on LAN... (Esc to go back)";
				else if (!IsWarpableMap(liveHost.Map))
					title = liveHost.Name + " is on world map / shrine - waiting...";
				else
					title = "Syncing campaign with " + liveHost.Name + "...";
			}
			else if (_waitingApproval)
				title = "Confirming with " + (_hostName ?? "Host") + "...";
			else if (_claiming >= 0)
				title = "Claiming " + HeroNames[_claiming] + "...";
			else if (_picked.Count > 0)
				title = "Sub-party ready (" + _picked.Count + "/" + CurrentMaxHeroes + ") - press C or Start to begin";
			else
				title = Role == SessionRole.Host ? "Host: choose 1-" + CurrentMaxHeroes + " heroes" : "Choose 1 or 2 heroes to join " + (_hostName ?? "Host");

			Game.Draw.Rect(12, 22, 136, 30, shade);
			Game.Draw.Text("< Back (Esc)", 24, 30, white, 12);
			float tw = Game.Draw.MeasureText(title, 16);
			Game.Draw.Rect(400 - tw / 2 - 12, 22, tw + 24, 30, shade);
			Game.Draw.Text(title, 400 - tw / 2, 28, white, 16);

			for (int i = 0; i < 4; i++)
			{
				Vector2? at = Game.Camera.WorldToScreen(new Vector3(Places[i].X, Places[i].Y + 21, Places[i].Z));
				if (!at.HasValue) continue;
				bool taken = Taken(i, out Traveller by);
				int pickedIdx = _picked.IndexOf(i);
				KnownHero k = Known[i];
				string name = HeroNames[i];
				bool hasSavedRec = !string.IsNullOrEmpty(k.Record);
				string standing = taken || MyHeroes.Contains(i) || hasSavedRec
					? (k.Level > 0 ? "Lv. " + k.Level + (k.Job.Length > 0 ? "  " + k.Job : "") : "ready")
					: (_continuing ? "available (Lv. 1)" : "");
				string whose = taken
					? by.Name + (by.IsHost ? " [HOST]" : "")
					: pickedIdx == 0
						? "1st (leader)"
						: pickedIdx >= 1
							? (pickedIdx + 1) + (pickedIdx == 1 ? "nd" : pickedIdx == 2 ? "rd" : "th") + " (sub-party)"
							: _continuing && MyHeroes.Contains(i)
								? "you, last time"
								: (hasSavedRec && k.Level > 0 && k.Owner.Length > 0)
									? "with " + k.Owner
									: "";
				float w = Math.Max(Game.Draw.MeasureText(name, 14), Math.Max(Game.Draw.MeasureText(standing, 10), Game.Draw.MeasureText(whose, 10)));
				Game.Draw.Rect(at.Value.X - w / 2 - 8, at.Value.Y - 4, w + 16, standing.Length > 0 || whose.Length > 0 ? 56 : 24, shade);
				Game.Draw.Text(name, at.Value.X - Game.Draw.MeasureText(name, 14) / 2, at.Value.Y, taken ? dim : i == _cursor ? yellow : white, 14);
				if (standing.Length > 0) Game.Draw.Text(standing, at.Value.X - Game.Draw.MeasureText(standing, 10) / 2, at.Value.Y + 20, taken ? dim : white, 10);
				if (whose.Length > 0) Game.Draw.Text(whose, at.Value.X - Game.Draw.MeasureText(whose, 10) / 2, at.Value.Y + 33, taken ? red : pickedIdx >= 0 || MyHeroes.Contains(i) ? green : dim, 10);
				if (i == _cursor) Game.Draw.Text("v", at.Value.X - 4, at.Value.Y - 20, taken ? red : yellow, 14);
			}

			List<string> here = _service.Travellers.Select(t => t.Name + (t.IsHost ? " [HOST]" : "") + (t.Heroes.Count > 0 ? " (" + string.Join(", ", t.Heroes.Select(h => HeroNames[h])) + ")" : "")).ToList();
			string foot = _picked.Count == 0
				? "Left/Right: move   Z: pick hero (1-" + CurrentMaxHeroes + ")   X/B/Esc: back"
				: _picked.Count < CurrentMaxHeroes
					? "Z: pick/release   C/Start: begin (" + _picked.Count + ")   Esc: back"
					: "Ready (" + _picked.Count + "/" + CurrentMaxHeroes + ")   C/Start: begin   Z: release   Esc: back";
			float fw = Game.Draw.MeasureText(foot, 12);
			Game.Draw.Rect(400 - fw / 2 - 12, 420, fw + 24, 26, shade);
			Game.Draw.Text(foot, 400 - fw / 2, 426, white, 12);
			string others = here.Count == 0 ? "No one else connected yet." : "Here: " + string.Join(", ", here);
			Game.Draw.Text(others, 12, 456, dim, 10);
		}

		// ---- the save chunk (Host only) ----

		private string _fieldMap;
		private Vector3 _fieldPos;

		private void NoteField()
		{
			if (Game.Battle.InBattle || _choosing || _service.IsOnOverworld || !Game.Hero.Present || !IsWarpableMap(Game.Field.Map)) return;
			_fieldMap = Game.Field.Map;
			_fieldPos = Game.Hero.Position;
		}

		private object[] SerializeKnown() =>
			Known.Select(k => new { k.Level, k.Job, k.Owner, k.Record, k.Bag, k.Gil }).ToArray();

		private void ApplyKnownJson(JsonElement known)
		{
			if (known.ValueKind != JsonValueKind.Array) return;
			int i = 0;
			foreach (JsonElement k in known.EnumerateArray())
			{
				if (i > 3) break;
				Known[i].Level = k.TryGetProperty("Level", out JsonElement l) && l.ValueKind == JsonValueKind.Number ? l.GetInt32() : 0;
				Known[i].Job = k.TryGetProperty("Job", out JsonElement j) && j.ValueKind == JsonValueKind.String ? j.GetString() ?? "" : "";
				Known[i].Owner = k.TryGetProperty("Owner", out JsonElement o) && o.ValueKind == JsonValueKind.String ? o.GetString() ?? "" : "";
				Known[i].Record = k.TryGetProperty("Record", out JsonElement r) && r.ValueKind == JsonValueKind.String ? r.GetString() : null;
				Known[i].Bag = k.TryGetProperty("Bag", out JsonElement b) && b.ValueKind == JsonValueKind.String ? b.GetString() ?? "" : "";
				Known[i].Gil = k.TryGetProperty("Gil", out JsonElement g) && g.ValueKind == JsonValueKind.Number ? g.GetInt32() : 0;
				i++;
			}
		}

		public object Save()
		{
			if (Role == SessionRole.Guest || Game.Title.SaveProfile != HostProfile) return null;
			RecoverHeroesFromPartyIfEmpty();
			NoteMine();
			NoteField();
			int[] heroes = (MyHeroes.Count > 0 ? MyHeroes : _picked).ToArray();
			Vector3 pos = _fieldMap != null ? _fieldPos : _savedPos;
			return new
			{
				Role = "Host",
				CampaignId,
				Hero = heroes.Length > 0 ? heroes[0] : -1,
				Heroes = heroes,
				Map = _fieldMap ?? _savedMap,
				X = pos.X, Y = pos.Y, Z = pos.Z,
				Known = SerializeKnown(),
			};
		}

		public object HandOver()
		{
			RecoverHeroesFromPartyIfEmpty();
			NoteMine();
			NoteField();
			return new
			{
				Role = (int)Role,
				CampaignId,
				HostId = _hostId,
				HostName = _hostName,
				HostLost = _hostLost,
				Heroes = MyHeroes.ToArray(),
				SavedMap = _savedMap,
				SavedPos = new[] { _savedPos.X, _savedPos.Y, _savedPos.Z },
				FieldMap = _fieldMap,
				FieldPos = new[] { _fieldPos.X, _fieldPos.Y, _fieldPos.Z },
				LoadedFromSave = _loadedFromSave,
				Resume = _resume,
				Choosing = _choosing,
				SaveAfterOpening = _saveAfterOpening,
				Known = SerializeKnown(),
			};
		}

		public void TakeOver(JsonElement data)
		{
			if (data.ValueKind != JsonValueKind.Object)
			{
				RecoverHeroesFromPartyIfEmpty();
				return;
			}
			if (data.TryGetProperty("Role", out JsonElement rl) && rl.ValueKind == JsonValueKind.Number)
				Role = (SessionRole)rl.GetInt32();
			if (data.TryGetProperty("CampaignId", out JsonElement cid) && cid.ValueKind == JsonValueKind.String)
				CampaignId = cid.GetString() ?? "";
			if (data.TryGetProperty("HostId", out JsonElement hid) && hid.ValueKind == JsonValueKind.String)
				_hostId = hid.GetString();
			if (data.TryGetProperty("HostName", out JsonElement hn) && hn.ValueKind == JsonValueKind.String)
				_hostName = hn.GetString();
			_hostLost = data.TryGetProperty("HostLost", out JsonElement hl) && hl.ValueKind == JsonValueKind.True;

			List<int> heroes = new List<int>();
			if (data.TryGetProperty("Heroes", out JsonElement hs) && hs.ValueKind == JsonValueKind.Array)
			{
				foreach (JsonElement item in hs.EnumerateArray())
				{
					if (item.ValueKind == JsonValueKind.Number)
					{
						int id = item.GetInt32();
						if (id >= 0 && id < 4 && !heroes.Contains(id)) heroes.Add(id);
					}
				}
			}
			if (data.TryGetProperty("SavedMap", out JsonElement sm) && sm.ValueKind == JsonValueKind.String) _savedMap = sm.GetString();
			if (data.TryGetProperty("SavedPos", out JsonElement sp) && sp.ValueKind == JsonValueKind.Array && sp.GetArrayLength() >= 3)
				_savedPos = new Vector3((float)sp[0].GetDouble(), (float)sp[1].GetDouble(), (float)sp[2].GetDouble());
			if (data.TryGetProperty("FieldMap", out JsonElement fm) && fm.ValueKind == JsonValueKind.String) _fieldMap = fm.GetString();
			if (data.TryGetProperty("FieldPos", out JsonElement fp) && fp.ValueKind == JsonValueKind.Array && fp.GetArrayLength() >= 3)
				_fieldPos = new Vector3((float)fp[0].GetDouble(), (float)fp[1].GetDouble(), (float)fp[2].GetDouble());
			_loadedFromSave = data.TryGetProperty("LoadedFromSave", out JsonElement lfs) && lfs.ValueKind == JsonValueKind.True;
			_resume = data.TryGetProperty("Resume", out JsonElement res) && res.ValueKind == JsonValueKind.True;
			_choosing = data.TryGetProperty("Choosing", out JsonElement ch) && ch.ValueKind == JsonValueKind.True;
			_saveAfterOpening = data.TryGetProperty("SaveAfterOpening", out JsonElement sao) && sao.ValueKind == JsonValueKind.True;
			if (data.TryGetProperty("Known", out JsonElement known)) ApplyKnownJson(known);
			if (heroes.Count > 0)
			{
				Hold(heroes);
				_service.Claim(MyHeroes);
				_service.SendRecordsNow();
			}
			else RecoverHeroesFromPartyIfEmpty();
		}

		public void Load(int version, JsonElement data)
		{
			if (_startingNewHost)
			{
				Game.Log("fellowship: ignoring saved Host chunk during New Game start");
				return;
			}
			if (Game.Title.SaveProfile != HostProfile)
			{
				if (Game.Title.SaveProfile != GuestProfile) Forget(true);
				return;
			}
			Role = SessionRole.Host;
			CampaignId = data.TryGetProperty("CampaignId", out JsonElement cid) && cid.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(cid.GetString())
				? cid.GetString()
				: Guid.NewGuid().ToString("N").Substring(0, 8);
			List<int> heroes = new List<int>();
			if (data.TryGetProperty("Heroes", out JsonElement hs) && hs.ValueKind == JsonValueKind.Array)
			{
				foreach (JsonElement item in hs.EnumerateArray())
				{
					if (item.ValueKind == JsonValueKind.Number)
					{
						int id = item.GetInt32();
						if (id >= 0 && id < 4 && !heroes.Contains(id)) heroes.Add(id);
					}
				}
			}
			if (heroes.Count == 0 && data.TryGetProperty("Hero", out JsonElement h) && h.ValueKind == JsonValueKind.Number)
			{
				int id = h.GetInt32();
				if (id >= 0 && id < 4) heroes.Add(id);
			}
			_savedMap = data.TryGetProperty("Map", out JsonElement m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;
			float X(string n) => data.TryGetProperty(n, out JsonElement v) && v.ValueKind == JsonValueKind.Number ? (float)v.GetDouble() : 0f;
			_savedPos = new Vector3(X("X"), X("Y"), X("Z"));
			if (data.TryGetProperty("Known", out JsonElement known)) ApplyKnownJson(known);
			_loadedFromSave = true;
			Hold(heroes);
			_resume = !Game.Hero.Present && _savedMap != ShrineMap;
			if (MyHeroes.Count > 0) Game.Log("fellowship: Host journey continues as " + string.Join(", ", MyHeroes.Select(id => HeroNames[id])) + " from " + (_savedMap ?? "?"));
			else Game.Log("fellowship: Host save loaded without recorded heroes - will recover from party");
		}
	}
}
