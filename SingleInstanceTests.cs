using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Threading;

namespace PlayDock {
internal static class SingleInstanceTests {
    static int RunChild(string exe,string args) {
        using(var child=Process.Start(new ProcessStartInfo(exe,args){
            UseShellExecute=false,CreateNoWindow=true,WindowStyle=ProcessWindowStyle.Hidden
        })){
            if(!child.WaitForExit(10000))throw new Exception("another copy did not exit");
            return child.ExitCode;
        }
    }
    [STAThread]
    static int Main(string[] args){
        var exe=typeof(SingleInstanceTests).Assembly.Location;
        var dir=Path.GetDirectoryName(exe);
        var copy=Path.Combine(dir,"copy","AnotherName.exe");
        try{
            if(args.Length==0){
                Directory.CreateDirectory(Path.GetDirectoryName(copy));
                File.Copy(exe,copy);
                string key=@"Local\PlayDock.Tests."+Guid.NewGuid().ToString("N");
                if(RunChild(exe,key+" first")!=0||RunChild(exe,key+" reopen")!=0)
                    throw new Exception("instance lifecycle");
                return 0;
            }
            return SingleInstance.Run(args[0],()=>{
                if(args[1]=="duplicate")throw new Exception("duplicate constructed its window");
                var window=new Window{Opacity=0,ShowActivated=false,ShowInTaskbar=false,
                    Width=320,Height=240,WindowStyle=WindowStyle.None};
                if(args[1]=="reopen"){
                    window.Loaded+=(s,e)=>window.Dispatcher.BeginInvoke(new Action(window.Close));
                    return window;
                }
                // The second copy starts before there is an HWND or a message loop.
                if(RunChild(copy,args[0]+" duplicate")!=0)throw new Exception("cold launch");
                window.WindowState=WindowState.Minimized;
                var start=Stopwatch.StartNew();
                var timer=new DispatcherTimer{Interval=TimeSpan.FromMilliseconds(60)};
                int phase=0;
                timer.Tick+=(s,e)=>{
                    if(start.ElapsedMilliseconds>5500)throw new Exception("window restore timed out at "+phase);
                    if(phase==0&&window.WindowState==WindowState.Normal){
                        window.WindowState=WindowState.Maximized;
                        phase=1;
                    }else if(phase==1&&window.WindowState==WindowState.Maximized){
                        window.WindowState=WindowState.Minimized;
                        if(RunChild(copy,args[0]+" duplicate")!=0)throw new Exception("warm launch");
                        phase=2;
                    }else if(phase==2&&window.WindowState==WindowState.Maximized){
                        timer.Stop();window.Close();
                    }
                };
                timer.Start();
                return window;
            });
        }catch(Exception e){
            File.AppendAllText(Path.Combine(dir,"instance-error.txt"),e.ToString()+Environment.NewLine);
            return 1;
        }
    }
}
}
