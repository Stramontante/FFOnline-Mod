// Fighting together: nearby travellers' sub-parties merge into one shared battle.
// Boss fights wait at Round 1 so teammates can enter the room, finish cutscenes, or press F4 to join.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using OpenFF;
using OpenFF.Events;

namespace Fellowship
{
	public sealed class SharedFight
	{
		/// <summary>How near another traveller must stand, in the map's units, to be in the fight.</summary>
		public const float Reach = 60f;

		private sealed class PendingInvite
		{
			public Traveller Host;
			public string Battle;
			public int Formation, Map, Seed;
			public List<int> Heroes;
			public bool IsBoss;
			public string FieldMap;
			public DateTime ReceivedAt;
		}

		private readonly FellowshipService _service;
		private readonly Random _random = new Random();
		private string _battleId;
		private readonly Dictionary<string, Dictionary<int, string>> _records = new Dictionary<string, Dictionary<int, string>>();
		private readonly Dictionary<string, string> _commands = new Dictionary<string, string>();
		private readonly List<int> _added = new List<int>();
		private bool _in;

		private readonly Dictionary<string, List<int>> _pendingPeers = new Dictionary<string, List<int>>();
		private readonly Dictionary<string, List<int>> _confirmedPeers = new Dictionary<string, List<int>>();
		private readonly Dictionary<string, DateTime> _peerAcceptedAt = new Dictionary<string, DateTime>();
		private readonly Dictionary<string, DateTime> _peerNotInBattleSince = new Dictionary<string, DateTime>();
		private Dictionary<int, string> _inviteRecords;
		private string _inviteLine;
		private DateTime _battleStartedAt;
		private DateTime _lastInviteResend;
		private bool _isBossBattle;
		private double _joinTimeoutSeconds = 4.5;
		private readonly Dictionary<(int Round, int Hero), string> _sentCommands = new Dictionary<(int, int), string>();
		private int _latestRound;
		private DateTime _lastCmdResend;
		private DateTime _waitStartedAt;
		private int _lastWaitingHero = -1;
		private PendingInvite _pendingInvite;
		private readonly HashSet<string> _declinedBattles = new HashSet<string>();

		public SharedFight(FellowshipService service)
		{
			_service = service;
		}

		public bool InSharedBattle => _in;
		public bool HasPendingBossInvite => _pendingInvite != null && _pendingInvite.IsBoss;
		public bool LastBattleWasShared { get; private set; }
		public bool LastBattleWasHost { get; private set; }

		public void OnGameStart()
		{
			Game.Events.Subscribe<BattleStarting>(e => { if (!_in) Host(e); });
			Game.Events.Subscribe<BattleEnded>(e => Over());
		}

		private static bool IsBossFormation(int formation)
		{
			if (formation < 0) return false;
			try
			{
				MonsterGroup group = Game.Monsters.Group(formation);
				if (group == null) return false;
				return group.Members.Any(c => Game.Monsters.Find(c.MonsterId)?.Special == true);
			}
			catch (Exception)
			{
				return false;
			}
		}

		private static bool SafeEscapeAllowed()
		{
			try { return Game.Battle.EscapeAllowed; }
			catch (Exception) { return true; }
		}

