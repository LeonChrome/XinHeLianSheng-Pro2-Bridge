# Run in a fresh Windows PowerShell process. Compare two idle runs with
# the assistant connected and fully exited. Do not touch the mouse.
# Only aggregate mouse counts and VID/PID are printed, never device paths.
# No raw events does not rule out software-generated input.
[CmdletBinding()]
param([ValidateRange(1,120)][int]$Seconds = 15)
$ErrorActionPreference = 'Stop'

if (-not ('Pro2MouseProbe' -as [type])) {
Add-Type -ReferencedAssemblies System.Windows.Forms -TypeDefinition @'
using System;
using System.ComponentModel;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Forms;

public sealed class Pro2MouseProbe : NativeWindow
{
    [StructLayout(LayoutKind.Sequential)]
    struct Device { public ushort Page, Usage; public uint Flags; public IntPtr Target; }
    [StructLayout(LayoutKind.Sequential)]
    struct Header { public uint Type, Size; public IntPtr Source, Param; }
    [StructLayout(LayoutKind.Sequential)]
    struct LastInput { public uint Size, Tick; }
    [DllImport("user32.dll")]
    static extern bool GetLastInputInfo(ref LastInput info);
    [DllImport("user32.dll", SetLastError=true)]
    static extern bool RegisterRawInputDevices(Device[] devices, uint count, uint size);
    [DllImport("user32.dll")]
    static extern uint GetRawInputData(IntPtr input, uint command, IntPtr data, ref uint size, uint header);
    [DllImport("user32.dll", CharSet=CharSet.Unicode)]
    static extern uint GetRawInputDeviceInfo(IntPtr device, uint command, StringBuilder name, ref uint size);

    class Counts { public int Total, Zero; }
    readonly Dictionary<IntPtr, Counts> counts = new Dictionary<IntPtr, Counts>();
    readonly int header = Marshal.SizeOf(typeof(Header));
    int errors;

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == 0x00FF) // WM_INPUT
        {
            uint size = (uint)(header + 24); // RAWMOUSE
            IntPtr data = Marshal.AllocHGlobal((int)size);
            try
            {
                uint read = GetRawInputData(m.LParam, 0x10000003, data, ref size, (uint)header);
                if (read == uint.MaxValue || read < header + 24) errors++;
                else if (Marshal.ReadInt32(data) == 0) // RIM_TYPEMOUSE
                {
                    IntPtr source = Marshal.ReadIntPtr(data, 8);
                    Counts c;
                    if (!counts.TryGetValue(source, out c)) counts[source] = c = new Counts();
                    c.Total++;
                    // Relative packet with no button/wheel flags and zero X/Y.
                    if ((Marshal.ReadInt16(data, header) & 1) == 0 &&
                        Marshal.ReadInt16(data, header + 4) == 0 &&
                        Marshal.ReadInt32(data, header + 12) == 0 &&
                        Marshal.ReadInt32(data, header + 16) == 0) c.Zero++;
                }
            }
            finally { Marshal.FreeHGlobal(data); }
        }
        base.WndProc(ref m);
    }

    static string Label(IntPtr source)
    {
        uint size = 1024;
        var name = new StringBuilder((int)size);
        if (GetRawInputDeviceInfo(source, 0x20000007, name, ref size) != uint.MaxValue)
        {
            var match = Regex.Match(name.ToString(), @"VID_[0-9A-F]{4}&PID_[0-9A-F]{4}", RegexOptions.IgnoreCase);
            if (match.Success) return match.Value;
        }
        return "unknown";
    }

    public void Run(int seconds)
    {
        CreateHandle(new CreateParams());
        var list = new Device[] { new Device { Page=1, Usage=2, Flags=0x100, Target=Handle } };
        uint size = (uint)Marshal.SizeOf(typeof(Device));
        bool active = false;
        var last = new LastInput { Size = (uint)Marshal.SizeOf(typeof(LastInput)) };
        int changes = 0;
        try
        {
            active = RegisterRawInputDevices(list, 1, size);
            if (!active) throw new Win32Exception();
            if (!GetLastInputInfo(ref last)) throw new InvalidOperationException("GetLastInputInfo failed");
            var watch = System.Diagnostics.Stopwatch.StartNew();
            while (watch.Elapsed.TotalSeconds < seconds)
            {
                Application.DoEvents();
                uint prior = last.Tick;
                if (!GetLastInputInfo(ref last)) throw new InvalidOperationException("GetLastInputInfo failed");
                if (prior != last.Tick) changes++; // sampled changes, not an event count
                System.Threading.Thread.Sleep(5);
            }
        }
        finally
        {
            if (active)
            {
                list[0].Flags = 1; // RIDEV_REMOVE
                list[0].Target = IntPtr.Zero;
                RegisterRawInputDevices(list, 1, size);
            }
            DestroyHandle();
        }
        Console.WriteLine("Seconds={0} Devices={1} ReadErrors={2}", seconds, counts.Count, errors);
        Console.WriteLine("LastInputTickChanges (all input)={0}", changes);
        int index = 0;
        foreach (var pair in counts)
            Console.WriteLine("Mouse#{0} {1} Reports={2} ZeroRelative={3}",
                ++index, Label(pair.Key), pair.Value.Total, pair.Value.Zero);
    }
}
'@
}
[Pro2MouseProbe]::new().Run($Seconds)
