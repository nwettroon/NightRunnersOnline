param(
  [int]$ProcId,
  [string]$Keys = "",
  [string]$Click = "",
  [string]$UiClick = "",
  [string]$Shot = "",
  [int]$Wait = 1200
)

Add-Type -TypeDefinition @"
using System;
using System.Runtime.InteropServices;
using System.Text;
public class Ui {
  [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
  [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int c);
  [DllImport("user32.dll")] public static extern bool BringWindowToTop(IntPtr h);
  [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
  [DllImport("user32.dll")] public static extern void mouse_event(uint f, uint x, uint y, uint d, int e);
  [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
  [DllImport("user32.dll")] public static extern int GetWindowText(IntPtr h, StringBuilder s, int n);
  public static void Activate(IntPtr h) { ShowWindow(h, 6); System.Threading.Thread.Sleep(400); ShowWindow(h, 9); BringWindowToTop(h); SetForegroundWindow(h); }
  public static void Click(int x, int y) {
    SetCursorPos(x, y);
    System.Threading.Thread.Sleep(150);
    mouse_event(2, 0, 0, 0, 0);
    System.Threading.Thread.Sleep(90);
    mouse_event(4, 0, 0, 0, 0);
  }
  public static string Title() { var sb = new StringBuilder(300); GetWindowText(GetForegroundWindow(), sb, 300); return sb.ToString(); }
  public delegate bool EnumProc(IntPtr h, IntPtr l);
  [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc cb, IntPtr l);
  [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
  [DllImport("user32.dll")] public static extern int GetClassName(IntPtr h, StringBuilder s, int n);
  [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
  [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr h);
  public static IntPtr Found = IntPtr.Zero;
  public static IntPtr FindGame(uint pid) {
    Found = IntPtr.Zero;
    EnumWindows((h, l) => {
      uint p; GetWindowThreadProcessId(h, out p);
      if (p != pid || !IsWindowVisible(h)) return true;
      var sb = new StringBuilder(200); GetClassName(h, sb, 200);
      if (sb.ToString() == "UnityWndClass") { Found = h; return false; }
      return true;
    }, IntPtr.Zero);
    return Found;
  }
  [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr h, IntPtr dc, uint flags);
  [DllImport("user32.dll")] public static extern bool GetClientRect(IntPtr h, out RECT r);
  [DllImport("user32.dll")] public static extern bool ClientToScreen(IntPtr h, ref POINT p);
  public struct POINT { public int X, Y; }
  public struct RECT { public int Left, Top, Right, Bottom; }
}
"@

Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing

$proc = Get-Process -Id $ProcId; $hwnd = [Ui]::FindGame([uint32]$ProcId); if ($hwnd -eq [IntPtr]::Zero) { "game window not found"; exit 1 }
for ($i = 0; $i -lt 12; $i++) {
  [Ui]::Activate($hwnd) | Out-Null
  Start-Sleep -Milliseconds 200
  if ([Ui]::Title() -like "*NIGHT-RUNNERS*") { break }
}

if ($Keys -ne "") {
  [System.Windows.Forms.SendKeys]::SendWait($Keys)
  Start-Sleep -Milliseconds $Wait
}

if ($Click -ne "") {
  $parts = $Click.Split(",")
  [Ui]::Click([int]$parts[0], [int]$parts[1])
  Start-Sleep -Milliseconds $Wait
}

if ($UiClick -ne "") {
  for ($i = 0; $i -lt 20 -and [Ui]::IsIconic($hwnd); $i++) {
    [Ui]::ShowWindow($hwnd, 9) | Out-Null
    Start-Sleep -Milliseconds 150
  }
  $r = New-Object Ui+RECT
  [Ui]::GetClientRect($hwnd, [ref]$r) | Out-Null
  $ch = $r.Bottom - $r.Top
  $scale = [Math]::Min([Math]::Max($ch / 900.0, 0.85), 2.0)
  $pt = New-Object Ui+POINT
  $pt.X = 0; $pt.Y = 0
  [Ui]::ClientToScreen($hwnd, [ref]$pt) | Out-Null
  $map = @{
    "hostTab"     = @(152, 143); "joinTab" = @(297, 143); "browseTab" = @(442, 143)
    "startHost"   = @(192, 261); "hostPass" = @(272, 199)
    "codeField"   = @(232, 200); "joinBtn" = @(162, 264)
    "publicToggle"= @(80, 233); "leave" = @(375, 199)
  }
  $u = $map[$UiClick]
  if ($u) {
    $sx = $pt.X + [int]($u[0] * $scale)
    $sy = $pt.Y + [int]($u[1] * $scale)
    [Ui]::Click($sx, $sy)
    "clicked $UiClick at $sx,$sy (scale $scale)"
    Start-Sleep -Milliseconds $Wait
  }
}

if ($Shot -ne "") {
  $hwnd = $hwnd
  $rect = New-Object Ui+RECT
  [Ui]::GetClientRect($hwnd, [ref]$rect) | Out-Null
  $w = $rect.Right - $rect.Left
  $h = $rect.Bottom - $rect.Top
  if ($w -lt 10) { $w = 1280; $h = 720 }
  $bmp = New-Object System.Drawing.Bitmap $w, $h
  $gfx = [System.Drawing.Graphics]::FromImage($bmp)
  $hdc = $gfx.GetHdc()
  [Ui]::PrintWindow($hwnd, $hdc, 2) | Out-Null
  $gfx.ReleaseHdc($hdc)
  $bmp.Save($Shot)
  "saved $Shot ${w}x${h}"
}

"foreground: " + [Ui]::Title()

