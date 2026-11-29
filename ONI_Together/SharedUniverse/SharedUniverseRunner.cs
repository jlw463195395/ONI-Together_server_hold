using ONI_Together.DebugTools;
using UnityEngine;

namespace ONI_Together.SharedUniverse
{
	/// <summary>
	/// Persistent (DontDestroyOnLoad) host for the shared-universe coroutines and the 1 Hz claim tick. Created lazily the
	/// first time something needs it (a queued claim, a pending request, the new-universe flow), so ordinary sessions
	/// never get one. The new-universe flow spans the frontend and backend scenes, which ONI's CoroutineRunner does not.
	/// </summary>
	internal sealed class SharedUniverseRunner : MonoBehaviour
	{
		private static SharedUniverseRunner _instance;
		private float _nextTick;

		public static SharedUniverseRunner Ensure()
		{
			if (_instance == null)
			{
				var go = new GameObject("OniTogether_SharedUniverse");
				DontDestroyOnLoad(go);
				_instance = go.AddComponent<SharedUniverseRunner>();
			}
			return _instance;
		}

		private void Update()
		{
			if (Time.unscaledTime < _nextTick)
				return;
			_nextTick = Time.unscaledTime + 1f;
			try
			{
				HomeClaimService.Tick();
				HomeClaimClient.Tick();
				HomePickerScreen.Tick();
			}
			catch (System.Exception ex)
			{
				DebugConsole.LogError($"[SharedUniverse] Tick failed: {ex}");
			}
		}
	}
}
