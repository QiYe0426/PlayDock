using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;

namespace PlayDock {
internal static class SingleInstance {
    [DllImport("user32.dll")]
    static extern IntPtr GetLastActivePopup(IntPtr window);
    [DllImport("user32.dll")]
    static extern bool SetForegroundWindow(IntPtr window);

    internal static int Run(string name,Func<Window> create) {
        // Create the event first so a second click during cold startup is retained.
        using(var wake=new EventWaitHandle(false,EventResetMode.AutoReset,name+".Activate"))
        using(var gate=new Mutex(false,name+".Instance")) {
            bool owner;
            try {owner=gate.WaitOne(0);}
            catch(AbandonedMutexException){owner=true;}
            if(!owner){wake.Set();return 0;}
            try {
                var app=new Application();
                var window=create();
                var previous=window.WindowState==WindowState.Maximized?WindowState.Maximized:WindowState.Normal;
                window.StateChanged+=(s,e)=>{
                    if(window.WindowState!=WindowState.Minimized)previous=window.WindowState;
                };
                Action activate=()=>{
                    if(!window.IsVisible)return;
                    if(window.WindowState==WindowState.Minimized)window.WindowState=previous;
                    var handle=new WindowInteropHelper(window).Handle;
                    // Restore the active folder picker when it owns the interaction.
                    var popup=GetLastActivePopup(handle);
                    if(popup!=IntPtr.Zero&&popup!=handle)SetForegroundWindow(popup);
                    else window.Activate();
                };
                var listener=ThreadPool.RegisterWaitForSingleObject(wake,(state,expired)=>{
                    window.Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle,activate);
                },null,Timeout.Infinite,false);
                try{return app.Run(window);}
                finally{listener.Unregister(null);}
            }finally{gate.ReleaseMutex();}
        }
    }
}
}
