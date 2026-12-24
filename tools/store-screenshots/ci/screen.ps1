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
    $g.CopyFromScreen(0, 0, 0, 0, $bmp.Size); $g.Dispose()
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

function Disable-DoNotDisturb {
    $key = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Notifications\Settings'
    New-Item $key -Force | Out-Null
    Set-ItemProperty $key NOC_GLOBAL_SETTING_TOASTS_ENABLED 1 -Type DWord
    [CiKeys]::Chord(0x5B, 0x4E)   # Win+N: the notification centre
    Start-Sleep 3
    $root = [Windows.Automation.AutomationElement]::RootElement
    $byName = New-Object Windows.Automation.PropertyCondition ([Windows.Automation.AutomationElement]::NameProperty), 'Do not disturb'
    $found = $false
    foreach ($el in $root.FindAll([Windows.Automation.TreeScope]::Descendants, $byName)) {
        $p = $null
        if ($el.TryGetCurrentPattern([Windows.Automation.TogglePattern]::Pattern, [ref]$p)) {
            "do not disturb: $($p.Current.ToggleState)"
            if ($p.Current.ToggleState -eq 'On') { $p.Toggle(); "switched off" }
            $found = $true; break
        }
        "found [$($el.Current.ControlType.ProgrammaticName)] $($el.Current.ClassName)"
        if ($el.TryGetCurrentPattern([Windows.Automation.InvokePattern]::Pattern, [ref]$p)) { $p.Invoke(); $found = $true; "invoked"; break }
    }
    if (-not $found) {
        'no Do not disturb control; buttons seen:'
        $all = $root.FindAll([Windows.Automation.TreeScope]::Descendants, (New-Object Windows.Automation.PropertyCondition ([Windows.Automation.AutomationElement]::ControlTypeProperty), ([Windows.Automation.ControlType]::Button)))
        $all | ForEach-Object { "  $($_.Current.Name)" } | Select-Object -First 60
    }
    Start-Sleep 1
    [CiKeys]::Key(0x1B)
    Start-Sleep 1
}

# A borderless window in one colour over the whole screen, in its own process (the app windows go above it).
function Show-Background([string]$color = '#1F2733') {
    [CiKeys]::Chord(0x5B, 0x44)   # Win+D: everything else out of the way
    Start-Sleep 1
    $code = @"
Add-Type -AssemblyName System.Windows.Forms, System.Drawing
`$f = New-Object System.Windows.Forms.Form
`$f.FormBorderStyle = 'None'; `$f.ShowInTaskbar = `$false; `$f.StartPosition = 'Manual'
`$f.Bounds = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds
`$f.BackColor = [System.Drawing.ColorTranslator]::FromHtml('$color')
[System.Windows.Forms.Application]::Run(`$f)
"@
    $encoded = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($code))
    $script:background = Start-Process pwsh -ArgumentList '-NoProfile', '-WindowStyle', 'Hidden', '-EncodedCommand', $encoded -PassThru
    Start-Sleep 3
    [CiKeys]::AutoHideTaskbar()
    Start-Sleep 1
}
