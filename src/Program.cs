using System;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;

[assembly: AssemblyTitle("TermoGauge")]
[assembly: AssemblyProduct("TermoGauge")]
[assembly: AssemblyCompany("Bergoblin")]
[assembly: AssemblyVersion("1.0.0.0")]
[assembly: System.Runtime.InteropServices.DefaultDllImportSearchPaths(System.Runtime.InteropServices.DllImportSearchPath.System32)]   // Never a library that someone left next to the program.

namespace TermoGauge
{
    public static class AppPaths
    {
        public static readonly string Root = AppDomain.CurrentDomain.BaseDirectory;
        public static readonly string Lib = Path.Combine(Root, "lib");
        public static readonly string Ui = Path.Combine(Root, "ui");
        public static readonly string UserData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TermoGauge");
        public static readonly string Settings = Path.Combine(UserData, "settings.json");
        /// <summary>Reports for support and the error log.</summary>
        public static readonly string Reports = UserData;
        /// <summary>What belongs to the PC and not to one person.</summary>
        public static readonly string Shared = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "TermoGauge");
    }

    public static class Log
    {
        private static readonly object Gate = new object();
        private const long MostBytes = 1 << 20;
        private static string _last;

        public static void Write(string message, Exception ex)
        {
            string text = message + ": " + ex;
            lock (Gate)
            {
                if (text == _last) return;   // A sensor that fails every second must not fill the disk.
                _last = text;
                try
                {
                    string file = Path.Combine(AppPaths.Reports, "error-log.txt");
                    SafeFile.Check(file);
                    if (File.Exists(file) && new FileInfo(file).Length > MostBytes) File.Delete(file);   // Two problems taking turns could otherwise fill the disk.
                    File.AppendAllText(file, DateTime.Now.ToString("s") + " " + text + Environment.NewLine);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }

    public static class Program
    {
        [STAThread]
        public static void Main(string[] args)
        {
            AppDomain.CurrentDomain.AssemblyResolve += LoadFromLib;
            int parent;
            bool quiet = Array.IndexOf(args, "--quiet") >= 0;   // Started with Windows: only the icon next to the clock.
            if (args.Length == 2 && args[0] == "--watchdog" && int.TryParse(args[1], out parent)) { GuardFans(parent); return; }

            using (var show = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\Bergoblin.TermoGauge.Show"))
            using (var exit = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\Bergoblin.TermoGauge.Exit"))
            using (var single = new Mutex(false, @"Local\Bergoblin.TermoGauge"))
            {
                bool first;
                try { first = single.WaitOne(0); } catch (AbandonedMutexException) { first = true; }
                if (!first) { if (!quiet) show.Set(); return; }   // Already running: bring that window forward.
                exit.Reset();
                try { Run(show, exit, quiet); }
                catch (Exception ex) { Fail(ex); }
                finally { single.ReleaseMutex(); }
            }
            Environment.Exit(0);   // A thread left behind by a hardware library must not keep the process alive.
        }

        /// <summary>Libraries live in the lib folder. Matching by simple name also settles version differences between them.</summary>
        private static Assembly LoadFromLib(object sender, ResolveEventArgs args)
        {
            string file = Path.Combine(AppPaths.Lib, new AssemblyName(args.Name).Name + ".dll");
            return File.Exists(file) ? Assembly.LoadFrom(file) : null;
        }

        // Kept apart from Main so that no library type is needed before LoadFromLib is registered.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void GuardFans(int parent) { Watchdog.Run(parent); }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void Run(EventWaitHandle show, EventWaitHandle exit, bool quiet)
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += (s, e) => Fail(e.Exception);
            CoreWebView2Environment.SetLoaderDllFolderPath(AppPaths.Lib);
            var window = new MainWindow(show, exit);
            if (!quiet) { Application.Run(window); return; }
            var context = new ApplicationContext();
            window.FormClosed += (s, e) => context.ExitThread();
            Application.Run(context);
        }

        public static void Fail(Exception ex)
        {
            Log.Write("Unexpected problem", ex);
            MessageBox.Show("Something went wrong.\n\n" + ex.Message + "\n\nDetails are in error-log.txt.", "TermoGauge", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }
}
