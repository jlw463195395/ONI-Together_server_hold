using HarmonyLib;
using ONI_Together.DebugTools;
using ONI_Together.Networking.Packets.World;
using Shared.Commands;
using ONI_Together.Networking.Packets.Architecture;
using UnityEngine;

namespace ONI_Together.Networking
{
	/// <summary>
	/// The shared "is being destroyed" test for outgoing packets. An object is torn down in two places:
	/// <c>DeleteObject()</c> fires QueueDestroyObject at once (state machines stop, storages drop, workers are sent
	/// away), and at the end of the frame <c>KMonoBehaviour.OnDestroy</c> runs <c>OnCleanUp</c> (it is its only caller,
	/// as of <c>OnForcedCleanUp</c> / <c>OnLoadLevel</c>). Both are bracketed, so what is on the stack here are exactly
	/// the objects in teardown. <see cref="PacketSender"/> asks <see cref="ShouldDrop"/> for every packet it sends: a
	/// setting or an assignment about an object in teardown is not a player's choice
	/// (<see cref="TeardownSendRules"/>), whichever patch produced it.
	/// </summary>
	internal static class TeardownGuard
	{
		private const int StackSize = 16;
		/// <summary>The component whose OnDestroy runs, or the GameObject whose DeleteObject runs.</summary>
		private static readonly UnityEngine.Object[] _stack = new UnityEngine.Object[StackSize];
		private static int _depth;
		private static bool _failureLogged;

		/// <summary>Packets dropped so far (in <see cref="ONI_Together.Commands.CommandClient.Describe"/>).</summary>
		public static long Suppressed;

		/// <summary>True while some object's teardown runs.</summary>
		public static bool Active => _depth > 0;

		internal static void Enter(UnityEngine.Object target)
		{
			int depth = _depth;
			if (depth >= 0 && depth < StackSize)
				_stack[depth] = target;
			_depth = depth + 1;
		}

		internal static void Exit()
		{
			int depth = _depth - 1;
			if (depth < 0)
			{
				_depth = 0;
				return;
			}
			if (depth < StackSize)
				_stack[depth] = null;
			_depth = depth;
		}

		/// <summary>The teardown of <paramref name="go"/> (its DeleteObject or one of its components' OnDestroy) is running right now.</summary>
		public static bool IsTearingDown(GameObject go)
		{
			return _depth > 0 && !(go is null) && IsOnStack(go);
		}

		private static bool IsOnStack(GameObject go)
		{
			int count = _depth < StackSize ? _depth : StackSize;
			for (int i = 0; i < count; i++)
			{
				var entry = _stack[i];
				if (entry is null)
					continue;
				if (ReferenceEquals(entry, go))
					return true;
				if (!(entry is Component component))
					continue;
				try
				{
					if (ReferenceEquals(component.gameObject, go))
						return true;
				}
				catch (System.Exception)
				{
					// The component is gone already: not the object asked about.
				}
			}
			return false;
		}

		private const double SeenLogSeconds = 120.0;
		private static readonly System.Collections.Generic.Dictionary<System.Type, int> _seen = new System.Collections.Generic.Dictionary<System.Type, int>();
		private static double _nextSeenLog;

		/// <summary>
		/// Which packet types leave from inside a teardown at all (most are removal notices that belong there): one
		/// cumulative line at most every <see cref="SeenLogSeconds"/>, so the next kind of teardown-made "player action"
		/// shows up in a log instead of in a desync.
		/// </summary>
		private static void NoteSeen(IPacket packet)
		{
			var type = packet.GetType();
			_seen.TryGetValue(type, out int count);
			_seen[type] = count + 1;
			double now = Shared.Time.MonotonicClock.Seconds;
			if (now < _nextSeenLog)
				return;
			_nextSeenLog = now + SeenLogSeconds;
			var sb = new System.Text.StringBuilder("[TeardownGuard] Packets sent from inside a teardown so far:");
			foreach (var pair in _seen)
				sb.Append(' ').Append(pair.Key.Name).Append(" x").Append(pair.Value).Append(';');
			sb.Append(" dropped=").Append(Suppressed);
			DebugConsole.Log(sb.ToString());
		}

