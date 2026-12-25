using System;
using System.Linq;
using System.Net;
using System.Threading;
using System.Windows.Forms;

namespace PoroTool
{
    static class Program
    {
        // One Poro Tool per Windows user: two copies would both auto-accept,
        // pick, dodge and fight over the Discord status.
        private static readonly string InstanceMutexName = @"Local\PoroTool.Instance" + DevMode.Profile;
        private static readonly string ShowEventName = @"Local\PoroTool.Show" + DevMode.Profile;

        [STAThread]
        static void Main(string[] args)
        {
            using (var mutex = new Mutex(true, InstanceMutexName, out bool firstInstance))
            {
                if (!firstInstance)
                {
                    // Already running (maybe hidden in the tray): bring that one up instead.
                    try
                    {
                        using (var show = EventWaitHandle.OpenExisting(ShowEventName))
                            show.Set();
                    }
                    catch { }
                    return;
                }

                // net48 allows only 2 concurrent connections per host by default,
                // which would serialize the CDN thumbnail downloads.
                ServicePointManager.DefaultConnectionLimit = 64;

                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Theme.AllowDarkSystemParts();

                bool startHidden = args.Any(a => string.Equals(a, MainForm.TrayArgument, StringComparison.OrdinalIgnoreCase));
                var form = new MainForm(startHidden);

                using (var showRequested = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName))
                {
                    var listener = new Thread(() =>
                    {
                        while (true)
                        {
                            try
                            {
                                showRequested.WaitOne();
                                if (form.IsDisposed) return;
                                // Marshalled to the UI thread; ignored if the window isn't set up yet.
                                if (form.IsHandleCreated) form.ShowFromTray();
                            }
                            catch (ObjectDisposedException) { return; }
                            catch { }
                        }
                    }) { IsBackground = true, Name = "PoroTool show listener" };
                    listener.Start();

                    Application.Run(form);
                }

                GC.KeepAlive(mutex);
            }
        }
    }
}
