using Shared.Diagnostics;

// oni-snapshot-diff DIR [MAX_DETAIL]            rebuilds DIR/report.txt + summary.txt (DIR = one snapshot tag folder)
// oni-snapshot-diff HOST.snap.gz CLIENT.snap.gz [MAX_DETAIL]   prints the report of one pair
if (args.Length == 0 || args[0] is "-h" or "--help")
{
    Console.WriteLine("usage: oni-snapshot-diff DIR [MAX_DETAIL] | oni-snapshot-diff HOST.snap.gz CLIENT.snap.gz [MAX_DETAIL]");
    return 2;
}
if (Directory.Exists(args[0]))
{
    int max = args.Length > 1 && int.TryParse(args[1], out var m) ? m : 60;
    foreach (var line in SyncSnapshotFolder.BuildReport(args[0], max)) Console.WriteLine(line);
    Console.WriteLine("report: " + Path.Combine(args[0], SyncSnapshotFolder.ReportFile));
    return 0;
}
if (args.Length >= 2 && File.Exists(args[0]) && File.Exists(args[1]))
{
    int max = args.Length > 2 && int.TryParse(args[2], out var m) ? m : 60;
    var host = SyncSnapshotFolder.Load(args[0]);
    var client = SyncSnapshotFolder.Load(args[1]);
    var diff = SyncSnapshotDiff.Compare(host, client);
    foreach (var line in SyncSnapshotReport.Format(diff, host, client, max)) Console.WriteLine(line);
    return 0;
}
Console.Error.WriteLine("not a snapshot folder or a pair of .snap.gz files: " + string.Join(" ", args));
return 2;
