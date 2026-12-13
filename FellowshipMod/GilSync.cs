// Shared Gil Treasury (Host-authoritative):
// Host owns the party's single Gil total and broadcasts updates (GL|).
// Guests report local Gil changes (shop, inn, chests, solo battles) as reliable deltas (GD| -> GA|).
// Shared battles only count Gil once (from the battle host) so 4 players never multiply Gil by 4.

using System;
using System.Collections.Generic;
using System.Globalization;
using OpenFF;

namespace Fellowship
{
	public sealed class GilSync
	{
		private sealed class PendingDelta
		{
			public string Seq;
			public int Delta;
			public DateTime NextSend;
			public int Left;
		}

		private readonly FellowshipService _service;
		private bool _initialized;
		private int _sharedGil;
		private int _lastObservedGil;
		private bool _inBattle;
		private int _gilBeforeBattle;
		private int _version;
		private int _seq;
		private DateTime _lastBroadcast = DateTime.MinValue;
		private DateTime _suppressApplyUntil = DateTime.MinValue;

		private readonly List<PendingDelta> _pendingDeltas = new List<PendingDelta>();
		private readonly HashSet<string> _seenSeq = new HashSet<string>();

		public GilSync(FellowshipService service)
		{
			_service = service;
		}

		public int CurrentGil => _initialized ? _sharedGil : Math.Max(0, Game.Party.Gil);

		public void Reset()
		{
			_initialized = false;
			_sharedGil = 0;
			_lastObservedGil = 0;
			_inBattle = false;
			_gilBeforeBattle = 0;
			_version = 0;
			_lastBroadcast = DateTime.MinValue;
			_suppressApplyUntil = DateTime.MinValue;
			_pendingDeltas.Clear();
			_seenSeq.Clear();
		}

		public void InitFromHost(int gil)
		{
			gil = Math.Max(0, gil);
			Game.Party.Gil = gil;
			_sharedGil = gil;
			_lastObservedGil = gil;
			_gilBeforeBattle = gil;
			_initialized = true;
			_inBattle = false;
			_pendingDeltas.Clear();
			_suppressApplyUntil = DateTime.MinValue;
		}

		public void OnUpdate()
		{
			if (Game.Title.IsShowing
				|| _service.Journey == null
				|| _service.Journey.Choosing
				|| _service.Journey.Role == SessionRole.None
				|| _service.Journey.MyHeroes.Count == 0)
			{
				return;
			}

			bool isHost = _service.Journey.Role == SessionRole.Host;
			DateTime now = DateTime.UtcNow;

			if (!_initialized)
			{
				if (!isHost) return;
				_sharedGil = Math.Max(0, Game.Party.Gil);
				_lastObservedGil = _sharedGil;
				_gilBeforeBattle = _sharedGil;
				_inBattle = Game.Battle.InBattle;
				_initialized = true;
				BroadcastGil();
			}

			bool nowInBattle = Game.Battle.InBattle;
			if (nowInBattle && !_inBattle)
			{
				_inBattle = true;
				_gilBeforeBattle = isHost ? Math.Max(0, Game.Party.Gil) : _lastObservedGil;
			}
			else if (!nowInBattle && _inBattle)
			{
				_inBattle = false;
				if (_service.Fight.LastBattleWasShared && !_service.Fight.LastBattleWasHost)
				{
					// Joiners discard duplicate local battle Gil; the battle host reports the single shared reward.
					Game.Party.Gil = _sharedGil;
					_lastObservedGil = _sharedGil;
				}
				else
				{
					int current = Math.Max(0, Game.Party.Gil);
					int delta = current - _gilBeforeBattle;
					if (isHost)
					{
						_sharedGil = current;
						_lastObservedGil = current;
						if (delta != 0) BroadcastGil();
					}
					else
					{
						_lastObservedGil = current;
						if (delta != 0) EnqueueDelta(delta, now);
					}
				}
			}

			if (!nowInBattle)
			{
				int current = Math.Max(0, Game.Party.Gil);
				int delta = current - _lastObservedGil;
				if (delta != 0)
				{
					if (isHost)
					{
						_sharedGil = current;
						_lastObservedGil = current;
						BroadcastGil();
					}
					else
					{
						_lastObservedGil = current;
						EnqueueDelta(delta, now);
					}
				}
			}

			if (isHost)
			{
				if (_service.Travellers.Count > 0 && (now - _lastBroadcast).TotalSeconds >= 3.0)
				{
					BroadcastGil();
				}
			}
			else
			{
				for (int i = _pendingDeltas.Count - 1; i >= 0; i--)
				{
					PendingDelta p = _pendingDeltas[i];
					if (now < p.NextSend) continue;
					if (p.Left <= 0)
					{
						_pendingDeltas.RemoveAt(i);
						continue;
					}
					_service.Send("GD|" + p.Seq + "|" + p.Delta.ToString(CultureInfo.InvariantCulture));
					p.Left--;
					p.NextSend = now.AddMilliseconds(400);
				}
			}
		}

