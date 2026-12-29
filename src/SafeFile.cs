using System;
using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading;

namespace TermoGauge
{
    /// <summary>
    /// Writing for an app that runs as administrator. A folder or a file that is a link to somewhere else is refused,
    /// so that no other program can use this one to overwrite what it could not touch by itself.
    /// </summary>
    public static class SafeFile
    {
        private static bool IsLink(string path)
        {
            try { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; }
            catch (FileNotFoundException) { return false; }
            catch (DirectoryNotFoundException) { return false; }
        }

        /// <summary>Makes sure that a file of ours can be written there.</summary>
        public static void Check(string file)
        {
            string folder = Path.GetDirectoryName(file);
            if (IsLink(folder) || IsLink(file)) throw new IOException("A link stands where a file of TermoGauge should be: " + file);
            Directory.CreateDirectory(folder);
        }

        /// <summary>All or nothing: whoever reads never finds half a file.</summary>
        public static void Write(string file, string text)
        {
            Check(file);
            string temp = file + ".tmp";
            Check(temp);
            File.WriteAllText(temp, text, Encoding.UTF8);
            // An antivirus or a backup can hold the file for a moment.
            for (int left = 5; ; left--)
                try { if (File.Exists(file)) File.Replace(temp, file, null); else File.Move(temp, file); break; }
                catch (IOException) { if (left == 0) throw; Thread.Sleep(80); }
        }

        /// <summary>The folder for what belongs to the PC. Only administrators may change it; anyone may read it.</summary>
        public static void Protect(string folder)
        {
            if (IsLink(folder)) throw new IOException("The shared folder is a link: " + folder);
            if (Environment.OSVersion.Platform != PlatformID.Win32NT) { Directory.CreateDirectory(folder); return; }   // Only the tests run elsewhere.
            var rules = new DirectorySecurity();
            rules.SetAccessRuleProtection(true, false);
            const InheritanceFlags all = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
            var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
            rules.SetOwner(admins);
            rules.AddAccessRule(new FileSystemAccessRule(admins, FileSystemRights.FullControl, all, PropagationFlags.None, AccessControlType.Allow));
            rules.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), FileSystemRights.FullControl, all, PropagationFlags.None, AccessControlType.Allow));
            rules.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null), FileSystemRights.ReadAndExecute, all, PropagationFlags.None, AccessControlType.Allow));
            if (Directory.Exists(folder)) Directory.SetAccessControl(folder, rules); else Directory.CreateDirectory(folder, rules);
        }
    }
}
