using Shared.Profiling;
using Shared.Time;
using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using UnityEngine;

namespace ONI_Together.Networking.Overlay
{
	public class NetIdActivityTracker : MonoBehaviour
	{
		public struct ActivityData
		{
			public float bytesPerSecond;
			public double lastActivityTime;
			public int totalBytes;
		}

		public static NetIdActivityTracker Instance { get; private set; }

		private readonly Dictionary<int, ActivityData> _activities = new Dictionary<int, ActivityData>();
		private readonly List<KeyValuePair<int, ActivityData>> _decayScratch = new List<KeyValuePair<int, ActivityData>>();
		private readonly List<int> _pruneScratch = new List<int>();
		private static readonly Dictionary<Type, Func<object, int>> _netIdGetterCache = new Dictionary<Type, Func<object, int>>();

		private const float DECAY_ALPHA = 0.9f;
		private const double ACTIVITY_TIMEOUT = 5.0;
		private const double PRUNE_TIMEOUT = 30.0;
		private const double DECAY_INTERVAL = 1.0;
		private double _lastDecayTime;

		private void Awake()
		{
			Instance = this;
		}

		private void Update()
		{
			using var _ = Profiler.Scope();

			double now = MonotonicClock.Seconds;
			if (now - _lastDecayTime < DECAY_INTERVAL)
				return;
			_lastDecayTime = now;

			if (_activities.Count == 0)
				return;

			_decayScratch.Clear();
			_pruneScratch.Clear();
			foreach (var kvp in _activities)
			{
				double elapsed = now - kvp.Value.lastActivityTime;
				if (elapsed > PRUNE_TIMEOUT && kvp.Value.bytesPerSecond <= 0.01f)
				{
					_pruneScratch.Add(kvp.Key);
				}
				else if (elapsed > ACTIVITY_TIMEOUT && kvp.Value.bytesPerSecond > 0.01f)
				{
					var updated = kvp.Value;
					updated.bytesPerSecond *= Mathf.Pow(DECAY_ALPHA, (float)elapsed);
					if (updated.bytesPerSecond < 0.01f)
						updated.bytesPerSecond = 0f;
					_decayScratch.Add(new KeyValuePair<int, ActivityData>(kvp.Key, updated));
				}
			}
			for (int i = 0; i < _decayScratch.Count; i++)
			{
				var pair = _decayScratch[i];
				_activities[pair.Key] = pair.Value;
			}
			for (int i = 0; i < _pruneScratch.Count; i++)
			{
				_activities.Remove(_pruneScratch[i]);
			}
		}

		/// <summary>
		/// Records bytes for a packet that was actually handed to the transport.
		/// Called by the transports with the final serialized size, so the activity
		/// overlay never has to serialize a packet a second time just to measure it.
		/// </summary>
		public static void RecordOutgoing(object packet, int bytes)
		{
			using var _ = Profiler.Scope();

			if (packet == null || bytes <= 0)
				return;

			var tracker = Instance;
			if (tracker == null)
				return;

			int netId = GetNetIdFromPacket(packet);
			if (netId != 0)
				tracker.RecordActivity(netId, bytes);
		}

		public void RecordActivity(int netId, int bytes)
		{
			using var _ = Profiler.Scope();

			double now = MonotonicClock.Seconds;
			if (_activities.TryGetValue(netId, out var data))
			{
				double dt = Math.Max(now - data.lastActivityTime, 0.016);
				float instantBps = (float)(bytes / dt);
				data.bytesPerSecond = DECAY_ALPHA * data.bytesPerSecond + (1f - DECAY_ALPHA) * instantBps;
				data.lastActivityTime = now;
				data.totalBytes += bytes;
			}
			else
			{
				data = new ActivityData
				{
					bytesPerSecond = 0f,
					lastActivityTime = now,
					totalBytes = bytes
				};
			}
			_activities[netId] = data;
		}

		public float GetBytesPerSecond(int netId)
		{
			if (_activities.TryGetValue(netId, out var data))
				return data.bytesPerSecond;
			return 0f;
		}

		public double GetLastActivityTime(int netId)
		{
			if (_activities.TryGetValue(netId, out var data))
				return data.lastActivityTime;
			return 0.0;
		}

		public int GetTotalBytes(int netId)
		{
			if (_activities.TryGetValue(netId, out var data))
				return data.totalBytes;
			return 0;
		}

		public bool HasActivity(int netId)
		{
			return _activities.ContainsKey(netId);
		}

		public static int GetNetIdFromPacket(object packet)
		{
			if (packet == null) return 0;
			var type = packet.GetType();

			if (!_netIdGetterCache.TryGetValue(type, out var getter))
			{
				var field = type.GetField("NetId", BindingFlags.Public | BindingFlags.Instance);
				if (field == null || field.FieldType != typeof(int))
				{
					field = type.GetField("NetID", BindingFlags.Public | BindingFlags.Instance);
					if (field != null && field.FieldType != typeof(int))
						field = null;
				}
				if (field != null)
				{
					try
					{
						var param = System.Linq.Expressions.Expression.Parameter(typeof(object), "pkt");
						var cast = System.Linq.Expressions.Expression.Convert(param, type);
						var access = System.Linq.Expressions.Expression.Field(cast, field);
						getter = System.Linq.Expressions.Expression.Lambda<Func<object, int>>(access, param).Compile();
					}
					catch
					{
						var captured = field;
						getter = pkt => (int)captured.GetValue(pkt);
					}
				}
				_netIdGetterCache[type] = getter;
			}

			return getter != null ? getter(packet) : 0;
		}

		public void Clear()
		{
			_activities.Clear();
		}

		/// <summary>
		/// Drops the activity entry for a destroyed identity. Without this the
		/// dictionary accumulates an entry for every object ever seen in a session.
		/// </summary>
		public void Forget(int netId)
		{
			if (netId == 0)
				return;

			_activities.Remove(netId);
		}

		public Dictionary<int, ActivityData> GetAllActivities()
		{
			return _activities;
		}

		public int ActiveCount
		{
			get
			{
				int count = 0;
				double now = MonotonicClock.Seconds;
				foreach (var kvp in _activities)
				{
					if (now - kvp.Value.lastActivityTime < ACTIVITY_TIMEOUT)
						count++;
				}
				return count;
			}
		}

		public int TotalCount => _activities.Count;
	}
}
