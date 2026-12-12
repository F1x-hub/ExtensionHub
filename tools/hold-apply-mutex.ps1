# Holds the hub's per-user apply mutex until a line arrives on stdin.
# Used by record-v1.mjs to record what the hub answers while another
# hub process is working.
$sid = [System.Security.Principal.WindowsIdentity]::GetCurrent().User.Value
$mutex = New-Object System.Threading.Mutex($false, "Global\MovieListExtensionUpdater.Apply.$sid")
try { [void]$mutex.WaitOne() } catch [System.Threading.AbandonedMutexException] { }
[Console]::Out.WriteLine('held')
[Console]::Out.Flush()
[void][Console]::In.ReadLine()
$mutex.ReleaseMutex()
$mutex.Dispose()