		/// <summary>The travellers eligible for a fight begun here: normal requires same map/free/Reach; boss invites all free/cutscene peers.</summary>
		private List<Traveller> Companions(bool isBoss)
		{
			string myMap = _service.EffectiveMap;
			if (string.IsNullOrEmpty(myMap) || myMap == Journey.ShrineMap) return new List<Traveller>();
			DateTime now = DateTime.UtcNow;
			if (isBoss)
			{
				return _service.Travellers.Where(t =>
					t.Heroes.Count > 0
					&& !t.Heroes.Any(h => _service.Journey.MyHeroes.Contains(h))
					&& t.State != 1
					&& (now - t.LastHeard).TotalSeconds < 5.0).ToList();
			}
			if (!Game.Hero.Present || (!_service.IsOnOverworld && myMap.StartsWith("b"))) return new List<Traveller>();
			Vector3 me = Game.Hero.Position;
			return _service.Travellers.Where(t =>
				t.Heroes.Count > 0
				&& !t.Heroes.Any(h => _service.Journey.MyHeroes.Contains(h))
				&& t.Map != null
				&& t.Map == myMap
				&& t.Map != Journey.ShrineMap
				&& t.State == 0
				&& (now - t.LastHeard).TotalSeconds < 2.5
				&& Vector3.Distance(new Vector3(t.Position.X, 0, t.Position.Z), new Vector3(me.X, 0, me.Z)) <= Reach).ToList();
		}

		/// <summary>Our battle begins: hook into a pending boss invite if in a parallel cutscene, otherwise host for eligible companions.</summary>
		private void Host(BattleStarting e)
		{
			LastBattleWasShared = false;
			LastBattleWasHost = false;
			Journey journey = _service.Journey;
			string myMap = _service.EffectiveMap;
			if (journey.MyHeroes.Count == 0 || e.Formation < 0 || string.IsNullOrEmpty(myMap) || myMap == Journey.ShrineMap) return;

			if (_pendingInvite != null && _pendingInvite.IsBoss && !_in
				&& (_pendingInvite.Formation == e.Formation || (IsBossFormation(e.Formation) && _pendingInvite.FieldMap == myMap)))
			{
				if (_records.TryGetValue(_pendingInvite.Battle, out Dictionary<int, string> recs) && _pendingInvite.Heroes.All(h => recs.ContainsKey(h)))
				{
					PendingInvite p = _pendingInvite;
					_pendingInvite = null;
					SetupJoinedBattle(p, recs);
					Game.Log("fellowship: hooked cutscene boss battle " + p.Battle + " in place");
					return;
				}
			}

			bool isBoss = IsBossFormation(e.Formation) || Game.Field.Busy || !SafeEscapeAllowed();
			List<Traveller> eligible = Companions(isBoss);
			List<Traveller> company = eligible.Where(t => t.Heroes.All(h => journey.Known[h].Record != null)).ToList();
			if (company.Count == 0)
			{
				if (_service.Travellers.Count > 0)
				{
					Vector3 me = Game.Hero != null && Game.Hero.Present ? Game.Hero.Position : default;
					string details = string.Join("; ", _service.Travellers.Select(t =>
					{
						float dist = Game.Hero != null && Game.Hero.Present
							? Vector3.Distance(new Vector3(t.Position.X, 0, t.Position.Z), new Vector3(me.X, 0, me.Z))
							: -1f;
						return t.Name + "[map=" + (t.Map ?? "") + ", state=" + t.State + ", heroes=" + t.Heroes.Count + ", dist=" + dist.ToString("0.0", CultureInfo.InvariantCulture) + ", missingRec=" + t.Heroes.Count(h => journey.Known[h].Record == null) + "]";
					}));
					Game.Log("fellowship: " + (isBoss ? "boss " : "") + "battle skipped invite (formation=" + e.Formation + ", myMap=" + myMap + ", overworld=" + _service.IsOnOverworld + ", myHeroes=" + journey.MyHeroes.Count + ", eligible=" + eligible.Count + "): " + details);
				}
				return;
			}

			_battleId = _service.Id + "-" + DateTime.UtcNow.Ticks.ToString("x", CultureInfo.InvariantCulture);
			int seed = _random.Next(1, int.MaxValue);
			Dictionary<int, string> records = new Dictionary<int, string>();
			foreach (int h in journey.MyHeroes)
			{
				string r = Game.Party.Export(h);
				if (r != null) records[h] = r;
			}

			_pendingPeers.Clear();
			_confirmedPeers.Clear();
			_peerAcceptedAt.Clear();
			_peerNotInBattleSince.Clear();
			_sentCommands.Clear();
			_latestRound = 0;

			Game.Party.Restrict(null);
			foreach (Traveller t in company)
			{
				List<int> peerHeroes = new List<int>();
				foreach (int h in t.Heroes)
				{
					if (records.ContainsKey(h) || records.Count >= 4) continue;
					string record = journey.Known[h].Record;
					if (record == null || !Game.Party.Import(h, record) || !Game.Party.AddMember(h)) continue;
					records[h] = record;
					_added.Add(h);
					peerHeroes.Add(h);
				}
				if (peerHeroes.Count > 0) _pendingPeers[t.Id] = peerHeroes;
			}

			if (_added.Count == 0)
			{
				_pendingPeers.Clear();
				_battleId = null;
				Game.Party.Restrict(journey.MyHeroes);
				return;
			}

			_isBossBattle = isBoss;
			_joinTimeoutSeconds = isBoss ? 60.0 : 4.5;

			List<int> order = records.Keys.OrderBy(h => h).ToList();
			Game.Party.Restrict(order);
			Game.Party.Arrange(order);
			LastBattleWasShared = true;
			LastBattleWasHost = true;
			Begin(seed, _added, order);

			_inviteRecords = records;
			string fieldMap = (_service.EffectiveMap ?? "").Replace('|', ' ');
			_inviteLine = "B|" + _battleId + "|" + e.Formation + "|" + e.BattleMap + "|" + seed + "|" + string.Join(",", order) + "|" + string.Join(",", journey.MyHeroes) + "|" + (isBoss ? "1" : "0") + "|" + fieldMap;
			_battleStartedAt = DateTime.UtcNow;
			_lastInviteResend = _battleStartedAt;

			foreach (KeyValuePair<int, string> r in _inviteRecords) _service.Send("BR|" + _battleId + "|" + r.Key + "|" + r.Value);
			_service.Send(_inviteLine);
			Game.Screen.Notice(isBoss
				? "Boss battle! Waiting for " + string.Join(", ", company.Select(t => t.Name)) + " to join..."
				: string.Join(", ", company.Select(t => t.Name)) + (company.Count == 1 ? " joins" : " join") + " the fight!");
			Game.Log("fellowship: hosting " + (isBoss ? "boss " : "") + "battle " + _battleId + " - formation " + e.Formation + ", seed " + seed + ", with " + string.Join(", ", _added.Select(h => Journey.HeroNames[h])));
		}

