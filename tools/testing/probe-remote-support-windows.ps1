# Read-only, interactive Windows lab probe. No clipboard, audio buffer or account access.
[CmdletBinding()]
param(
    [ValidateRange(0,2147483647)][int]$NotepadProcessId = 0,
    [ValidateRange(0,10)][int]$Copies = 1,
    [string]$MeterEndpoint = '',
    [ValidateRange(1,30)][int]$Seconds = 5
)
$ErrorActionPreference = 'Stop'
if ($env:OS -ne 'Windows_NT') { throw 'Run in the selected interactive Windows test logon.' }
$session = (Get-Process -Id $PID).SessionId
if ($session -eq 0) { throw 'Interactive logon required.' }
[pscustomobject]@{
    WindowsBuild = [Environment]::OSVersion.Version.ToString()
    Session = $session
    RecordingPolicy = Get-ItemPropertyValue -Path 'HKLM:\SOFTWARE\Policies\Microsoft\Windows NT\Terminal Services' -Name fDisableAudioCapture -ErrorAction SilentlyContinue
    ListenerRestriction = Get-ItemPropertyValue -Path 'HKLM:\SYSTEM\CurrentControlSet\Control\Terminal Server\WinStations\RDP-Tcp' -Name fDisableAudioCapture -ErrorAction SilentlyContinue
}

if ($NotepadProcessId) {
    $editor = Get-Process -Id $NotepadProcessId
    if ($editor.ProcessName -ne 'Notepad' -or $editor.SessionId -ne $session -or !$editor.MainWindowHandle) {
        throw 'Specify a visible disposable Notepad process in this logon.'
    }
    Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
    $root = [System.Windows.Automation.AutomationElement]::FromHandle($editor.MainWindowHandle)
    $textPattern = [System.Windows.Automation.TextPattern]::Pattern
    $document = $root.FindFirst([System.Windows.Automation.TreeScope]::Descendants,
        [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::ControlTypeProperty,
            [System.Windows.Automation.ControlType]::Document))
    if (!$document) {
        $document = $root.FindFirst([System.Windows.Automation.TreeScope]::Descendants,
            [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::ControlTypeProperty,
                [System.Windows.Automation.ControlType]::Edit))
    }
    if (!$document) { throw 'No UI Automation editor. Verify the test document manually.' }
    $pattern = $document.GetCurrentPattern($textPattern)
    $actual = $pattern.DocumentRange.GetText(4096).Replace("`r`n", "`n")
    # RichEdit may append a single virtual final paragraph marker.
    if ($actual.EndsWith("`r")) { $actual = $actual.Substring(0, $actual.Length - 1) }
    $actual = $actual.Replace("`r", "`n")
    $sample = 'caf' + [char]0xE9 + "`t" + [char]::ConvertFromUtf32(0x1F310) + "`nsecond line"
    $expected = $sample * $Copies
    if (![string]::Equals($actual, $expected, [StringComparison]::Ordinal)) {
        throw 'Notepad content differs from the synthetic fixture. Check the document locally.'
    }
    Write-Output "Notepad exact match ($Copies copies)"
}

if (-not ('LabRecordingInputs' -as [type])) {
Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
using System.Threading;

public static class LabRecordingInputs {
    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    private class Enumerator { }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDevices { void EnumAudioEndpoints(int flow, uint state, out ICollection list); }
    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-C0A76B8E6F65"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ICollection {
        void GetCount(out uint count);
        void Item(uint index, out IDevice item);
    }
    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDevice {
        void Activate(ref Guid iid, uint context, IntPtr parameters, [MarshalAs(UnmanagedType.IUnknown)] out object device);
        void OpenPropertyStore(uint mode, out IProperties store);
        void GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
    }
    [StructLayout(LayoutKind.Sequential)] private struct Key { public Guid Format; public uint Property; }
    [StructLayout(LayoutKind.Explicit, Size=24)] private struct Value {
        [FieldOffset(0)] public ushort Type;
        [FieldOffset(8)] public IntPtr Pointer;
    }
    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IProperties {
        void GetCount(out uint count);
        void GetAt(uint index, out Key key);
        void GetValue(ref Key key, out Value value);
    }
    [DllImport("ole32.dll")] private static extern int PropVariantClear(ref Value value);
    [ComImport, Guid("C02216F6-8C67-4B5B-9D00-D008E73E0064"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMeter { void GetPeakValue(out float value); }

    public static void Check(string selected, int seconds) {
        var enumerator = (IDevices)new Enumerator();
        ICollection list;
        enumerator.EnumAudioEndpoints(1, 1, out list); // eCapture, ACTIVE
        uint count;
        list.GetCount(out count);
        Console.WriteLine("Active recording endpoints: " + count);
        bool found = false;
        for (uint i = 0; i < count; i++) {
            IDevice device;
            list.Item(i, out device);
            string id;
            device.GetId(out id);
            IProperties properties;
            device.OpenPropertyStore(0, out properties);
            var key = new Key { Format = new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"), Property = 14 };
            Value value;
            properties.GetValue(ref key, out value);
            try {
                Console.WriteLine("{0}  {1}", id, value.Type == 31 ? Marshal.PtrToStringUni(value.Pointer) : "(unnamed)");
            } finally { PropVariantClear(ref value); }
            if (!String.Equals(id, selected, StringComparison.Ordinal)) continue;
            found = true;
            var iid = typeof(IMeter).GUID;
            object obj;
            device.Activate(ref iid, 23, IntPtr.Zero, out obj);
            var meter = (IMeter)obj;
            float peak = 0;
            for (int tick = 0; tick < seconds * 20; tick++) {
                float level;
                meter.GetPeakValue(out level);
                peak = Math.Max(level, peak);
                Thread.Sleep(50);
            }
            Console.WriteLine("Maximum endpoint meter, 0 to 1: " + peak.ToString("F4"));
        }
        if (!String.IsNullOrEmpty(selected) && !found) throw new InvalidOperationException("Endpoint absent from this logon.");
    }
}
'@
}
[LabRecordingInputs]::Check($MeterEndpoint, $Seconds)
