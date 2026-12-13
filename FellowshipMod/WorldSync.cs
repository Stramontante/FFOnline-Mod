// Global shared world progress: synchronizes story triggers, secret passages, switches,
// unlocked doors, bosses, and crystal jobs (Group 0 flags) across connected players.

using System;
using System.Collections.Generic;
using OpenFF;
using OpenFF.Events;

namespace Fellowship
{
	public sealed class WorldSync
	{
		private const int FlagMin = 2;
		private const int FlagMax = 949;
		private const int BitCount = FlagMax - FlagMin + 1;
		private const int ByteCount = (BitCount + 7) / 8;

		private const int ChestMin = 1;
		private const int ChestMax = 899;
		private const int ChestBitCount = ChestMax - ChestMin + 1;
		private const int ChestByteCount = (ChestBitCount + 7) / 8;

		private sealed class PendingFlag
		{
			public string Body;
			public DateTime NextSend;
			public int Left;
		}

		private readonly FellowshipService _service;
		private bool _applyingRemote;
		private int _seq;
		private readonly HashSet<string> _seenSeq = new HashSet<string>();
		private readonly Dictionary<(uint Group, uint Index), bool> _lastSent = new Dictionary<(uint, uint), bool>();
		private readonly List<PendingFlag> _pendingSends = new List<PendingFlag>();
		private readonly Dictionary<uint, (bool Value, string Map)> _deferredStoryFlags = new Dictionary<uint, (bool, string)>();
		private DateTime _storyFlushAt = DateTime.MinValue;
		private bool _needsMapReload;
		private DateTime _reloadAt;
		private DateTime _lastReload = DateTime.MinValue;
		private DateTime _lastSnapshotSent = DateTime.MinValue;
		private bool _snapshotDue;
		private DateTime _snapshotDueAt;
		private string _pendingInitGroup0;
		private string _pendingInitGroup1;

		public bool HasPendingInitialSnapshot => _pendingInitGroup0 != null;
		public void ClearPendingInitialSnapshot() { _pendingInitGroup0 = null; _pendingInitGroup1 = null; }

		public WorldSync(FellowshipService service)
		{
			_service = service;
		}

		private static bool ShouldSync(uint group, uint index) =>
			(group == 0u && index >= FlagMin && index <= FlagMax)
			|| (group == 1u && index >= ChestMin && index <= ChestMax);

		private bool IsPlayableField() =>
			Game.Hero != null
			&& Game.Hero.Present
			&& !_service.Journey.Choosing
			&& !string.IsNullOrEmpty(Game.Field.Map)
			&& Game.Field.Map != Journey.ShrineMap;

		private bool CanSyncStoryFlagsNow() =>
			IsPlayableField()
			&& !Game.Battle.InBattle
			&& !_service.Fight.InSharedBattle
			&& !Game.Field.Busy
			&& !Game.Dialogue.IsOpen;

		private bool IsReloadableMap(string map) => !_service.IsOnOverworld && Journey.IsWarpableMap(map);

		private void ScheduleSnapshot(double seconds)
		{
			DateTime at = DateTime.UtcNow.AddSeconds(seconds);
			if (!_snapshotDue || at < _snapshotDueAt)
			{
				_snapshotDue = true;
				_snapshotDueAt = at;
			}
		}

		private void SendFlagOut(uint group, uint index, bool value, string map)
		{
			if (_lastSent.TryGetValue((group, index), out bool prev) && prev == value) return;
			_lastSent[(group, index)] = value;
			string body = "F|" + group + "|" + index + "|" + (value ? "1" : "0") + "|" + (map ?? "") + "|" + _service.Id + "-" + (++_seq);
			_service.Send(body);
			_pendingSends.Add(new PendingFlag
			{
				Body = body,
				NextSend = DateTime.UtcNow.AddMilliseconds(400),
				Left = 2,
			});
			Game.Log("fellowship: flag synced out " + group + "/" + index + " = " + value + " (" + (map ?? "") + ")");
		}

		public void OnGameStart()
		{
			Game.Events.Subscribe<FlagChanged>(e =>
			{
				if (_applyingRemote || !ShouldSync(e.Group, e.Index) || !IsPlayableField()) return;
				string map = Game.Field.Map ?? "";
				if (e.Group == 0u)
				{
					_deferredStoryFlags[e.Index] = (e.Value, map);
					_storyFlushAt = DateTime.UtcNow.AddSeconds(1.0);
					return;
				}
				SendFlagOut(e.Group, e.Index, e.Value, map);
			});

			Game.Events.Subscribe<MapLeaving>(_ => { _needsMapReload = false; });

			Game.Events.Subscribe<MapEntered>(_ =>
			{
				_needsMapReload = false;
				if (IsPlayableField() && _service.Travellers.Count > 0) ScheduleSnapshot(2.0);
			});
		}

