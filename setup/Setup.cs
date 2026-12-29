using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: AssemblyTitle("TermoGauge Setup")]
[assembly: AssemblyProduct("TermoGauge")]
[assembly: AssemblyCompany("Bergoblin")]
[assembly: AssemblyVersion("1.0.0.0")]
[assembly: System.Runtime.InteropServices.DefaultDllImportSearchPaths(System.Runtime.InteropServices.DllImportSearchPath.System32)]   // Never a library that someone left next to the program.

namespace TermoGauge.Setup
{
    /// <summary>
    /// Installs TermoGauge for this PC and starts it with Windows for the person who installs it.
    /// Without the program inside, the same code is the uninstaller.
    /// </summary>
    public static class Program
    {
        [STAThread]
        public static void Main(string[] args)
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new SetupWindow(Assembly.GetExecutingAssembly().GetManifestResourceStream("payload.zip") != null));
        }
    }

    public static class Words
    {
        private static readonly int At = Math.Max(0, Array.IndexOf(new[] { "en", "es", "pt" }, System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName));
        /// <summary>English, Spanish, Brazilian Portuguese.</summary>
        public static string Say(string en, string es, string pt) { return new[] { en, es, pt }[At]; }
    }

    /// <summary>A step that cannot go on, with words for the person.</summary>
    public sealed class SetupProblem : Exception { public SetupProblem(string message) : base(message) { } }

    public static class Installer
    {
        public const string Name = "TermoGauge";
        private const string PawnIoFile = "https://github.com/namazso/PawnIO.Setup/releases/latest/download/PawnIO_setup.exe", PawnIoSigner = "O=namazso";
        private const string PawnIo220 = "1f519a22e47187f70a1379a48ca604981c4fcf694f4e65b734aaa74a9fba3032";   // SHA-256 of version 2.2.0, checked by hand.
        private const string UninstallKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Bergoblin.TermoGauge";
        private const string AtLogon = "TermoGauge at sign-in", OnRequest = "TermoGauge open";
        public static readonly string Folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), Name);
        private static string Exe { get { return Path.Combine(Folder, "TermoGauge.exe"); } }
        private static string[] Shortcuts
        {
            get { return new[] { Environment.SpecialFolder.CommonPrograms, Environment.SpecialFolder.CommonDesktopDirectory }.Select(f => Path.Combine(Environment.GetFolderPath(f), Name + ".lnk")).ToArray(); }
        }

        // ---- What is already there ----

        public static bool HasPawnIo()
        {
            using (RegistryKey k = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\PawnIO")) return k != null;
        }

        /// <summary>Asks a running copy to leave, so that it gives the fans back to the BIOS. It is never ended by force: its guard would set the fans to full speed.</summary>
        public static bool CloseApp()
        {
            try { using (EventWaitHandle exit = EventWaitHandle.OpenExisting(@"Local\Bergoblin." + Name + ".Exit")) exit.Set(); }
            catch (WaitHandleCannotBeOpenedException) { }
            catch (UnauthorizedAccessException) { }
            for (int i = 0; i < 60; i++) { if (!IsRunning()) return true; Thread.Sleep(250); }
            return !IsRunning();
        }

        private static bool IsRunning()
        {
            Process[] all = Process.GetProcessesByName(Name);
            foreach (Process p in all) p.Dispose();
            return all.Length > 0;
        }

        /// <summary>An antivirus, or the last breath of a program that just closed, can hold a file for a moment.</summary>
        public static void Patiently(Action action, int tries = 24, int wait = 250)
        {
            for (int left = tries; ; left--)
                try { action(); return; }
                catch (IOException) { if (left <= 1) throw; Thread.Sleep(wait); }
                catch (UnauthorizedAccessException) { if (left <= 1) throw; Thread.Sleep(wait); }
        }

        private static void DeleteFolder(string path) { Patiently(() => { if (Directory.Exists(path)) Directory.Delete(path, true); }); }

        // ---- Installing ----

        public static void CopyFiles(Stream payload, string folder)
        {
            Directory.CreateDirectory(folder);
            foreach (string old in new[] { "ui", "lib" }) DeleteFolder(Path.Combine(folder, old));
            string root = Path.GetFullPath(folder) + Path.DirectorySeparatorChar;
            using (var zip = new ZipArchive(payload, ZipArchiveMode.Read))
                foreach (ZipArchiveEntry entry in zip.Entries)
                {
                    string to = Path.GetFullPath(Path.Combine(root, entry.FullName.Replace('/', Path.DirectorySeparatorChar)));
                    if (!to.StartsWith(root, StringComparison.OrdinalIgnoreCase)) throw new IOException("Bad path in the package");
                    if (entry.Name == "") { Directory.CreateDirectory(to); continue; }
                    Directory.CreateDirectory(Path.GetDirectoryName(to));
                    Patiently(() => { using (Stream from = entry.Open()) using (var file = new FileStream(to, FileMode.Create)) from.CopyTo(file); });
                }
        }

        /// <summary>
        /// A new folder inside Program Files. The usual temporary folder will not do: any program of this person could change a file there
        /// between its check and its use, and it would then run with administrator rights.
        /// </summary>
        private static string Private() { return Directory.CreateDirectory(Path.Combine(Folder, "setup-" + Guid.NewGuid().ToString("N"))).FullName; }

        /// <summary>Gets the driver from its author's page, and runs it only if its signature is whole and his.</summary>
        public static void InstallPawnIo()
        {
            string folder = Private(), file = Path.Combine(folder, "PawnIO_setup.exe");
            try
            {
                ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
                try { using (var web = new WebClient()) web.DownloadFile(PawnIoFile, file); }
                catch (WebException) { throw new SetupProblem(Words.Say("PawnIO could not be downloaded. Check your internet connection and try again.", "No se pudo descargar PawnIO. Revisa tu conexión a internet e inténtalo de nuevo.", "Não foi possível baixar o PawnIO. Verifique sua conexão com a internet e tente de novo.")); }
                // Kept open for reading, so that nobody can change the file between the check and the start.
                using (new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    if (!IsGenuine(file))
                        throw new SetupProblem(Words.Say("The PawnIO download could not be proved genuine, so it was not run.", "No se pudo comprobar que la descarga de PawnIO sea auténtica, así que no se ejecutó.", "Não foi possível comprovar que o download do PawnIO é autêntico, então não foi executado."));
                    int code = Run(file, "-install -silent", 120000);
                    if (code != 0 && code != 3010) throw new SetupProblem(Words.Say("PawnIO could not be installed. Code: ", "No se pudo instalar PawnIO. Código: ", "Não foi possível instalar o PawnIO. Código: ") + code);
                }
            }
            finally { try { Directory.Delete(folder, true); if (!Directory.EnumerateFileSystemEntries(Folder).Any()) Directory.Delete(Folder); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
        }

        private static bool IsGenuine(string file)
        {
            using (var sha = System.Security.Cryptography.SHA256.Create()) using (var data = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read))
                if (BitConverter.ToString(sha.ComputeHash(data)).Replace("-", "").ToLowerInvariant() == PawnIo220) return true;
            return Signature.IsWhole(file) && IsSigner(new X500DistinguishedName(X509Certificate.CreateFromSignedFile(file).Subject));
        }

        /// <summary>One field to a line, so that a name with commas in it cannot pass for the author's.</summary>
        public static bool IsSigner(X500DistinguishedName name) { return name.Decode(X500DistinguishedNameFlags.UseNewLines).Split('\n').Any(p => p.Trim() == PawnIoSigner); }

        /// <summary>
        /// Two scheduled tasks, because Windows starts them with the rights that the sensors need without asking every time.
        /// This is safe because only an administrator can change files in Program Files.
        /// </summary>
        public static void CreateTasks(bool withWindows)
        {
            RemoveTask(AtLogon);
            if (withWindows) CreateTask(AtLogon, "--quiet", true);
            CreateTask(OnRequest, "", false);
        }

        public static string TaskXml(string user, string exe, string arguments, bool atLogon)
        {
            Func<string, string> safe = System.Security.SecurityElement.Escape;
            return "<?xml version=\"1.0\" encoding=\"UTF-16\"?>\r\n<Task version=\"1.2\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\">"
                + "<RegistrationInfo><Author>Bergoblin</Author><Description>Opens TermoGauge.</Description></RegistrationInfo>"
                + "<Triggers>" + (atLogon ? "<LogonTrigger><Enabled>true</Enabled><UserId>" + safe(user) + "</UserId></LogonTrigger>" : "") + "</Triggers>"
                + "<Principals><Principal id=\"Author\"><UserId>" + safe(user) + "</UserId><LogonType>InteractiveToken</LogonType><RunLevel>HighestAvailable</RunLevel></Principal></Principals>"
                + "<Settings><MultipleInstancesPolicy>Parallel</MultipleInstancesPolicy><DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries><StopIfGoingOnBatteries>false</StopIfGoingOnBatteries><AllowHardTerminate>false</AllowHardTerminate>"
                + "<IdleSettings><StopOnIdleEnd>false</StopOnIdleEnd><RestartOnIdle>false</RestartOnIdle></IdleSettings><AllowStartOnDemand>true</AllowStartOnDemand><Enabled>true</Enabled><ExecutionTimeLimit>PT0S</ExecutionTimeLimit><Priority>5</Priority></Settings>"
                + "<Actions Context=\"Author\"><Exec><Command>" + safe(exe) + "</Command>" + (arguments == "" ? "" : "<Arguments>" + safe(arguments) + "</Arguments>") + "</Exec></Actions></Task>";
        }

        private static void CreateTask(string name, string arguments, bool atLogon)
        {
            string folder = Private(), file = Path.Combine(folder, "task.xml");
            File.WriteAllText(file, TaskXml(WindowsIdentity.GetCurrent().User.Value, Exe, arguments, atLogon), Encoding.Unicode);
            try { int code = Run(System32("schtasks.exe"), "/Create /F /TN \"" + name + "\" /XML \"" + file + "\"", 30000); if (code != 0) throw new IOException("The task was not created: " + code); }
            finally { DeleteFolder(folder); }
        }

        private static void RemoveTask(string name) { Run(System32("schtasks.exe"), "/Delete /F /TN \"" + name + "\"", 30000); }
        public static void Open() { Run(System32("schtasks.exe"), "/Run /TN \"" + OnRequest + "\"", 30000); }
        private static string System32(string file) { return Path.Combine(Environment.SystemDirectory, file); }

        private static int Run(string file, string arguments, int wait)
        {
            using (Process p = Process.Start(new ProcessStartInfo(file, arguments) { UseShellExecute = false, CreateNoWindow = true }))
                return p.WaitForExit(wait) ? p.ExitCode : -1;
        }

        public static void CreateShortcuts(bool desktop)
        {
            Type type = Type.GetTypeFromProgID("WScript.Shell");
            object shell = Activator.CreateInstance(type);
            string[] files = Shortcuts;
            for (int i = 0; i < files.Length; i++)
            {
                if (i == 1 && !desktop) { File.Delete(files[i]); continue; }
                object link = type.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { files[i] });
                Action<string, object> set = (name, value) => link.GetType().InvokeMember(name, BindingFlags.SetProperty, null, link, new[] { value });
                // TermoGauge.Open starts the task, so opening the app from here asks for nothing.
                set("TargetPath", Path.Combine(Folder, "TermoGauge.Open.exe"));
                set("WorkingDirectory", Folder);
                set("IconLocation", Exe + ",0");
                set("Description", "Temperatures, fans and lights");
                link.GetType().InvokeMember("Save", BindingFlags.InvokeMethod, null, link, null);
            }
        }

        public static void Register()
        {
            using (RegistryKey k = Registry.LocalMachine.CreateSubKey(UninstallKey))
            {
                k.SetValue("DisplayName", Name);
                k.SetValue("DisplayVersion", Assembly.GetExecutingAssembly().GetName().Version.ToString(3));
                k.SetValue("Publisher", "Bergoblin");
                k.SetValue("DisplayIcon", Exe);
                k.SetValue("InstallLocation", Folder);
                k.SetValue("UninstallString", "\"" + Path.Combine(Folder, "Uninstall.exe") + "\"");
                k.SetValue("EstimatedSize", (int)(Directory.GetFiles(Folder, "*", SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length) / 1024), RegistryValueKind.DWord);
                k.SetValue("NoModify", 1, RegistryValueKind.DWord);
                k.SetValue("NoRepair", 1, RegistryValueKind.DWord);
            }
        }

        // ---- Uninstalling ----

        public static void Remove(bool settingsToo)
        {
            RemoveTask(AtLogon);
            RemoveTask(OnRequest);
            foreach (string file in Shortcuts) File.Delete(file);
            Registry.LocalMachine.DeleteSubKeyTree(UninstallKey, false);
            if (settingsToo)
                foreach (string folder in new[] { Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolder.CommonApplicationData }.Select(f => Path.Combine(Environment.GetFolderPath(f), Name)))
                    DeleteFolder(folder);
        }

        /// <summary>The program that uninstalls is in the folder too, so this is asked for as its window closes, and happens a moment later.</summary>
        public static void RemoveFolder()
        {
            if (Directory.Exists(Folder)) Process.Start(new ProcessStartInfo(System32("cmd.exe"), "/c ping -n 4 127.0.0.1 >nul & rd /s /q \"" + Folder + "\"") { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetTempPath() });
        }
    }

    /// <summary>Asks Windows whether a file is signed, unchanged and trusted.</summary>
    public static class Signature
    {
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] private struct FileInfoData { public int Size; public string Path; public IntPtr File; public IntPtr Subject; }
        [StructLayout(LayoutKind.Sequential)] private struct TrustData { public int Size; public IntPtr Policy, Sip; public int Ui, Revocation, Choice; public IntPtr File; public int Action; public IntPtr State, Url; public int Flags, Context; public IntPtr Settings; }
        [DllImport("wintrust.dll")] private static extern int WinVerifyTrust(IntPtr window, ref Guid action, ref TrustData data);

        public static bool IsWhole(string path)
        {
            var file = new FileInfoData { Path = path };
            file.Size = Marshal.SizeOf(file);
            IntPtr memory = Marshal.AllocHGlobal(file.Size);
            Marshal.StructureToPtr(file, memory, false);
            try
            {
                var data = new TrustData { Ui = 2, Choice = 1, File = memory, Action = 1 };   // No window, a file, check it.
                data.Size = Marshal.SizeOf(data);
                var action = new Guid("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");
                bool whole = WinVerifyTrust(new IntPtr(-1), ref action, ref data) == 0;
                data.Action = 2;
                WinVerifyTrust(new IntPtr(-1), ref action, ref data);
                return whole;
            }
            finally { Marshal.DestroyStructure(memory, typeof(FileInfoData)); Marshal.FreeHGlobal(memory); }
        }
    }

    public sealed class SetupWindow : Form
    {
        private static readonly Color Back = Color.FromArgb(0x16, 0x18, 0x1b), Raised = Color.FromArgb(0x30, 0x35, 0x3b), Ink = Color.FromArgb(0xec, 0xee, 0xf0), Mute = Color.FromArgb(0xa3, 0xa9, 0xb1), Ice = Color.FromArgb(0x7c, 0xc4, 0xe8), OnIce = Color.FromArgb(0x0f, 0x1a, 0x20), Bad = Color.FromArgb(0xff, 0x7b, 0x72);
        private readonly bool _install;
        private const int BannerWidth = 330, Side = 30;
        private readonly FlowLayoutPanel _page = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = true };
        private readonly Panel _bar, _filled;
        private readonly Button _go, _cancel;
        private readonly CheckBox _first, _second;
        private readonly Label _title, _state;
        private readonly Control[] _offer;   // What is said before starting. It makes room for the result.
        private bool _working, _done;

        public SetupWindow(bool install)
        {
            _install = install;
            bool pawn = install && !Installer.HasPawnIo(), update = install && File.Exists(Path.Combine(Installer.Folder, "TermoGauge.exe"));
            Text = Installer.Name;
            Font = new Font("Segoe UI", 10F);
            AutoScaleDimensions = new SizeF(96F, 96F);
            AutoScaleMode = AutoScaleMode.Dpi;
            ClientSize = new Size(install ? BannerWidth + 470 : 470, install ? 500 : 330);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = Back;
            ForeColor = Ink;
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch (Exception) { }
            _page.Padding = new Padding(Side, 30, Side, 0);
            Controls.Add(_page);

            string version = Assembly.GetExecutingAssembly().GetName().Version.ToString(3);
            _title = Add(install ? update ? Words.Say("Update TermoGauge", "Actualizar TermoGauge", "Atualizar o TermoGauge") : Words.Say("Install TermoGauge", "Instalar TermoGauge", "Instalar o TermoGauge") : Words.Say("Uninstall TermoGauge", "Desinstalar TermoGauge", "Desinstalar o TermoGauge"), Ink, 18F, FontStyle.Bold, 2);
            Add(Words.Say("Version ", "Versión ", "Versão ") + version + Words.Say(", by Bergoblin", ", por Bergoblin", ", por Bergoblin"), Mute, 9.5F, FontStyle.Regular, 18);
            int fixedParts = _page.Controls.Count;
            if (install)
            {
                Add(Words.Say("Temperatures, fans and lights of your PC in one place.", "Temperaturas, ventiladores y luces de tu PC en un solo lugar.", "Temperaturas, ventoinhas e luzes do seu PC em um só lugar."), Ink, 10.5F, FontStyle.Regular, 8);
                Add(Words.Say("If it is open, it closes by itself. Your profiles and colors stay.", "Si está abierto, se cierra solo. Tus perfiles y colores se conservan.", "Se estiver aberto, fecha sozinho. Seus perfis e cores são mantidos."), Mute, 10F, FontStyle.Regular, 16);
                if (pawn)
                {
                    Add(Words.Say("It also installs PawnIO", "También instala PawnIO", "Também instala o PawnIO"), Ink, 10F, FontStyle.Bold, 2);
                    Add(Words.Say("A small driver to read the processor's temperature and control fans and RAM lights. It comes from its author's page and only runs once it is proved genuine.", "Un controlador pequeño para leer la temperatura del procesador y controlar ventiladores y luces de la RAM. Se descarga de la página de su autor y solo se ejecuta si se comprueba que es auténtico.", "Um driver pequeno para ler a temperatura do processador e controlar ventoinhas e luzes da RAM. Vem da página do autor e só é executado se for comprovado que é autêntico."), Mute, 10F, FontStyle.Regular, 16);
                }
                _first = Check(Words.Say("Open with Windows, next to the clock", "Abrir con Windows, junto al reloj", "Abrir com o Windows, ao lado do relógio"), true);
                _second = Check(Words.Say("Shortcut on the desktop", "Acceso directo en el escritorio", "Atalho na área de trabalho"), true);
            }
            else
            {
                Add(Words.Say("The BIOS controls the fans again. PawnIO stays, because other apps may use it; it can be removed in Windows Settings.", "La BIOS vuelve a controlar los ventiladores. PawnIO se queda, porque otras apps pueden usarlo; se quita desde la Configuración de Windows.", "A BIOS volta a controlar as ventoinhas. O PawnIO fica, porque outros apps podem usá-lo; ele pode ser removido nas Configurações do Windows."), Mute, 10F, FontStyle.Regular, 14);
                _first = Check(Words.Say("Delete my profiles and colors too", "Eliminar también mis perfiles y colores", "Excluir também meus perfis e cores"), false);
            }
            _offer = _page.Controls.Cast<Control>().Skip(fixedParts).ToArray();
            _bar = new Panel { BackColor = Raised, Size = new Size(470 - Side * 2, 6), Margin = new Padding(0, 14, 0, 10), Visible = false };
            _filled = new Panel { BackColor = Ice, Size = new Size(0, 6) };
            _bar.Controls.Add(_filled);
            _page.Controls.Add(_bar);
            _state = Add("", Mute, 10F, FontStyle.Regular, 0);

            var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, FlowDirection = FlowDirection.RightToLeft, Height = 76, Padding = new Padding(Side - 6, 12, Side - 6, 0) };
            _go = Push(install ? update ? Words.Say("Update", "Actualizar", "Atualizar") : Words.Say("Install", "Instalar", "Instalar") : Words.Say("Uninstall", "Desinstalar", "Desinstalar"), Ice, OnIce);
            _cancel = Push(Words.Say("Cancel", "Cancelar", "Cancelar"), Raised, Ink);
            _go.Click += (s, e) => { if (_done) Finish(); else Work(); };
            _cancel.Click += (s, e) => Close();
            buttons.Controls.Add(_go);
            buttons.Controls.Add(_cancel);
            Controls.Add(buttons);
            using (Stream picture = Assembly.GetExecutingAssembly().GetManifestResourceStream("banner.png"))
                if (picture != null) Controls.Add(new PictureBox { Dock = DockStyle.Left, Width = BannerWidth, SizeMode = PictureBoxSizeMode.StretchImage, Image = new Bitmap(picture), AccessibleName = Words.Say("TermoGauge showing the inside of a PC", "TermoGauge mostrando el interior de una PC", "TermoGauge mostrando o interior de um PC") });
            AcceptButton = _go;
            CancelButton = _cancel;
        }

        [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            int dark = 1;
            try { DwmSetWindowAttribute(Handle, 20, ref dark, 4); } catch (Exception) { }   // The title bar. Older Windows lacks this.
        }

        private Label Add(string text, Color color, float size, FontStyle style, int gap)
        {
            var label = new Label { Text = text, ForeColor = color, AutoSize = true, MaximumSize = new Size(470 - Side * 2, 0), Font = new Font("Segoe UI", size, style), Margin = new Padding(0, 0, 0, gap), UseMnemonic = false };
            _page.Controls.Add(label);
            return label;
        }
        private CheckBox Check(string text, bool on)
        {
            var box = new CheckBox { Text = text, Checked = on, AutoSize = true, Margin = new Padding(2, 0, 0, 8) };
            _page.Controls.Add(box);
            return box;
        }
        private static Button Push(string text, Color back, Color ink)
        {
            var button = new Button { Text = text, BackColor = back, ForeColor = ink, FlatStyle = FlatStyle.Flat, Size = new Size(130, 42), Margin = new Padding(6, 0, 6, 0) };
            button.FlatAppearance.BorderSize = 0;
            return button;
        }

        /// <summary>Says what is being done and how much of it is behind, from 0 to 1.</summary>
        private void Tell(string text, double part = 0, bool bad = false)
        {
            BeginInvoke((Action)(() => { _state.ForeColor = bad ? Bad : Mute; _state.Text = text; _filled.Width = (int)(_bar.Width * part); _filled.BackColor = bad ? Bad : Ice; _page.ScrollControlIntoView(_state); }));
        }

        private void Work()
        {
            _working = true;
            _go.Enabled = _cancel.Enabled = _first.Enabled = false;
            if (_second != null) _second.Enabled = false;
            foreach (Control c in _offer) c.Visible = false;
            _bar.Visible = true;
            bool first = _first.Checked, second = _second != null && _second.Checked;
            var thread = new Thread(() =>
            {
                string problem = null;
                try { if (_install) Install(first, second); else Uninstall(first); }
                catch (SetupProblem ex) { problem = ex.Message; }
                catch (Exception ex) { problem = Words.Say("Something went wrong: ", "Algo salió mal: ", "Algo deu errado: ") + ex.Message; }
                BeginInvoke((Action)(() =>
                {
                    _working = false;
                    _go.Enabled = _cancel.Enabled = true;
                    if (problem != null) { foreach (Control c in _offer) c.Visible = true; _first.Enabled = true; if (_second != null) _second.Enabled = true; _go.Text = Words.Say("Try again", "Reintentar", "Tentar de novo"); Tell(problem, 1, true); return; }
                    _done = true;
                    _cancel.Visible = _install;
                    _cancel.Text = Words.Say("Close", "Cerrar", "Fechar");
                    _go.Text = _install ? Words.Say("Open", "Abrir", "Abrir") : Words.Say("Close", "Cerrar", "Fechar");
                    _title.Text = Words.Say("Done", "Listo", "Pronto");
                    Tell(!_install ? Words.Say("TermoGauge was uninstalled.", "TermoGauge se desinstaló.", "O TermoGauge foi desinstalado.")
                        : first ? Words.Say("TermoGauge is installed. It will open with Windows and stay next to the clock.", "TermoGauge ya está instalado. Se abrirá con Windows y quedará junto al reloj.", "O TermoGauge está instalado. Ele vai abrir com o Windows e ficar ao lado do relógio.")
                        : Words.Say("TermoGauge is installed.", "TermoGauge ya está instalado.", "O TermoGauge está instalado."), 1);
                }));
            }) { IsBackground = true };
            thread.SetApartmentState(ApartmentState.STA);   // The shortcuts need it.
            thread.Start();
        }

        private void CloseApp()
        {
            Tell(Words.Say("Closing TermoGauge", "Cerrando TermoGauge", "Fechando o TermoGauge"), 0.08);
            if (!Installer.CloseApp()) throw new SetupProblem(Words.Say("TermoGauge is still open. Right-click its icon next to the clock, choose Exit and try again.", "TermoGauge sigue abierto. Haz clic derecho en su icono junto al reloj, elige Salir y reintenta.", "O TermoGauge ainda está aberto. Clique com o botão direito no ícone ao lado do relógio, escolha Sair e tente de novo."));
        }

        private void Install(bool withWindows, bool desktop)
        {
            CloseApp();
            if (!Installer.HasPawnIo())
            {
                Tell(Words.Say("Downloading and checking PawnIO", "Descargando y comprobando PawnIO", "Baixando e verificando o PawnIO"), 0.2);
                Installer.InstallPawnIo();
            }
            Tell(Words.Say("Copying files", "Copiando archivos", "Copiando arquivos"), 0.45);
            using (Stream payload = Assembly.GetExecutingAssembly().GetManifestResourceStream("payload.zip")) Installer.CopyFiles(payload, Installer.Folder);
            Tell(Words.Say("Preparing the start with Windows", "Preparando el inicio con Windows", "Preparando o início com o Windows"), 0.8);
            Installer.CreateTasks(withWindows);
            Installer.CreateShortcuts(desktop);
            Installer.Register();
        }

        private void Uninstall(bool settingsToo)
        {
            CloseApp();
            Tell(Words.Say("Removing TermoGauge", "Quitando TermoGauge", "Removendo o TermoGauge"), 0.4);
            Installer.Remove(settingsToo);
        }

        private void Finish() { if (_install) Installer.Open(); Close(); }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            if (_done && !_install) Installer.RemoveFolder();
            base.OnFormClosed(e);
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (_working && e.CloseReason == CloseReason.UserClosing) e.Cancel = true;
            base.OnFormClosing(e);
        }
    }
}