		/// <summary>A record for a battle to come (BR).</summary>
		public void RecordFor(string battle, int hero, string record)
		{
			if (!_records.TryGetValue(battle, out Dictionary<int, string> r)) _records[battle] = r = new Dictionary<int, string>();
			r[hero] = record;
			if (_records.Count > 8) foreach (string old in _records.Keys.Where(k => k != battle).Take(_records.Count - 8).ToList()) _records.Remove(old);
			if (_pendingInvite != null && _pendingInvite.Battle == battle) TryJoinPending(false);
		}

		/// <summary>Another traveller's battle begins with our sub-party in it (B): buffer and join once ready.</summary>
		public void Join(Traveller host, string[] f)
		{
			// B|battle|formation|map|seed|heroes|hostHeroes[|isBoss|fieldMap]
			if (f.Length < 10) return;
			Journey journey = _service.Journey;
			string battle = f[4];
			int formation = int.Parse(f[5]), map = int.Parse(f[6]), seed = int.Parse(f[7]);
			List<int> heroes = f[8].Split(',').Select(int.Parse).ToList();
			bool isBoss = (f.Length > 10 && f[10] == "1") || IsBossFormation(formation);
			string fieldMap = f.Length > 11 ? f[11] : "";

			if (_in && battle == _battleId)
			{
				_service.Send("BA|" + battle);
				return;
			}
			if (_declinedBattles.Contains(battle))
			{
				_service.Send("BD|" + battle + "|busy");
				return;
			}
			if (journey.MyHeroes.Count == 0 || !journey.MyHeroes.Any(h => heroes.Contains(h))) return;
			if (_in || Game.Battle.InBattle)
			{
				_declinedBattles.Add(battle);
				_service.Send("BD|" + battle + "|in_battle");
				Game.Log("fellowship: " + host.Name + "'s battle begins, but we are in one");
				return;
			}
			if (!isBoss && (Game.Field.Busy || Game.Menus.Showing || Game.Menus.Current != null || Game.Dialogue.IsOpen || journey.Choosing))
			{
				_declinedBattles.Add(battle);
				_service.Send("BD|" + battle + "|busy");
				Game.Screen.Notice(host.Name + " fights - but you are busy; they fight on without you.");
				return;
			}

			if (_pendingInvite != null && _pendingInvite.Battle == battle)
			{
				_pendingInvite.ReceivedAt = DateTime.UtcNow;
			}
			else
			{
				_pendingInvite = new PendingInvite
				{
					Host = host,
					Battle = battle,
					Formation = formation,
					Map = map,
					Seed = seed,
					Heroes = heroes,
					IsBoss = isBoss,
					FieldMap = fieldMap,
					ReceivedAt = DateTime.UtcNow,
				};
			}
			TryJoinPending(false);
		}

