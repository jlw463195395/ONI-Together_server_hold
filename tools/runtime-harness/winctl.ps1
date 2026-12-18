param([ValidateSet('query', 'front', 'min', 'restore', 'move')][string]$Do = 'query', [int]$ProcessId = 0, [string]$Pids = '', [string]$Out = '',
    [int]$X = 0, [int]$Y = 0)
# Game windows on the test machine's desktop. Runs inside the logged-on user's session (an /IT task, see Invoke-WinCtl in
# scenario_sim_edge.ps1): an SSH session lives in session 0 and sees no windows. -Do front | min | restore acts on
# -ProcessId's main window (front: SetForegroundWindow with the input of the current foreground thread attached, which
# the foreground lock otherwise refuses to a background process; restore: SW_SHOWNOACTIVATE; move: its top-left corner
# to (X, Y), size, z-order and activation unchanged). Then prints, for every
# pid in -Pids (comma separated), the window rectangle, whether it is minimized, and which process owns the foreground.
$ErrorActionPreference = 'Continue'
Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class OniWinCtl {
    [StructLayout(LayoutKind.Sequential)] public struct RECT { public int L, T, R, B; }
    [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int cmd);
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] public static extern bool BringWindowToTop(IntPtr h);
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll")] public static extern bool AttachThreadInput(uint from, uint to, bool attach);
    [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr h);
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("kernel32.dll")] public static extern uint GetCurrentThreadId();
    public static string Front(IntPtr h) {
        if (IsIconic(h)) ShowWindow(h, 9);
        uint fgPid;
        uint fgThread = GetWindowThreadProcessId(GetForegroundWindow(), out fgPid);
        uint me = GetCurrentThreadId();
        bool attached = fgThread != 0 && fgThread != me && AttachThreadInput(me, fgThread, true);
        bool ok = SetForegroundWindow(h);
        BringWindowToTop(h);
        if (attached) AttachThreadInput(me, fgThread, false);
        return "setForeground=" + ok + " attached=" + attached;
    }
    public static uint ForegroundPid() { uint pid; GetWindowThreadProcessId(GetForegroundWindow(), out pid); return pid; }
    public static string Describe(IntPtr h) {
        RECT r; GetWindowRect(h, out r);
        return "rect=" + r.L + "," + r.T + " " + (r.R - r.L) + "x" + (r.B - r.T) + " iconic=" + IsIconic(h);
    }
}
'@
$lines = @()
if ($ProcessId -gt 0) {
    $p = Get-Process -Id $ProcessId -ErrorAction SilentlyContinue
    $h = if ($p) { $p.MainWindowHandle } else { [IntPtr]::Zero }
    if ($h -eq [IntPtr]::Zero) { $lines += "$Do pid=$ProcessId (no main window)" }
    else {
        switch ($Do) {
            'front' { $lines += "front pid=$ProcessId " + [OniWinCtl]::Front($h) }
            'min' { $lines += "min pid=$ProcessId ok=" + [OniWinCtl]::ShowWindow($h, 6) }
            'restore' { $lines += "restore pid=$ProcessId ok=" + [OniWinCtl]::ShowWindow($h, 4) }
            'move' { $lines += "move pid=$ProcessId to=$X,$Y ok=" + [OniWinCtl]::SetWindowPos($h, [IntPtr]::Zero, $X, $Y, 0, 0, 0x15) } # NOSIZE|NOZORDER|NOACTIVATE
        }
        Start-Sleep -Milliseconds 500
    }
}
$fg = [OniWinCtl]::ForegroundPid()
foreach ($q in @($Pids -split ',' | Where-Object { $_ -match '^\d+$' })) {
    $p = Get-Process -Id ([int]$q) -ErrorAction SilentlyContinue
    if (-not $p -or $p.MainWindowHandle -eq [IntPtr]::Zero) { $lines += "pid=$q (no window)"; continue }
    $lines += "pid=$q " + [OniWinCtl]::Describe($p.MainWindowHandle) + " foreground=$([int]$q -eq $fg)"
}
$lines += "foregroundPid=$fg ($((Get-Process -Id $fg -ErrorAction SilentlyContinue).ProcessName))"
if ($Out) { Set-Content -Path $Out -Value $lines -Encoding UTF8 } else { $lines }
