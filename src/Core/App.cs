using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;

namespace Sill
{
    public static class App
    {
        public static NotchWindow Notch;
        public static List<Module> Modules;
        public static List<string> AllTitles;

        [STAThread]
        static void Main()
        {
            bool fresh;
            var mutex = new System.Threading.Mutex(true, "Sill.SingleInstance", out fresh);
            // wait a moment instead of quitting at once: "restart to apply" starts us before the old instance is gone
            try { if (!fresh && !mutex.WaitOne(4000)) return; } catch (System.Threading.AbandonedMutexException) { }

            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            SettingsTool.Load();
            UI.SetAccent(SettingsTool.Current.Accent);
            UI.SetMotion(SettingsTool.Current.Motion);
            app.Resources = UI.Styles();
            app.Resources["SillPrimaryBrush"] = new System.Windows.Media.SolidColorBrush(UI.Primary.Color);
            app.Resources["SillOnPrimaryBrush"] = new System.Windows.Media.SolidColorBrush(UI.OnPrimary.Color);
            app.DispatcherUnhandledException += delegate(object s, System.Windows.Threading.DispatcherUnhandledExceptionEventArgs e)
            {
                Store.Log(e.Exception); e.Handled = true;   // one broken tool must not take the notch down
            };

            Modules = typeof(App).Assembly.GetTypes()
                .Where(t => t.IsSubclassOf(typeof(Module)) && !t.IsAbstract)
                .Select(t => { try { return (Module)Activator.CreateInstance(t); } catch (Exception e) { Store.Log(e); return null; } })
                .Where(m => m != null)
                .OrderBy(m => m.Order).ThenBy(m => m.Title).ToList();
            AllTitles = Modules.Select(m => m.Title).ToList();
            var off = SettingsTool.Current.Off ?? new List<string>();
            Modules.RemoveAll(m => off.Contains(m.Title));   // switched-off tools never start: no timers, no RAM

            Notch = new NotchWindow(Modules);
            Notch.SetHotkey(SettingsTool.Current.Hotkey);
            Notch.Show();
            foreach (var m in Modules) { try { m.Start(); } catch (Exception e) { Store.Log(e); } }

            var tray = new System.Windows.Forms.NotifyIcon
            {
                Icon = LoadTrayIcon(), Text = "Sill (" + Hotkey.Pretty(SettingsTool.Current.Hotkey) + ")", Visible = true,
                ContextMenu = new System.Windows.Forms.ContextMenu(new[]
                {
                    new System.Windows.Forms.MenuItem("Mở / đóng", delegate { Notch.Toggle(); }),
                    new System.Windows.Forms.MenuItem("Thoát", delegate { app.Shutdown(); })
                })
            };
            tray.MouseClick += delegate(object s, System.Windows.Forms.MouseEventArgs e)
            {
                if (e.Button == System.Windows.Forms.MouseButtons.Left) Notch.Toggle();
            };
            SettingsTool.Changed += delegate
            {
                try { tray.Text = "Sill (" + Hotkey.Pretty(SettingsTool.Current.Hotkey) + ")"; } catch { }
            };

            var args = Environment.GetCommandLineArgs();
            if (args.Length == 3 && args[1] == "--shots") Notch.Shots(args[2]);
            int wait;
            if (args.Length == 5 && args[1] == "--shot" && int.TryParse(args[4], out wait)) Notch.ShotOne(args[2], args[3], wait);

            // Quitting while a menu is open: WPF would destroy the window that still holds the mouse and never return.
            app.Exit += delegate { System.Windows.Input.Mouse.Capture(null); };
            app.Run();
            tray.Visible = false;
            GC.KeepAlive(mutex);
        }

        static System.Drawing.Icon LoadTrayIcon()
        {
            try { return System.Drawing.Icon.ExtractAssociatedIcon(System.Reflection.Assembly.GetExecutingAssembly().Location); }
            catch { return System.Drawing.SystemIcons.Application; }
        }
    }
}