		public void OnPeerJoined()
		{
			if (IsPlayableField()) ScheduleSnapshot(1.5);
		}

		public void OnFlagPacket(Traveller from, string[] f)
		{
			// F|group|index|val|map|seq
			if (f.Length < 9) return;
			if (!uint.TryParse(f[4], out uint group) || !uint.TryParse(f[5], out uint index)) return;
			if (!ShouldSync(group, index)) return;
			bool onField = IsPlayableField();
			bool inBattleChest = group == 1u && Game.Battle.InBattle && !Game.Title.IsShowing && !_service.Journey.Choosing;
			if (!onField && !inBattleChest) return;
			if (_seenSeq.Count > 500) _seenSeq.Clear();
			if (!_seenSeq.Add(f[8])) return;
			if (group == 0u && (_service.Fight.HasPendingBossInvite || Game.Battle.InBattle || _service.Fight.InSharedBattle)) return;

			bool val = f[6] == "1";
			string srcMap = f[7] ?? "";

			bool current;
			try { current = Game.Flags.Get(group, index); }
			catch (Exception) { return; }

			if (current == val) return;

			_applyingRemote = true;
			try { Game.Flags.Set(group, index, val); }
			finally { _applyingRemote = false; }
			_lastSent[(group, index)] = val;

			Game.Log("fellowship: flag synced in from " + from.Name + " " + group + "/" + index + " = " + val + " (" + srcMap + ")");

			if (onField && !Game.Battle.InBattle && val && !string.IsNullOrEmpty(srcMap) && srcMap == Game.Field.Map && IsReloadableMap(Game.Field.Map))
			{
				if (group == 1u)
				{
					Game.Screen.Notice(from.Name + " opened a chest.");
					_needsMapReload = true;
					_reloadAt = DateTime.UtcNow.AddSeconds(2.0);
				}
				else
				{
					if (!_needsMapReload) Game.Screen.Notice(from.Name + " triggered an event here - updating map...");
					_needsMapReload = true;
					_reloadAt = DateTime.UtcNow.AddMilliseconds(450);
				}
			}
		}

		public void OnSnapshotPacket(Traveller from, string[] f)
		{
			// FS|<base64_group0>[|<base64_group1>]
			if (f.Length < 5) return;
			if (_service.Journey.Role == SessionRole.Guest && _service.Journey.Choosing)
			{
				_pendingInitGroup0 = f[4];
				_pendingInitGroup1 = f.Length >= 6 ? f[5] : null;
				_service.Journey.OnGuestWorldSnapshotReceived();
				return;
			}
			bool onField = IsPlayableField();
			bool inBattle = Game.Battle.InBattle && !Game.Title.IsShowing && !_service.Journey.Choosing;
			if (!onField && !inBattle) return;

			bool blockStory = !onField || _service.Fight.HasPendingBossInvite || Game.Battle.InBattle || _service.Fight.InSharedBattle;
			int storyApplied = 0;
			int chestApplied = 0;
			bool affectsRoom = false;
			if (!blockStory)
			{
				storyApplied = MergeSnapshotGroup(f[4], 0u, FlagMin, BitCount, ByteCount, 900, out affectsRoom);
			}
			if (f.Length >= 6)
			{
				chestApplied = MergeSnapshotGroup(f[5], 1u, ChestMin, ChestBitCount, ChestByteCount, int.MaxValue, out _);
			}

			int applied = storyApplied + chestApplied;
			if (applied > 0)
			{
				Game.Log("fellowship: synced " + applied + " progress flag(s) from " + from.Name);
				if (onField && !Game.Battle.InBattle)
				{
					Game.Screen.Notice("World progress synced with " + from.Name + " (+" + applied + ").");
					if (from.Map == Game.Field.Map && IsReloadableMap(Game.Field.Map))
					{
						if (affectsRoom)
						{
							_needsMapReload = true;
							_reloadAt = DateTime.UtcNow.AddMilliseconds(600);
						}
						else if (chestApplied > 0)
						{
							_needsMapReload = true;
							_reloadAt = DateTime.UtcNow.AddSeconds(2.0);
						}
					}
				}
			}
		}

