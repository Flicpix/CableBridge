param(
    [string]$ProcessName = 'CableBridge',
    [int]$X = 250,
    [int]$Y = 392
)
# Posts a left click at logical (96-DPI) client coordinates of the first child window
# (the owner-drawn MainCanvas) of the process main window. Used for automated tests.
Add-Type @"
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
public static class TlClick {
    public delegate bool EnumProc(IntPtr hWnd, IntPtr lParam);
    [DllImport("user32.dll")] public static extern bool EnumChildWindows(IntPtr parent, EnumProc cb, IntPtr lParam);
    [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] public static extern uint GetDpiForWindow(IntPtr hWnd);
    public static IntPtr FirstChild(IntPtr parent) {
        IntPtr found = IntPtr.Zero;
        EnumChildWindows(parent, (h, l) => { found = h; return false; }, IntPtr.Zero);
        return found;
    }
}
"@
$p = Get-Process -Name $ProcessName -ErrorAction Stop | Where-Object { $_.MainWindowHandle -ne 0 } | Select-Object -First 1
if (-not $p) { throw 'window not found' }
$child = [TlClick]::FirstChild($p.MainWindowHandle)
if ($child -eq [IntPtr]::Zero) { throw 'child window not found' }
$dpi = [TlClick]::GetDpiForWindow($child)
$scale = $dpi / 96.0
$px = [int]($X * $scale)
$py = [int]($Y * $scale)
$lp = [IntPtr](($py -shl 16) -bor ($px -band 0xFFFF))
[TlClick]::PostMessage($child, 0x0200, [IntPtr]::Zero, $lp) | Out-Null
[TlClick]::PostMessage($child, 0x0201, [IntPtr]1, $lp) | Out-Null
Start-Sleep -Milliseconds 80
[TlClick]::PostMessage($child, 0x0202, [IntPtr]::Zero, $lp) | Out-Null
Write-Host "clicked ($X,$Y) -> px ($px,$py), dpi $dpi, child $child"
