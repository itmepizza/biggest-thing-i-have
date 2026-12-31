// CONTRACT for every tool in the notch. One tool = one file in src\Modules, one class deriving Module.
// Modules are found by reflection: never edit Core to register one.
//
// Rules:
//  - C# 5 ONLY (old csc): no $"", no ?., no nameof, no =>-bodied members, no out var, no pattern matching.
//    async/await, lambdas, LINQ, optional params are fine.
//  - UI is built in code with the UI.* helpers (UI.cs). No XAML files. No raw hex colors: use UI brushes.
//  - Never write "using System.Windows.Forms" or "using System.Drawing" (name clashes with WPF). Fully qualify.
//  - Persist with Store.Load<T>("name") / Store.Save("name", obj). Files live in %LocalAppData%\Sill.
//  - Content area is about 810 x 285 px. Keep everything inside it; scroll long lists.
//  - Start() runs once at launch on the UI thread: keep it cheap, do slow work on a background thread.
//  - CreateView() runs once, the first time the tab is opened. OnShow/OnHide fire on every open/close:
//    stop timers and polling in OnHide so an idle notch costs no CPU.
//  - Notch feedback: App.Notch.Flash("Copied", 2) and App.Notch.SetLive("timer", "18:24") / SetLive("timer", null).
using System.Windows;

namespace Sill
{
    public abstract class Module
    {
        public abstract string Title { get; }
        public abstract string Icon { get; }                    // Segoe MDL2 Assets glyph, e.g. ""
        public virtual string Subtitle { get { return ""; } }
        public virtual int Order { get { return 100; } }        // position on the top bar and in "all tools", low first
        public virtual string Keywords { get { return ""; } }   // extra search words for the "all tools" page
        public virtual bool HomeEmpty { get { return false; } }  // true = nothing worth showing on Home right now
        public virtual void Start() { }
        public abstract FrameworkElement CreateView();
        public virtual void OnShow() { }
        public virtual void OnHide() { }
        public virtual FrameworkElement HomeTile() { return null; }  // small summary card for Home, built on each Home open
    }
}
