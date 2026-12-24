# Screen size, scale and capture of a CI runner's own screen. Never run on a developer's computer.
Add-Type -AssemblyName System.Drawing
if (-not ('CiScreen' -as [type])) {
    Add-Type @'
using System;
using System.Runtime.InteropServices;
public static class CiScreen {
    [DllImport("user32.dll")] public static extern bool SetProcessDpiAwarenessContext(IntPtr value);
    [DllImport("user32.dll")] public static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")] public static extern uint GetDpiForSystem();
    [DllImport("user32.dll", SetLastError = true)] public static extern bool SystemParametersInfo(uint action, int param, IntPtr vparam, uint flags);
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct DEVMODE {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmDeviceName;
        public short dmSpecVersion, dmDriverVersion, dmSize, dmDriverExtra;
        public int dmFields, dmPositionX, dmPositionY, dmDisplayOrientation, dmDisplayFixedOutput;
        public short dmColor, dmDuplex, dmYResolution, dmTTOption, dmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmFormName;
        public short dmLogPixels;
        public int dmBitsPerPel, dmPelsWidth, dmPelsHeight, dmDisplayFlags, dmDisplayFrequency,
            dmICMMethod, dmICMIntent, dmMediaType, dmDitherType, dmReserved1, dmReserved2, dmPanningWidth, dmPanningHeight;
    }
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern bool EnumDisplaySettings(string device, int mode, ref DEVMODE dm);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int ChangeDisplaySettings(ref DEVMODE dm, int flags);
    public static int SetResolution(int w, int h) {
        var dm = new DEVMODE(); dm.dmSize = (short)Marshal.SizeOf(typeof(DEVMODE));
        EnumDisplaySettings(null, -1, ref dm);
        dm.dmPelsWidth = w; dm.dmPelsHeight = h; dm.dmFields = 0x80000 | 0x100000;
        return ChangeDisplaySettings(ref dm, 1);
    }
}
'@
}
[void][CiScreen]::SetProcessDpiAwarenessContext([IntPtr]-4)

function Get-ScreenInfo { "$([CiScreen]::GetSystemMetrics(0))x$([CiScreen]::GetSystemMetrics(1)), dpi $([CiScreen]::GetDpiForSystem())" }
function Set-ScreenSize([int]$w, [int]$h) { "ChangeDisplaySettings: $([CiScreen]::SetResolution($w, $h))"; Start-Sleep 2 }
# SPI_SETLOGICALDPIOVERRIDE: steps above the recommended scale of the display (100, 125, 150 ...).
function Set-ScreenScale([int]$percent) {
    $steps = @{ 100 = 0; 125 = 1; 150 = 2; 175 = 3 }[$percent]
    "SPI_SETLOGICALDPIOVERRIDE: $([CiScreen]::SystemParametersInfo(0x009F, $steps, [IntPtr]::Zero, 1))"
}
function Save-Screen([string]$file) {
    $w = [CiScreen]::GetSystemMetrics(0); $h = [CiScreen]::GetSystemMetrics(1)
    $bmp = New-Object Drawing.Bitmap $w, $h
    $g = [Drawing.Graphics]::FromImage($bmp)
    $g.CopyFromScreen(0, 0, 0, 0, $bmp.Size)
    # The background leaves two lines at the bottom (see Show-Background): the line above is repeated over them.
    if ($script:background) { foreach ($y in ($h - 3), ($h - 2), ($h - 1)) { $g.DrawImage($bmp, [Drawing.Rectangle]::new(0, $y, $w, 1), 0, ($h - 4), $w, 1, [Drawing.GraphicsUnit]::Pixel) } }
    $g.Dispose()
    $bmp.Save($file, [Drawing.Imaging.ImageFormat]::Png); $bmp.Dispose()
    "$file (${w}x$h)"
}

