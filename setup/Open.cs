using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;

[assembly: AssemblyTitle("TermoGauge")]
[assembly: AssemblyProduct("TermoGauge")]
[assembly: AssemblyCompany("Bergoblin")]
[assembly: AssemblyVersion("1.0.0.0")]

/// <summary>What the shortcuts open. It runs the task that Setup created, which starts TermoGauge without a question about rights.</summary>
public static class Open
{
    public static void Main()
    {
        try
        {
            using (Process p = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "schtasks.exe"), "/Run /TN \"TermoGauge open\"") { UseShellExecute = false, CreateNoWindow = true }))
                if (p.WaitForExit(15000) && p.ExitCode == 0) return;
        }
        catch (Exception) { }
        // Without the task, for example for another person on this PC, Windows asks as usual.
        try { Process.Start(new ProcessStartInfo(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "TermoGauge.exe")) { UseShellExecute = true }); }
        catch (System.ComponentModel.Win32Exception) { }   // The person said no.
    }
}
