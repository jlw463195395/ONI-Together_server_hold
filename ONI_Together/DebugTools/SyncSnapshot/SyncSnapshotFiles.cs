using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Newtonsoft.Json;
using ONI_Together.Networking;
using ONI_Together.ServerMode;
using Shared.Diagnostics;

namespace ONI_Together.DebugTools.SyncSnapshot
{
	/// <summary>
	/// Where sync snapshots live and what the bridge serves from them. Dedicated server: <c>&lt;run-home&gt;/snapshots/TAG/</c>;
	/// listen host and clients: <c>Documents/Klei/OxygenNotIncluded/oni_together_snapshots/TAG/</c>; with the test harness
	/// <c>$ONI_TOGETHER_TEST_DIR/snapshots/TAG/</c>. Old tags are pruned so the folder stays bounded.
	/// </summary>
	internal static class SyncSnapshotFiles
	{
		internal const int KeepHostTags = 12;
		internal const int KeepClientTags = 4;
		private const int MaxReportChars = 1024 * 1024;
		internal const string StatusFile = "status.json";

		private static string _root;

		/// <summary>Resolves (main thread) and caches the snapshot root.</summary>
		internal static string Root
		{
			get
			{
				if (!string.IsNullOrEmpty(_root)) return _root;
				string root;
				if (TestHarness.Enabled) root = Path.Combine(TestHarness.Dir, "snapshots");
				else if (MultiplayerSession.IsDedicatedServer || DedicatedServerConfig.IsDedicatedProcess) root = Path.Combine(DedicatedServerConfig.GetRunHomeDirectory(), "snapshots");
				else root = Path.Combine(Util.RootFolder() ?? Directory.GetCurrentDirectory(), "oni_together_snapshots");
				_root = root;
				return root;
			}
		}

		/// <summary>A new folder for <paramref name="tag"/> (a suffix keeps an earlier run of the same tag).</summary>
		internal static string NewTagDir(string tag, out string finalTag)
		{
			Directory.CreateDirectory(Root);
			finalTag = tag;
			for (int i = 2; Directory.Exists(Path.Combine(Root, finalTag)) && i < 1000; i++) finalTag = tag + "-" + i;
			string dir = Path.Combine(Root, finalTag);
			Directory.CreateDirectory(dir);
			return dir;
		}

		private static bool IsSnapshotDir(string dir) =>
			File.Exists(Path.Combine(dir, StatusFile)) || Directory.GetFiles(dir, "*" + SyncSnapshotFolder.Extension).Length > 0;

		/// <summary>Deletes the oldest snapshot folders beyond <paramref name="keep"/> (only folders that hold snapshot files).</summary>
		internal static void Prune(int keep)
		{
			try
			{
				if (!Directory.Exists(Root)) return;
				var dirs = Directory.GetDirectories(Root).Where(IsSnapshotDir).OrderByDescending(Directory.GetCreationTimeUtc).ToList();
				foreach (var old in dirs.Skip(Math.Max(1, keep)))
				{
					try { Directory.Delete(old, true); }
					catch (Exception ex) { DebugConsole.LogWarning($"[SyncSnapshot] could not prune {old}: {ex.Message}"); }
				}
			}
			catch (Exception ex) { DebugConsole.LogWarning($"[SyncSnapshot] prune failed: {ex.Message}"); }
		}

		private static string Read(string path, int maxChars)
		{
			if (!File.Exists(path) || maxChars <= 0) return null;
			try
			{
				using var sr = new StreamReader(path, Encoding.UTF8);
				var buf = new char[Math.Min(maxChars + 1, 16384)];
				var sb = new StringBuilder(Math.Min(maxChars, 16384));
				int remaining = maxChars + 1;
				while (remaining > 0)
				{
					int n = sr.Read(buf, 0, Math.Min(buf.Length, remaining));
					if (n <= 0) break;
					sb.Append(buf, 0, n);
					remaining -= n;
				}
				if (sb.Length > maxChars)
				{
					sb.Length = maxChars;
					sb.Append("\n... (truncated, full file: ").Append(path).Append(')');
				}
				return sb.ToString();
			}
			catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
			{
				return null;
			}
		}

