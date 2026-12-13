// Global shared world progress: synchronizes story triggers, secret passages, switches,
// unlocked doors, bosses, and crystal jobs (Group 0 flags) across connected players.

using System;
using System.Collections.Generic;
using System.Globalization;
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
		private readonly Dictionary<int, Npc> _hookedRows = new Dictionary<int, Npc>();
		private readonly HashSet<int> _openedRows = new HashSet<int>();
		private int _lastInteractedRow = -1;
		private string _lastInteractedMap = "";
		private DateTime _lastInteractedAt = DateTime.MinValue;
		private DateTime _lastHookScan = DateTime.MinValue;
		private DateTime _ignoreChestSnapshotsUntil = DateTime.MinValue;
		private static readonly bool TestChestResetEnabled = Environment.GetEnvironmentVariable("FELLOWSHIP_TEST_RESET_CHESTS") == "1";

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

		private void ResetMapChestTracking()
		{
			_hookedRows.Clear();
			_openedRows.Clear();
			_lastInteractedRow = -1;
			_lastInteractedMap = "";
			_lastInteractedAt = DateTime.MinValue;
			_lastHookScan = DateTime.MinValue;
		}

		private void HookMapRows()
		{
			if (!IsPlayableField()) return;
			for (int i = 0; i < 128; i++)
			{
				if (_hookedRows.ContainsKey(i)) continue;
				Npc npc;
				try
				{
					npc = Game.Npcs.ByRow(i);
					if (npc == null || !npc.Alive || npc.Owner != null) continue;
				}
				catch (Exception) { continue; }

				int row = i;
				npc.Interacted += _ =>
				{
					_lastInteractedRow = row;
					_lastInteractedMap = Game.Field.Map ?? "";
					_lastInteractedAt = DateTime.UtcNow;
				};
				_hookedRows[row] = npc;
			}
		}

		private void SendFlagOut(uint group, uint index, bool value, string map)
		{
			if (_lastSent.TryGetValue((group, index), out bool prev) && prev == value) return;
			_lastSent[(group, index)] = value;
			string body = "F|" + group + "|" + index + "|" + (value ? "1" : "0") + "|" + (map ?? "") + "|" + _service.Id + "-" + (++_seq);
			if (group == 1u && value && Game.Hero != null && Game.Hero.Present)
			{
				Vector3 pos = Game.Hero.Position;
				int chestRow = -1;
				if (_lastInteractedRow >= 0 && _lastInteractedMap == (map ?? "") && (DateTime.UtcNow - _lastInteractedAt).TotalSeconds <= 2.5)
				{
					try
					{
						Npc hit = Game.Npcs.ByRow(_lastInteractedRow);
						if (hit != null && hit.Alive && hit.Owner == null
							&& Math.Abs(hit.Position.Y - pos.Y) <= 18f
							&& NearHoriz(hit.Position, pos, 26f))
						{
							chestRow = _lastInteractedRow;
							_openedRows.Add(chestRow);
						}
					}
					catch (Exception) { }
				}
				body += "|" + pos.X.ToString("F1", CultureInfo.InvariantCulture)
					+ "|" + pos.Y.ToString("F1", CultureInfo.InvariantCulture)
					+ "|" + pos.Z.ToString("F1", CultureInfo.InvariantCulture)
					+ "|" + Game.Hero.Yaw.ToString("F1", CultureInfo.InvariantCulture)
					+ "|" + chestRow;
			}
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

			Game.Events.Subscribe<MapLeaving>(_ =>
			{
				_needsMapReload = false;
				ResetMapChestTracking();
			});

			Game.Events.Subscribe<MapEntered>(_ =>
			{
				_needsMapReload = false;
				ResetMapChestTracking();
				if (IsPlayableField())
				{
					HookMapRows();
					if (_service.Travellers.Count > 0) ScheduleSnapshot(2.0);
				}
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

			if (onField && !Game.Battle.InBattle && val && !string.IsNullOrEmpty(srcMap) && srcMap == Game.Field.Map)
			{
				if (group == 1u)
				{
					Game.Screen.Notice(from.Name + " opened a chest.");
					if (f.Length >= 13
						&& float.TryParse(f[9], NumberStyles.Float, CultureInfo.InvariantCulture, out float hx)
						&& float.TryParse(f[10], NumberStyles.Float, CultureInfo.InvariantCulture, out float hy)
						&& float.TryParse(f[11], NumberStyles.Float, CultureInfo.InvariantCulture, out float hz)
						&& float.TryParse(f[12], NumberStyles.Float, CultureInfo.InvariantCulture, out float hyaw))
					{
						int chestRow = (f.Length >= 14 && int.TryParse(f[13], out int parsedRow)) ? parsedRow : -1;
						OpenNearbyChestInPlace(hx, hy, hz, hyaw, chestRow);
					}
				}
				else if (IsReloadableMap(Game.Field.Map))
				{
					if (!_needsMapReload) Game.Screen.Notice(from.Name + " triggered an event here - updating map...");
					_needsMapReload = true;
					_reloadAt = DateTime.UtcNow.AddMilliseconds(450);
				}
			}
		}

		private static bool NearHoriz(Vector3 a, Vector3 b, float radius)
		{
			float dx = a.X - b.X, dz = a.Z - b.Z;
			return dx * dx + dz * dz <= radius * radius;
		}

		private bool IsCandidateChest(Npc npc, Vector3 p, float hx, float hy, float hz)
		{
			if (npc == null || !npc.Alive || npc.Owner != null || npc.Hidden || npc.Alpha < 50 || npc.Moving) return false;
			if (Game.Hero != null && Game.Hero.Present && NearHoriz(p, Game.Hero.Position, 2.5f)) return false;
			foreach (Traveller t in _service.Travellers)
			{
				if (t.Figure != null && t.Figure.Alive && NearHoriz(p, t.Figure.Position, 2.5f)) return false;
			}
			if (Math.Abs(p.Y - hy) > 18f) return false;
			return NearHoriz(p, new Vector3(hx, hy, hz), 26f);
		}

		private void OpenNearbyChestInPlace(float hx, float hy, float hz, float hyaw, int chestRow)
		{
			Npc target = null;
			int targetRow = -1;
			bool exactMatch = false;

			if (chestRow >= 0 && !_openedRows.Contains(chestRow))
			{
				try
				{
					Npc direct = Game.Npcs.ByRow(chestRow);
					if (direct != null && IsCandidateChest(direct, direct.Position, hx, hy, hz))
					{
						target = direct;
						targetRow = chestRow;
						exactMatch = true;
					}
				}
				catch (Exception) { }
			}

			if (target == null)
			{
				Vector3 fwdDir = Vector3.FromYaw(hyaw);
				float fwdX = fwdDir.X;
				float fwdZ = fwdDir.Z;
				float bestScore = float.MaxValue;

				for (int i = 0; i < 128; i++)
				{
					if (_openedRows.Contains(i)) continue;
					Npc npc;
					Vector3 p;
					try
					{
						npc = Game.Npcs.ByRow(i);
						if (npc == null) continue;
						p = npc.Position;
						if (!IsCandidateChest(npc, p, hx, hy, hz)) continue;
					}
					catch (Exception) { continue; }

					float dx = p.X - hx, dz = p.Z - hz;
					float dist = (float)Math.Sqrt(dx * dx + dz * dz);
					if (dist < 0.5f || dist > 22f) continue;

					float fwd = dx * fwdX + dz * fwdZ;
					if (fwd <= 0.5f) continue;

					float lat = Math.Abs(dx * fwdZ - dz * fwdX);
					float score = lat * 2.5f + Math.Abs(fwd - 8f) + dist * 0.25f;
					if (score < bestScore)
					{
						bestScore = score;
						target = npc;
						targetRow = i;
					}
				}
			}

			if (target == null) return;
			try
			{
				_openedRows.Add(targetRow);
				target.OwnChest();
				target.PlayMotion(1002);
				Game.Log("fellowship: opened nearby chest in-place ("
					+ (exactMatch ? "exact row " : "fallback row ") + targetRow + ") at ("
					+ target.Position.X.ToString("F1", CultureInfo.InvariantCulture) + ", "
					+ target.Position.Z.ToString("F1", CultureInfo.InvariantCulture) + ")");
			}
			catch (Exception) { }
		}

		public void ResetAllChestsLocal(bool broadcast)
		{
			if (!TestChestResetEnabled
				|| !IsPlayableField()
				|| Game.Battle.InBattle
				|| Game.Field.Busy
				|| Game.Menus.Showing
				|| Game.Menus.Current != null
				|| Game.Dialogue.IsOpen) return;

			_applyingRemote = true;
			try
			{
				for (uint idx = ChestMin; idx <= ChestMax; idx++)
				{
					try
					{
						if (Game.Flags.Get(1u, idx)) Game.Flags.Set(1u, idx, false);
					}
					catch (Exception) { }
					_lastSent.Remove((1u, idx));
				}
			}
			finally { _applyingRemote = false; }

			_openedRows.Clear();
			_pendingSends.RemoveAll(p => p.Body.StartsWith("F|1|", StringComparison.Ordinal));
			_lastSnapshotSent = DateTime.UtcNow;
			_snapshotDue = false;
			_ignoreChestSnapshotsUntil = DateTime.UtcNow.AddSeconds(3.0);

			if (broadcast)
			{
				string body = "RC|" + _service.Id + "-" + (++_seq);
				_service.Send(body);
				_pendingSends.Add(new PendingFlag
				{
					Body = body,
					NextSend = DateTime.UtcNow.AddMilliseconds(300),
					Left = 2,
				});
			}

			if (IsReloadableMap(Game.Field.Map))
			{
				_needsMapReload = true;
				_reloadAt = DateTime.UtcNow.AddMilliseconds(250);
				_lastReload = DateTime.MinValue;
			}

			Game.Screen.Notice("TEST: Chests reset - reloading room...");
			Game.Log("fellowship: TEST chest reset executed");
		}

		public void OnResetChestsPacket(Traveller from, string[] f)
		{
			// RC|seq
			if (!TestChestResetEnabled || f.Length < 5 || !IsPlayableField()) return;
			if (_seenSeq.Count > 500) _seenSeq.Clear();
			if (!_seenSeq.Add(f[4])) return;
			ResetAllChestsLocal(false);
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
			int applied = 0;
			bool affectsRoom = false;
			if (!blockStory)
			{
				applied += MergeSnapshotGroup(f[4], 0u, FlagMin, BitCount, ByteCount, 900, out affectsRoom);
			}
			if (f.Length >= 6 && DateTime.UtcNow >= _ignoreChestSnapshotsUntil)
			{
				applied += MergeSnapshotGroup(f[5], 1u, ChestMin, ChestBitCount, ChestByteCount, int.MaxValue, out _);
			}

			if (applied > 0)
			{
				Game.Log("fellowship: synced " + applied + " progress flag(s) from " + from.Name);
				if (onField && !Game.Battle.InBattle)
				{
					Game.Screen.Notice("World progress synced with " + from.Name + " (+" + applied + ").");
					if (affectsRoom && from.Map == Game.Field.Map && IsReloadableMap(Game.Field.Map))
					{
						_needsMapReload = true;
						_reloadAt = DateTime.UtcNow.AddMilliseconds(600);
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

			if (IsPlayableField() && (now - _lastHookScan).TotalSeconds >= 1.0)
			{
				_lastHookScan = now;
				HookMapRows();
			}

			if (TestChestResetEnabled
				&& Game.Input.KeyPressed("F10")
				&& IsPlayableField()
				&& !Game.Battle.InBattle
				&& !Game.Field.Busy
				&& !Game.Menus.Showing
				&& Game.Menus.Current == null
				&& !Game.Dialogue.IsOpen)
			{
				ResetAllChestsLocal(true);
			}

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
				Game.Field.Warp(Game.Field.Map, Game.Hero.Position, facing);
			}
		}
	}
}