		private void TryJoinPending(bool forceNow)
		{
			PendingInvite p = _pendingInvite;
			if (p == null) return;
			if ((DateTime.UtcNow - p.ReceivedAt).TotalSeconds > 4.0)
			{
				_pendingInvite = null;
				return;
			}
			if (!_records.TryGetValue(p.Battle, out Dictionary<int, string> records) || p.Heroes.Any(h => !records.ContainsKey(h)))
			{
				return;
			}

			Journey journey = _service.Journey;
			if (_in || Game.Battle.InBattle)
			{
				_pendingInvite = null;
				_declinedBattles.Add(p.Battle);
				_service.Send("BD|" + p.Battle + "|in_battle");
				return;
			}

			bool free = Game.Hero != null
				&& Game.Hero.Present
				&& !Game.Field.Busy
				&& !Game.Menus.Showing
				&& Game.Menus.Current == null
				&& !Game.Dialogue.IsOpen
				&& !journey.Choosing;

			if (!free)
			{
				if (!p.IsBoss)
				{
					_pendingInvite = null;
					_declinedBattles.Add(p.Battle);
					_service.Send("BD|" + p.Battle + "|busy");
					Game.Screen.Notice(p.Host.Name + " fights - but you are busy; they fight on without you.");
				}
				return;
			}

			if (p.IsBoss && !forceNow)
			{
				if (string.IsNullOrEmpty(p.FieldMap) || _service.EffectiveMap != p.FieldMap) return;
			}

			_pendingInvite = null;
			SetupJoinedBattle(p, records);
			Game.Battle.Start(p.Formation, p.Map);
		}