		private static long SafeFileLength(string path)
		{
			try { return new FileInfo(path).Length; }
			catch { return 0L; }
		}

		/// <summary>GET /api/bridge/snapshots: every tag (newest first) with its status, summary and files.</summary>
		internal static string ListJson(int limit = 20)
		{
			var list = new List<object>();
			if (Directory.Exists(Root))
			{
				foreach (var dir in Directory.GetDirectories(Root).Where(IsSnapshotDir).OrderByDescending(Directory.GetCreationTimeUtc).Take(Math.Max(1, limit)))
				{
					object status = null;
					try
					{
						string json = Read(Path.Combine(dir, StatusFile), 256 * 1024);
						if (json != null) status = JsonConvert.DeserializeObject(json);
					}
					catch (JsonException) { }
					list.Add(new
					{
						tag = Path.GetFileName(dir),
						createdUtc = Directory.GetCreationTimeUtc(dir).ToString("o"),
						status,
						summary = Read(Path.Combine(dir, SyncSnapshotFolder.SummaryFile), 64 * 1024),
						files = Directory.GetFiles(dir).Select(f => new { name = Path.GetFileName(f), bytes = SafeFileLength(f) }).ToList(),
					});
				}
			}
			return JsonConvert.SerializeObject(new { ok = true, root = Root, running = SyncSnapshotService.Describe(), snapshots = list });
		}

		/// <summary>GET /api/bridge/snapshots/report?tag=TAG: the report text (capped at 1 MB).</summary>
		internal static string ReportJson(string tag, out int status)
		{
			status = 200;
			string safe = SnapshotTag.Sanitize(tag);
			string dir = Path.Combine(Root, safe);
			if (safe.Length == 0 || !Directory.Exists(dir))
			{
				status = 404;
				return JsonConvert.SerializeObject(new { ok = false, error = "snapshot_not_found", tag = safe });
			}
			return JsonConvert.SerializeObject(new
			{
				ok = true,
				tag = safe,
				dir,
				summary = Read(Path.Combine(dir, SyncSnapshotFolder.SummaryFile), 64 * 1024),
				report = Read(Path.Combine(dir, SyncSnapshotFolder.ReportFile), MaxReportChars),
				status = Read(Path.Combine(dir, StatusFile), 256 * 1024),
			});
		}

		/// <summary>Short text for chat and the console: the newest tags with their summaries.</summary>
		internal static string ListText(int limit = 5)
		{
			if (!Directory.Exists(Root)) return "no snapshots yet (" + Root + ")";
			var dirs = Directory.GetDirectories(Root).Where(IsSnapshotDir).OrderByDescending(Directory.GetCreationTimeUtc).Take(limit).ToList();
			if (dirs.Count == 0) return "no snapshots yet (" + Root + ")";
			var sb = new StringBuilder("snapshots in " + Root + ":");
			foreach (var dir in dirs)
			{
				string summary = Read(Path.Combine(dir, SyncSnapshotFolder.SummaryFile), 2000) ?? "(no report yet)";
				sb.Append("\n  ").Append(Path.GetFileName(dir)).Append(": ").Append(summary.Replace("\n", " | ").Trim());
			}
			return sb.ToString();
		}

		internal static string ReportText(string tag, int maxChars)
		{
			string safe = SnapshotTag.Sanitize(tag);
			string dir = Path.Combine(Root, safe);
			if (safe.Length == 0 || !Directory.Exists(dir)) return "no snapshot '" + safe + "' in " + Root;
			return Read(Path.Combine(dir, SyncSnapshotFolder.SummaryFile), maxChars) ?? ("no report yet in " + dir);
		}
	}
}