# The runner's desktop for pictures: notifications on (a new Windows image starts with "Do not disturb"), a plain background over
# the desktop icons and the runner's console, and no taskbar.
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes, System.Windows.Forms
if (-not ('CiKeys' -as [type])) {
    Add-Type @'
using System;
using System.Runtime.InteropServices;
public static class CiKeys {
    [DllImport("user32.dll")] public static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);
    public static void Chord(byte a, byte b) { keybd_event(a,0,0,UIntPtr.Zero); keybd_event(b,0,0,UIntPtr.Zero); keybd_event(b,0,2,UIntPtr.Zero); keybd_event(a,0,2,UIntPtr.Zero); }
    [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] public static extern void mouse_event(uint flags, int dx, int dy, int data, UIntPtr extra);
    public static void Click(int x, int y) { SetCursorPos(x, y); System.Threading.Thread.Sleep(200); mouse_event(2,0,0,0,UIntPtr.Zero); mouse_event(4,0,0,0,UIntPtr.Zero); }
    [DllImport("user32.dll")] public static extern int GetWindowLong(IntPtr h, int index);
    [DllImport("user32.dll")] public static extern int SetWindowLong(IntPtr h, int index, int value);
    public static void Key(byte a) { keybd_event(a,0,0,UIntPtr.Zero); keybd_event(a,0,2,UIntPtr.Zero); }
    [StructLayout(LayoutKind.Sequential)] public struct APPBARDATA { public int cbSize; public IntPtr hWnd; public uint uCallbackMessage, uEdge; public int l, t, r, b; public IntPtr lParam; }
    [DllImport("shell32.dll")] public static extern IntPtr SHAppBarMessage(uint msg, ref APPBARDATA data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr FindWindow(string cls, string title);
    public static void AutoHideTaskbar() {
        var d = new APPBARDATA(); d.cbSize = Marshal.SizeOf(typeof(APPBARDATA)); d.hWnd = FindWindow("Shell_TrayWnd", null); d.lParam = (IntPtr)1;
        SHAppBarMessage(10, ref d);
    }
}
'@
}

function Get-Buttons {
    [Windows.Automation.AutomationElement]::RootElement.FindAll([Windows.Automation.TreeScope]::Descendants,
        (New-Object Windows.Automation.PropertyCondition ([Windows.Automation.AutomationElement]::ControlTypeProperty), ([Windows.Automation.ControlType]::Button)))
}

# The taskbar's clock button opens the notification centre, which has the "Do not disturb" button.
function Disable-DoNotDisturb {
    $key = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Notifications\Settings'
    New-Item $key -Force | Out-Null
    Set-ItemProperty $key NOC_GLOBAL_SETTING_TOASTS_ENABLED 1 -Type DWord
    $clock = Get-Buttons | Where-Object { $_.Current.Name -like 'Notifications*Do not disturb on*' } | Select-Object -First 1
    if (-not $clock) { 'do not disturb is not on'; return }
    $r = $clock.Current.BoundingRectangle
    [CiKeys]::Click([int]($r.X + $r.Width / 2), [int]($r.Y + $r.Height / 2))
    Start-Sleep 4
    Save-Screen "$($script:probeDir)centre.png"
    # The panel's "Do not disturb" button is not in the automation tree of this image: it sits at a fixed place (1920x1080, 150 %).
    [CiKeys]::Click(1857, 509)
    Start-Sleep 3
    Save-Screen "$($script:probeDir)centre-after.png"
    [CiKeys]::Key(0x1B)
    Start-Sleep 1
    Get-Buttons | Where-Object { $_.Current.Name -like 'Notifications*' } | ForEach-Object { "now: $($_.Current.Name)" }
    [void][CiKeys]::SetCursorPos(0, 500)
}

# A borderless window in one colour over the whole screen, in its own process (the app windows go above it).
function Show-Background([string]$color = '#1F2733') {
    [CiKeys]::Chord(0x5B, 0x44)   # Win+D: everything else out of the way
    Start-Sleep 1
    $code = @"
Add-Type -AssemblyName System.Windows.Forms, System.Drawing
`$f = New-Object System.Windows.Forms.Form
`$f.FormBorderStyle = 'None'; `$f.ShowInTaskbar = `$false; `$f.StartPosition = 'Manual'
# Two lines short of the screen: a window that covers all of it counts as "full screen", and Windows silences notifications then.
`$b = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds; `$b.Height -= 2; `$f.Bounds = `$b
`$f.BackColor = [System.Drawing.ColorTranslator]::FromHtml('$color')
[System.Windows.Forms.Application]::Run(`$f)
"@
    $encoded = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($code))
    $script:background = Start-Process pwsh -ArgumentList '-NoProfile', '-WindowStyle', 'Hidden', '-EncodedCommand', $encoded -PassThru
    Start-Sleep 3
    [CiKeys]::AutoHideTaskbar()
    Start-Sleep 1
}
