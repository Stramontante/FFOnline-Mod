// Perspective-projected circular indicator around the active hero while walking,
// sized directly to SharedFight.Reach so players can see who is within co-op battle range.

using System;
using OpenFF;
using OpenFF.Events;

namespace Fellowship
{
	public sealed class WalkIndicator
	{
		public bool Enabled = true;
		public float GroundOffset = 0.35f;
		public int CircleSegments = 64;
		public float Thickness = 2.0f;
		public float PulseAmount = 0.0f;
		public float FadeInSpeed = 0.25f;
		public float FadeOutSpeed = 0.12f;

		private readonly FellowshipService _service;
		private bool _hasLastPos;
		private Vector3 _lastPos;
		private bool _isWalking;
		private float _alpha;
		private float _phase;
		private Vector2?[] _projected = new Vector2?[64];
		private readonly object _groupKey = new object();
		private IDisposable _mapEnteredSub;
		private IDisposable _mapLeavingSub;

		public WalkIndicator(FellowshipService service)
		{
			_service = service;
		}

		public void OnGameStart()
		{
			_mapEnteredSub = Game.Events.Subscribe<MapEntered>(_ => ResetState());
			_mapLeavingSub = Game.Events.Subscribe<MapLeaving>(_ => ResetState());
		}

		public void OnQuit()
		{
			_mapEnteredSub?.Dispose();
			_mapLeavingSub?.Dispose();
			_mapEnteredSub = null;
			_mapLeavingSub = null;
		}

		public void OnUpdate()
		{
			if (!Enabled
				|| Game.Hero == null
				|| !Game.Hero.Present
				|| Game.Battle.InBattle
				|| Game.Menus.Showing
				|| _service.Journey.Choosing
				|| Game.Title.IsShowing)
			{
				ResetState();
				return;
			}

			Vector3 pos = Game.Hero.Position;
			bool moved = false;
			if (_hasLastPos)
			{
				float dist = Vector3.FlatDistance(pos, _lastPos);
				moved = (dist > 0.02f && dist < 15f) || Game.Hero.Moving;
			}
			_lastPos = pos;
			_hasLastPos = true;
			_isWalking = moved;

			if (_isWalking)
			{
				_alpha = Math.Min(1f, _alpha + FadeInSpeed);
				_phase += 0.12f;
			}
			else
			{
				_alpha = Math.Max(0f, _alpha - FadeOutSpeed);
			}

			if (_alpha <= 0.01f) return;

			int segs = Math.Clamp(CircleSegments, 8, 96);
			if (_projected.Length != segs) _projected = new Vector2?[segs];

			float radius = SharedFight.Reach * (1f + PulseAmount * (float)Math.Sin(_phase));
			Vector3 center = new Vector3(pos.X, pos.Y + GroundOffset, pos.Z);

			Color haloColor = new Color((byte)80, (byte)200, (byte)255, (byte)Math.Clamp((int)(_alpha * 75f), 0, 255));
			Color ringColor = new Color((byte)140, (byte)235, (byte)255, (byte)Math.Clamp((int)(_alpha * 220f), 0, 255));

			Game.Draw.Group(_groupKey);
			DrawWorldCircle(center, radius * 1.015f, segs, haloColor, Thickness + 2.0f);
			DrawWorldCircle(center, radius, segs, ringColor, Thickness);
			Game.Draw.Group(null);
		}

		private void ResetState()
		{
			_hasLastPos = false;
			_isWalking = false;
			_alpha = 0f;
		}

		private void DrawWorldCircle(Vector3 center, float radius, int segs, Color color, float thickness)
		{
			for (int i = 0; i < segs; i++)
			{
				double a = (Math.PI * 2.0 * i) / segs;
				Vector3 worldPt = new Vector3(
					center.X + radius * (float)Math.Cos(a),
					center.Y,
					center.Z + radius * (float)Math.Sin(a));
				_projected[i] = Game.Camera.WorldToScreen(worldPt);
			}

			for (int i = 0; i < segs; i++)
			{
				Vector2? p0 = _projected[i];
				Vector2? p1 = _projected[(i + 1) % segs];
				if (p0.HasValue && p1.HasValue
					&& Math.Abs(p0.Value.X) < 4000f && Math.Abs(p0.Value.Y) < 4000f
					&& Math.Abs(p1.Value.X) < 4000f && Math.Abs(p1.Value.Y) < 4000f)
				{
					Game.Draw.Line(p0.Value.X, p0.Value.Y, p1.Value.X, p1.Value.Y, color, thickness);
				}
			}
		}
	}
}