		private void SetupJoinedBattle(PendingInvite p, Dictionary<int, string> records)
		{
			Journey journey = _service.Journey;
			_pendingPeers.Clear();
			_confirmedPeers.Clear();
			_peerAcceptedAt.Clear();
			_peerNotInBattleSince.Clear();
			_sentCommands.Clear();
			_latestRound = 0;
			_inviteRecords = null;
			_inviteLine = null;

			_battleId = p.Battle;
			_isBossBattle = p.IsBoss;
			_joinTimeoutSeconds = p.IsBoss ? 60.0 : 4.5;

			Game.Party.Restrict(null);
			foreach (int h in p.Heroes)
			{
				Game.Party.Import(h, records[h]);
				if (!journey.MyHeroes.Contains(h) && Game.Party.AddMember(h)) _added.Add(h);
			}
			Game.Party.Restrict(p.Heroes);
			Game.Party.Arrange(p.Heroes);

			DateTime now = DateTime.UtcNow;
			List<int> remote = p.Heroes.Where(h => !journey.MyHeroes.Contains(h)).ToList();
			foreach (int h in remote)
			{
				Traveller owner = _service.Travellers.FirstOrDefault(x => x.Heroes.Contains(h)) ?? p.Host;
				if (!_confirmedPeers.TryGetValue(owner.Id, out List<int> list))
				{
					list = new List<int>();
					_confirmedPeers[owner.Id] = list;
				}
				if (!list.Contains(h)) list.Add(h);
				_peerAcceptedAt[owner.Id] = now;
			}

			LastBattleWasShared = true;
			LastBattleWasHost = false;
			Begin(p.Seed, remote, p.Heroes);
			_battleStartedAt = now;
			_service.Send("BA|" + p.Battle);
			Game.Screen.Notice("You join " + p.Host.Name + "'s fight!");
			Game.Log("fellowship: joining " + (p.IsBoss ? "boss " : "") + "battle " + p.Battle + " - formation " + p.Formation + ", seed " + p.Seed);
		}

		public void Accepted(Traveller peer, string[] f)
		{
			if (!_in || f.Length < 5 || f[4] != _battleId) return;
			if (_pendingPeers.TryGetValue(peer.Id, out List<int> hs))
			{
				_pendingPeers.Remove(peer.Id);
				_confirmedPeers[peer.Id] = hs;
				_peerAcceptedAt[peer.Id] = DateTime.UtcNow;
				Game.Log("fellowship: " + peer.Name + " accepted battle " + _battleId);
			}
		}

		public void Declined(Traveller peer, string[] f)
		{
			if (!_in || f.Length < 5 || f[4] != _battleId) return;
			string reason = f.Length > 5 ? f[5] : "busy";
			TakeOverPeer(peer.Id, reason == "in_battle" ? "already in another battle" : "busy");
		}

		public void PeerFinished(Traveller peer, string[] f)
		{
			if (f.Length < 5) return;
			if (_pendingInvite != null && f[4] == _pendingInvite.Battle)
			{
				_pendingInvite = null;
				return;
			}
			if (!_in || f[4] != _battleId) return;
			TakeOverPeer(peer.Id, "left the battle");
		}

		private void Begin(int seed, List<int> remote, List<int> all)
		{
			_in = true;
			_lastWaitingHero = -1;
			string battle = _battleId;
			Game.Battle.Shared = new SharedBattle
			{
				Seed = seed,
				RemoteHeroes = new HashSet<int>(remote),
				RemoteCommand = (round, hero) => _commands.TryGetValue(battle + "/" + round + "/" + hero, out string c) ? c : null,
				LocalCommand = (round, hero, text) =>
				{
					string msg = "BC|" + battle + "|" + round + "|" + hero + "|" + text;
					_sentCommands[(round, hero)] = msg;
					_latestRound = Math.Max(_latestRound, round);
					_lastCmdResend = DateTime.UtcNow;
					_service.Send(msg);
				},
				HeroName = hero => Journey.HeroNames[hero],
			};
		}

		/// <summary>A hero's command for a round of the battle under way (BC).</summary>
		public void Command(string[] f)
		{
			if (f.Length < 8) return;
			_commands[f[4] + "/" + f[5] + "/" + f[6]] = string.Join("|", f.Skip(7));
		}

