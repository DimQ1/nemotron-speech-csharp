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