		/// <summary>
		/// True when <paramref name="packet"/> must not go out: it is a setting (BuildingConfigPacket, also on its way to
		/// become a Setting command) or an assignment sent from inside a teardown about the object in teardown.
		/// </summary>
		internal static bool ShouldDrop(IPacket packet)
		{
			if (packet == null)
				return false;
			if (ONI_Together.SharedUniverse.LiveWorldSwapGuard.IsSwapping)
			{
				if (ONI_Together.SharedUniverse.LiveWorldSwapGuard.InSyncWorkScope
					&& !ONI_Together.SharedUniverse.LiveWorldSwapGuard.IsControlPacketAllowedDuringSyncScope(packet))
				{
					return true;
				}
				if (_depth > 0)
				{
					int count = _depth < StackSize ? _depth : StackSize;
					for (int i = 0; i < count; i++)
					{
						if (ONI_Together.SharedUniverse.LiveWorldSwapGuard.IsTrackedSwapObject(_stack[i]))
							return true;
					}
				}
			}
			if (_depth <= 0)
				return false;
			try
			{
				NoteSeen(packet);
				int netId;
				string what;
				if (packet is BuildingConfigPacket config)
				{
					netId = config.NetId;
					what = "setting";
				}
				else if (packet is AssignmentPacket assignment)
				{
					netId = assignment.BuildingNetId;
					what = "assignment";
				}
				else
				{
					return false;
				}
				if (netId == 0)
					return false;

				// Quiet lookup: a miss is the expected case here and must not count as a registry failure.
				bool resolved = NetworkIdentityRegistry.TryGetOtherLiveHolder(netId, null, out var holder) && holder != null;
				bool inTeardown = false;
				bool pending = false;
				if (resolved)
				{
					var go = holder.gameObject;
					inTeardown = IsOnStack(go);
					pending = !inTeardown && go.TryGetComponent<KPrefabID>(out var prefabId) && prefabId != null && prefabId.pendingDestruction;
				}
				if (!TeardownSendRules.ShouldSuppress(true, netId, resolved, inTeardown, pending))
					return false;

				long count = ++Suppressed;
				if (count <= 5 || count % 200 == 0)
					DebugConsole.Log($"[TeardownGuard] Dropped a {what} for NetId {netId} sent while the object is destroyed (#{count}; resolved={resolved}, inTeardown={inTeardown}, pending={pending})");
				return true;
			}
			catch (System.Exception ex)
			{
				if (!_failureLogged)
				{
					_failureLogged = true;
					DebugConsole.LogWarning($"[TeardownGuard] Check failed, packets are sent as before: {ex.Message}");
				}
				return false;
			}
		}
	}

	/// <summary>
	/// Brackets every KMonoBehaviour teardown for <see cref="TeardownGuard"/>. Two static writes per destroyed
	/// component; the finalizer keeps the depth right when an OnCleanUp throws.
	/// </summary>
	[HarmonyPatch(typeof(KMonoBehaviour), nameof(KMonoBehaviour.OnDestroy))]
	internal static class KMonoBehaviour_OnDestroy_TeardownScopePatch
	{
		public static void Prefix(KMonoBehaviour __instance) => TeardownGuard.Enter(__instance);

		public static void Finalizer() => TeardownGuard.Exit();
	}

	/// <summary>
	/// The first half of a teardown: <c>DeleteObject</c> triggers QueueDestroyObject on the object before Unity destroys
	/// it (StateMachineController stops its state machines, Storage drops its contents, Workable sends its worker
	/// away, ...). What those handlers make the object say about itself is as little a player's choice as OnCleanUp's.
	/// </summary>
	[HarmonyPatch(typeof(TracesExtesions), nameof(TracesExtesions.DeleteObject), new[] { typeof(GameObject) })]
	internal static class TracesExtesions_DeleteObject_TeardownScopePatch
	{
		public static void Prefix(GameObject go) => TeardownGuard.Enter(go);

		public static void Finalizer() => TeardownGuard.Exit();
	}
}