		public void OnUpdate()
		{
			DateTime now = DateTime.UtcNow;
			if (_pendingInvite != null)
			{
				if ((now - _pendingInvite.ReceivedAt).TotalSeconds > 4.0)
				{
					_pendingInvite = null;
				}
				else if (_pendingInvite.IsBoss)
				{
					if (Game.Input.KeyPressed("F4")) TryJoinPending(true);
					else TryJoinPending(false);
				}
			}
			if (!_in) return;

			if (_pendingPeers.Count > 0)
			{
				if ((now - _battleStartedAt).TotalSeconds > _joinTimeoutSeconds)
				{
					foreach (string peerId in _pendingPeers.Keys.ToList())
					{
						TakeOverPeer(peerId, "did not join in time");
					}
				}
				else if (_inviteRecords != null && _inviteLine != null && (now - _lastInviteResend).TotalSeconds >= 0.5)
				{
					foreach (KeyValuePair<int, string> r in _inviteRecords) _service.Send("BR|" + _battleId + "|" + r.Key + "|" + r.Value);
					_service.Send(_inviteLine);
					_lastInviteResend = now;
				}
			}

			if (Game.Battle.InBattle && _latestRound > 0 && (now - _lastCmdResend).TotalSeconds >= 0.8)
			{
				foreach (KeyValuePair<(int Round, int Hero), string> kv in _sentCommands)
				{
					if (kv.Key.Round == _latestRound) _service.Send(kv.Value);
				}
				_lastCmdResend = now;
			}

			if (Game.Battle.InBattle)
			{
				foreach (string peerId in _confirmedPeers.Keys.ToList())
				{
					DateTime acceptedAt = _peerAcceptedAt.TryGetValue(peerId, out DateTime acc) ? acc : _battleStartedAt;
					if ((now - acceptedAt).TotalSeconds <= 4.5) continue;

					Traveller t = _service.Travellers.FirstOrDefault(x => x.Id == peerId);
					if (t == null)
					{
						TakeOverPeer(peerId, "disconnected");
						continue;
					}
					if (t.State != 1)
					{
						if (!_peerNotInBattleSince.TryGetValue(peerId, out DateTime since))
						{
							_peerNotInBattleSince[peerId] = now;
						}
						else if ((now - since).TotalSeconds > 4.0)
						{
							TakeOverPeer(peerId, "not in this battle");
						}
					}
					else
					{
						_peerNotInBattleSince.Remove(peerId);
					}
				}
			}

			SharedBattle shared = Game.Battle.Shared;
			int waiting = Game.Battle.InBattle && shared != null ? shared.WaitingFor : -1;
			if (waiting != _lastWaitingHero)
			{
				_lastWaitingHero = waiting;
				_waitStartedAt = now;
			}
			if (waiting >= 0 && Game.Input.KeyPressed("F10"))
			{
				TakeOverHero(waiting, "manual takeover");
			}
		}

		private void TakeOverPeer(string peerId, string reason)
		{
			List<int> heroes = new List<int>();
			if (_pendingPeers.TryGetValue(peerId, out List<int> pending))
			{
				heroes.AddRange(pending);
				_pendingPeers.Remove(peerId);
			}
			if (_confirmedPeers.TryGetValue(peerId, out List<int> confirmed))
			{
				foreach (int h in confirmed) if (!heroes.Contains(h)) heroes.Add(h);
				_confirmedPeers.Remove(peerId);
			}
			_peerAcceptedAt.Remove(peerId);
			_peerNotInBattleSince.Remove(peerId);

			Traveller peer = _service.Travellers.FirstOrDefault(x => x.Id == peerId);
			if (heroes.Count == 0 && peer != null)
			{
				foreach (int h in peer.Heroes)
				{
					if (!_service.Journey.MyHeroes.Contains(h) && !heroes.Contains(h)) heroes.Add(h);
				}
			}

			string who = peer?.Name ?? (heroes.Count > 0 ? string.Join(", ", heroes.Select(h => Journey.HeroNames[h])) : "peer");
			ReleaseRemoteHeroes(heroes, who, reason);
		}

		private void TakeOverHero(int hero, string reason)
		{
			string peerId = _pendingPeers.FirstOrDefault(kv => kv.Value.Contains(hero)).Key
				?? _confirmedPeers.FirstOrDefault(kv => kv.Value.Contains(hero)).Key
				?? _service.Travellers.FirstOrDefault(t => t.Heroes.Contains(hero))?.Id;
			if (peerId != null)
			{
				TakeOverPeer(peerId, reason);
				return;
			}
			ReleaseRemoteHeroes(new[] { hero }, Journey.HeroNames[hero], reason);
		}

