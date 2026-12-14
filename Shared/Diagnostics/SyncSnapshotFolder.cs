#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace Shared.Diagnostics
{
    /// <summary>
    /// One snapshot tag on disk: <c>host.snap.gz</c> plus one <c>NAME-ID.snap.gz</c> per client. Builds
    /// <c>report.txt</c> (every client against the host) and <c>summary.txt</c> (one line per client). Used by the
    /// host after the uploads and by the offline tool (tools/snapshot-diff), so both write the same report.
    /// </summary>
    public static class SyncSnapshotFolder
    {
        public const string HostFile = "host.snap.gz";
        public const string Extension = ".snap.gz";
        public const string ReportFile = "report.txt";
        public const string SummaryFile = "summary.txt";

        public static IEnumerable<string> ClientFiles(string dir) =>
            Directory.Exists(dir)
                ? Directory.GetFiles(dir, "*" + Extension).Where(f => !string.Equals(Path.GetFileName(f), HostFile, StringComparison.OrdinalIgnoreCase)).OrderBy(f => f, StringComparer.Ordinal)
                : Enumerable.Empty<string>();

        public static SyncSnapshotDump Load(string path) => SyncSnapshotFormat.Parse(SyncSnapshotFormat.Decompress(File.ReadAllBytes(path)));

        /// <summary>Writes report.txt and summary.txt into <paramref name="dir"/>; returns the summary lines.</summary>
        public static List<string> BuildReport(string dir, int maxDetail = 60, SyncSnapshotDump? host = null, string header = "")
        {
            var summary = new List<string>();
            var report = new List<string>();
            if (!string.IsNullOrEmpty(header)) report.Add(header);
            string hostPath = Path.Combine(dir, HostFile);
            if (host == null)
            {
                if (!File.Exists(hostPath))
                {
                    summary.Add("no " + HostFile + " in " + dir);
                    Write(dir, report, summary);
                    return summary;
                }
                host = Load(hostPath);
            }
            report.Add("HOST " + host.Get("name", "host") + " tag=" + host.Get("tag") + " cycle=" + host.Get("cycle") + " time=" + host.Get("time")
                + " paused=" + host.Get("paused") + " objects=" + host.Entities.Count + " " + host.Get("stats"));
            var clients = ClientFiles(dir).ToList();
            if (clients.Count == 0) summary.Add("no client dumps (nobody took part, or no upload finished)");
            foreach (var file in clients)
            {
                try
                {
                    var client = Load(file);
                    if (!client.Header.ContainsKey("name")) client.Header["name"] = Path.GetFileName(file);
                    var diff = SyncSnapshotDiff.Compare(host, client);
                    summary.Add(SyncSnapshotReport.Summary(diff));
                    report.Add("");
                    report.AddRange(SyncSnapshotReport.Format(diff, host, client, maxDetail));
                }
                catch (Exception ex) when (ex is IOException || ex is InvalidDataException || ex is UnauthorizedAccessException)
                {
                    summary.Add(Path.GetFileName(file) + ": unreadable (" + ex.Message + ")");
                }
            }
            Write(dir, report, summary);
            return summary;
        }

        private static void Write(string dir, List<string> report, List<string> summary)
        {
            var text = new StringBuilder();
            text.Append("SUMMARY\n");
            foreach (var s in summary) text.Append("  ").Append(s).Append('\n');
            text.Append('\n');
            foreach (var l in report) text.Append(l).Append('\n');
            WriteAtomic(Path.Combine(dir, ReportFile), text.ToString());
            WriteAtomic(Path.Combine(dir, SummaryFile), string.Join("\n", summary) + "\n");
        }

        public static void WriteAtomic(string path, string text)
        {
            string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temp, text, new UTF8Encoding(false));
                MoveReplace(temp, path);
            }
            catch
            {
                TryDelete(temp);
                throw;
            }
        }

        public static void WriteAtomic(string path, byte[] bytes)
        {
            string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllBytes(temp, bytes);
                MoveReplace(temp, path);
            }
            catch
            {
                TryDelete(temp);
                throw;
            }
        }

        private static void MoveReplace(string temp, string path)
        {
            if (File.Exists(path))
            {
                try
                {
                    File.Replace(temp, path, null);
                    return;
                }
                catch (Exception ex) when (ex is IOException || ex is PlatformNotSupportedException || ex is UnauthorizedAccessException)
                {
                    File.Delete(path);
                }
            }
            File.Move(temp, path);
        }

        private static void TryDelete(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); } catch { }
        }
    }
}
