using System;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography.X509Certificates;
using System.Xml;
using TermoGauge.Setup;

/// <summary>The parts of the installer that an attacker would aim at.</summary>
static class SetupTests
{
    static int _failures;
    static void Check(string name, bool ok) { Console.WriteLine((ok ? "ok   " : "FAIL ") + name); if (!ok) _failures++; }

    public static int Main()
    {
        string box = Path.Combine(Path.GetTempPath(), "setup-test-" + Guid.NewGuid()), into = Path.Combine(box, "app");
        Directory.CreateDirectory(box);
        foreach (string evil in new[] { "../evil.txt", "..\\evil.txt", "a/../../evil.txt", "/evil-absolute.txt" })
        {
            var zip = new MemoryStream();
            using (var a = new ZipArchive(zip, ZipArchiveMode.Create, true)) using (var w = new StreamWriter(a.CreateEntry(evil).Open())) w.Write("evil");
            zip.Position = 0;
            try { Installer.CopyFiles(zip, into); } catch (IOException) { }
            Check("Attack: a package cannot leave its folder with " + evil, !File.Exists(Path.Combine(box, "evil.txt")) && !File.Exists("/evil-absolute.txt"));
        }
        Check("Signer: the author is recognized", Installer.IsSigner(new X500DistinguishedName("CN=namazso, O=namazso, C=HU")));
        Check("Attack: a name that only contains the author's is not him", !Installer.IsSigner(new X500DistinguishedName("CN=\"Evil, O=namazso, x\", O=Evil Ltd, C=XX")) && !Installer.IsSigner(new X500DistinguishedName("CN=\"O=namazso\", O=Evil")) && !Installer.IsSigner(new X500DistinguishedName("O=namazso2")));
        var task = new XmlDocument(); task.LoadXml(Installer.TaskXml("S-1\"><x/>&", "C:\\a & b\\<x>.exe", "--quiet", true).Replace("UTF-16", "UTF-8"));
        Check("Attack: a strange name cannot add anything to the task", task.GetElementsByTagName("x").Count == 0 && task.GetElementsByTagName("Exec").Count == 1);
        int tries = 0; Installer.Patiently(() => { if (++tries < 3) throw new IOException("busy"); }, 5, 1);
        bool gaveUp = false; int asked = 0; try { Installer.Patiently(() => { asked++; throw new UnauthorizedAccessException(); }, 4, 1); } catch (UnauthorizedAccessException) { gaveUp = true; }
        Check("A file that is held for a moment is waited for, but not forever", tries == 3 && gaveUp && asked == 4);
        Directory.CreateDirectory(Path.Combine(into, "ui")); File.WriteAllText(Path.Combine(into, "ui", "old.js"), "old"); File.WriteAllText(Path.Combine(into, "app.exe"), "a longer old one");
        var update = new MemoryStream();
        using (var a = new ZipArchive(update, ZipArchiveMode.Create, true)) foreach (string name in new[] { "app.exe", "ui/new.js" }) using (var w = new StreamWriter(a.CreateEntry(name).Open())) w.Write("new");
        update.Position = 0; Installer.CopyFiles(update, into);
        Check("An update leaves nothing of the old version", File.ReadAllText(Path.Combine(into, "app.exe")) == "new" && File.Exists(Path.Combine(into, "ui", "new.js")) && !File.Exists(Path.Combine(into, "ui", "old.js")));
        Directory.Delete(box, true);
        return _failures;
    }
}