		private void ReleaseRemoteHeroes(IEnumerable<int> heroes, string who, string reason)
		{
			SharedBattle shared = Game.Battle.Shared;
			if (shared == null) return;
			List<int> removed = new List<int>();
			foreach (int h in heroes)
			{
				if (shared.RemoteHeroes.Remove(h)) removed.Add(h);
			}
			if (removed.Count == 0) return;

			if (shared.WaitingFor >= 0 && removed.Contains(shared.WaitingFor))
			{
				shared.WaitingFor = -1;
				_lastWaitingHero = -1;
			}

			string names = string.Join(" & ", removed.Select(h => Journey.HeroNames[h]));
			Game.Log("fellowship: taking local control of " + names + " (" + who + " " + reason + ")");
			Game.Screen.Notice(who + " (" + reason + ") - you control " + names + " for this fight.");
		}

		/// <summary>The fight is over: the others' heroes leave our party, ours is held to our sub-party again.</summary>
		private void Over()
		{
			if (!_in) return;
			_in = false;
			if (!string.IsNullOrEmpty(_battleId)) _service.Send("BF|" + _battleId);
			foreach (int h in _added) Game.Party.RemoveMember(h);
			_added.Clear();
			if (_service.Journey.MyHeroes.Count > 0)
			{
				Game.Party.Arrange(_service.Journey.MyHeroes);
				Game.Party.Restrict(_service.Journey.MyHeroes);
			}
			Game.Battle.Shared = null;
			_commands.Clear();
			_pendingPeers.Clear();
			_confirmedPeers.Clear();
			_peerAcceptedAt.Clear();
			_peerNotInBattleSince.Clear();
			_sentCommands.Clear();
			_inviteRecords = null;
			_inviteLine = null;
			_latestRound = 0;
			_lastWaitingHero = -1;
			_isBossBattle = false;
			_joinTimeoutSeconds = 4.5;
			Game.Log("fellowship: the shared battle " + _battleId + " is over");
			_battleId = null;
			_service.SendRecordsNow();
		}

		/// <summary>Draws boss rendezvous prompt on field, or "Waiting for ..." banner in battle.</summary>
		public void Draw()
		{
			if (!_in && !Game.Battle.InBattle && _pendingInvite != null && _pendingInvite.IsBoss)
			{
				bool busy = Game.Field.Busy || Game.Menus.Showing || Game.Menus.Current != null || Game.Dialogue.IsOpen;
				string msg = busy
					? _pendingInvite.Host.Name + " waits at Boss! Finish up to join"
					: _pendingInvite.Host.Name + " waits at Boss! Enter room or press F4 to join";
				Game.Draw.Banner(msg);
				return;
			}

			SharedBattle shared = Game.Battle.Shared;
			if (!_in || shared == null || !Game.Battle.InBattle || shared.WaitingFor < 0) return;
			int hero = shared.WaitingFor;
			Traveller player = _service.Travellers.FirstOrDefault(t => t.Heroes.Contains(hero));
			string who = player != null && player.Name != Journey.HeroNames[hero] ? player.Name + " (" + Journey.HeroNames[hero] + ")" : Journey.HeroNames[hero];
			int dots = (int)(Game.Time.Frame / 24 % 4);
			string dotsStr = new string('.', dots) + new string(' ', 3 - dots);
			if (_isBossBattle && _pendingPeers.Count > 0)
			{
				Game.Draw.Banner("Waiting for " + who + " to join boss" + dotsStr + "  (F10: fight solo)");
				return;
			}
			string hint = (DateTime.UtcNow - _waitStartedAt).TotalSeconds >= 3.0 ? "  (F10: take control)" : "";
			Game.Draw.Banner("Waiting for " + who + dotsStr + hint);
		}
	}
}