		private void EnqueueDelta(int delta, DateTime now)
		{
			string seq = _service.Id + "-" + (++_seq);
			_service.Send("GD|" + seq + "|" + delta.ToString(CultureInfo.InvariantCulture));
			_pendingDeltas.Add(new PendingDelta
			{
				Seq = seq,
				Delta = delta,
				NextSend = now.AddMilliseconds(400),
				Left = 4,
			});
			_suppressApplyUntil = now.AddSeconds(1.5);
		}

		public void BroadcastGil()
		{
			if (_service.Journey?.Role != SessionRole.Host) return;
			_version++;
			_service.Send("GL|" + _version.ToString(CultureInfo.InvariantCulture) + "|" + _sharedGil.ToString(CultureInfo.InvariantCulture));
			_lastBroadcast = DateTime.UtcNow;
		}

		public void OnGilTotal(Traveller from, string[] f)
		{
			// GL|ver|gil
			if (_service.Journey?.Role != SessionRole.Guest || !from.IsHost || f.Length < 6) return;
			if (!int.TryParse(f[5], NumberStyles.Integer, CultureInfo.InvariantCulture, out int gil)) return;
			gil = Math.Max(0, gil);
			_sharedGil = gil;

			DateTime now = DateTime.UtcNow;
			if (_pendingDeltas.Count > 0 && now < _suppressApplyUntil) return;
			if (Game.Battle.InBattle || _service.Journey.Choosing) return;

			if (!_initialized || Game.Party.Gil != gil)
			{
				Game.Party.Gil = gil;
				_lastObservedGil = gil;
				_initialized = true;
			}
		}

		public void OnGilDelta(Traveller from, string[] f)
		{
			// GD|seq|delta
			if (_service.Journey?.Role != SessionRole.Host || f.Length < 6) return;
			string seq = f[4];
			if (string.IsNullOrEmpty(seq)) return;

			_service.Send("GA|" + from.Id + "|" + seq);

			if (_seenSeq.Count > 500) _seenSeq.Clear();
			if (!_seenSeq.Add(seq)) return;

			if (!int.TryParse(f[5], NumberStyles.Integer, CultureInfo.InvariantCulture, out int delta) || delta == 0) return;

			int baseGil = _initialized ? _sharedGil : Math.Max(0, Game.Party.Gil);
			_sharedGil = Math.Max(0, baseGil + delta);
			_initialized = true;
			Game.Party.Gil = _sharedGil;
			_lastObservedGil = _sharedGil;
			if (_inBattle) _gilBeforeBattle = Math.Max(0, _gilBeforeBattle + delta);

			Game.Log("fellowship: shared gil " + (delta > 0 ? "+" : "") + delta + " from " + from.Name + " -> " + _sharedGil);
			BroadcastGil();
		}

		public void OnGilAck(Traveller from, string[] f)
		{
			// GA|guestId|seq
			if (_service.Journey?.Role != SessionRole.Guest || f.Length < 6 || f[4] != _service.Id) return;
			string seq = f[5];
			for (int i = _pendingDeltas.Count - 1; i >= 0; i--)
			{
				if (_pendingDeltas[i].Seq == seq) _pendingDeltas.RemoveAt(i);
			}
			if (_pendingDeltas.Count == 0) _suppressApplyUntil = DateTime.MinValue;
		}
	}
}