		private int MergeSnapshotGroup(string base64, uint group, int minIdx, int bitCount, int expectedBytes, int roomCutoff, out bool affectsRoom)
		{
			affectsRoom = false;
			byte[] bits;
			try { bits = Convert.FromBase64String(base64); }
			catch (Exception) { return 0; }

			if (bits.Length != expectedBytes) return 0;

			int applied = 0;
			for (int bit = 0; bit < bitCount; bit++)
			{
				if ((bits[bit >> 3] & (1 << (bit & 7))) == 0) continue;
				uint idx = (uint)(minIdx + bit);

				bool current;
				try { current = Game.Flags.Get(group, idx); }
				catch (Exception) { continue; }

				if (!current)
				{
					_applyingRemote = true;
					try { Game.Flags.Set(group, idx, true); }
					finally { _applyingRemote = false; }
					_lastSent[(group, idx)] = true;
					applied++;
					if (idx < roomCutoff) affectsRoom = true;
				}
			}
			return applied;
		}

		public void ApplyPendingInitialSnapshot()
		{
			if (_pendingInitGroup0 == null) return;
			int applied = MergeSnapshotGroup(_pendingInitGroup0, 0u, FlagMin, BitCount, ByteCount, 900, out _);
			if (!string.IsNullOrEmpty(_pendingInitGroup1))
			{
				applied += MergeSnapshotGroup(_pendingInitGroup1, 1u, ChestMin, ChestBitCount, ChestByteCount, int.MaxValue, out _);
			}
			ClearPendingInitialSnapshot();
			_needsMapReload = false;
			if (applied > 0) Game.Log("fellowship: applied initial host world snapshot (" + applied + " flags)");
		}

		public void SendSnapshot()
		{
			if (!IsPlayableField()) return;
			SendSnapshotNow();
		}

		public void SendSnapshotNow()
		{
			if (string.IsNullOrEmpty(Game.Field.Map) || Game.Field.Map == Journey.ShrineMap) return;
			byte[] bits0 = EncodeSnapshotGroup(0u, FlagMin, BitCount, ByteCount);
			byte[] bits1 = EncodeSnapshotGroup(1u, ChestMin, ChestBitCount, ChestByteCount);
			_service.Send("FS|" + Convert.ToBase64String(bits0) + "|" + Convert.ToBase64String(bits1));
			_lastSnapshotSent = DateTime.UtcNow;
		}

		private static byte[] EncodeSnapshotGroup(uint group, int minIdx, int bitCount, int byteCount)
		{
			byte[] bits = new byte[byteCount];
			for (int bit = 0; bit < bitCount; bit++)
			{
				try
				{
					if (Game.Flags.Get(group, (uint)(minIdx + bit)))
					{
						bits[bit >> 3] |= (byte)(1 << (bit & 7));
					}
				}
				catch (Exception) { }
			}
			return bits;
		}

		public void OnUpdate()
		{
			DateTime now = DateTime.UtcNow;

			for (int i = _pendingSends.Count - 1; i >= 0; i--)
			{
				PendingFlag p = _pendingSends[i];
				if (now < p.NextSend) continue;
				_service.Send(p.Body);
				p.Left--;
				if (p.Left <= 0) _pendingSends.RemoveAt(i);
				else p.NextSend = now.AddMilliseconds(400);
			}

			if (!CanSyncStoryFlagsNow())
			{
				if (_deferredStoryFlags.Count > 0) _storyFlushAt = now.AddSeconds(1.0);
			}
			else
			{
				if (_deferredStoryFlags.Count > 0 && now >= _storyFlushAt)
				{
					foreach (KeyValuePair<uint, (bool Value, string Map)> kv in _deferredStoryFlags)
					{
						bool finalVal = kv.Value.Value;
						try { finalVal = Game.Flags.Get(0u, kv.Key); }
						catch (Exception) { }
						SendFlagOut(0u, kv.Key, finalVal, kv.Value.Map);
					}
					_deferredStoryFlags.Clear();
				}

				if (_service.Travellers.Count > 0)
				{
					if (_snapshotDue && now >= _snapshotDueAt)
					{
						_snapshotDue = false;
						SendSnapshot();
					}
					else if ((now - _lastSnapshotSent).TotalSeconds >= 10.0)
					{
						SendSnapshot();
					}
				}
			}

			if (_needsMapReload
				&& now >= _reloadAt
				&& (now - _lastReload).TotalSeconds >= 2.0
				&& IsPlayableField()
				&& !_service.IsOnOverworld
				&& IsReloadableMap(Game.Field.Map)
				&& !Game.Field.Busy
				&& !Game.Battle.InBattle
				&& !_service.Fight.HasPendingBossInvite
				&& !_service.Fight.InSharedBattle
				&& !Game.Menus.Showing
				&& Game.Menus.Current == null
				&& !Game.Dialogue.IsOpen)
			{
				_needsMapReload = false;
				_lastReload = now;
				int facing = ((int)Math.Round(Game.Hero.Yaw / 45f) % 8 + 8) % 8;
				Game.Field.Warp(Game.Field.Map, Game.Field.OnGround(Game.Hero.Position), facing);
			}
		}
	}
}
