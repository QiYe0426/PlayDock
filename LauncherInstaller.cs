using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading.Tasks;
using System.Windows;

namespace PlayDock {
internal static class LauncherInstaller {
    const string App="PlayDock.exe", Notes="说明.txt", Tool="apply.exe";
    const string Prefix=".playdock-update-", Apply="--playdock-apply", Done="--playdock-restarted", Restored="--playdock-restored";
    const StringComparison Paths=StringComparison.OrdinalIgnoreCase;

    static string Self {get{return typeof(LauncherInstaller).Assembly.Location;}}
    static string Digest(Stream input) {
        using(var sha=SHA256.Create())return BitConverter.ToString(sha.ComputeHash(input)).Replace("-","");
    }
    static string Digest(string file){
        CheckPath(file);
        using(var input=File.OpenRead(file))return Digest(input);
    }
    static void CheckPath(string existing) {
        if(existing.Length<3||existing[1]!=':'||existing[2]!='\\'||existing.IndexOf(':',2)>=0)
            throw new IOException("请在本地文件夹中更新 PlayDock。");
        for(string p=existing;p!=null;p=Path.GetDirectoryName(p))
            if((File.GetAttributes(p)&FileAttributes.ReparsePoint)!=0)
                throw new IOException("更新目录不能包含文件链接或目录链接。");
    }
    static ZipArchiveEntry Entry(ZipArchive zip,string name) {
        ZipArchiveEntry match=null;
        foreach(var entry in zip.Entries){
            if(!entry.FullName.Equals("PlayDock/"+name,Paths))continue;
            if(match!=null)throw new InvalidDataException("更新包内有重复文件。");
            match=entry;
        }
        if(match==null||match.Length<=0)throw new InvalidDataException("更新包缺少 "+name+"。");
        return match;
    }
    static void Extract(ZipArchive zip,string stage,string name,int limit) {
        // Only these two fixed names are extracted. No ZIP path becomes a local path.
        var entry=Entry(zip,name);
        if(entry.Length>limit)throw new InvalidDataException("启动器更新文件过大。");
        using(var source=entry.Open())
        using(var output=new FileStream(Path.Combine(stage,name),FileMode.CreateNew,FileAccess.Write,FileShare.None)){
            byte[] block=new byte[65536];
            int count;
            while((count=source.Read(block,0,block.Length))!=0){
                if(output.Length+count>entry.Length)throw new InvalidDataException("更新包文件长度异常。");
                output.Write(block,0,count);
            }
            if(output.Length!=entry.Length)throw new InvalidDataException("更新包不完整。");
        }
    }
    static Process Launch(string exe,string arg,bool pipe) {
        return Process.Start(new ProcessStartInfo(exe,arg){
            UseShellExecute=false,WorkingDirectory=Path.GetDirectoryName(exe),
            CreateNoWindow=true,RedirectStandardInput=pipe,RedirectStandardOutput=pipe,
            WindowStyle=pipe?ProcessWindowStyle.Hidden:ProcessWindowStyle.Normal
        });
    }
    // Prepare on the same volume while the launcher is still running. The caller
    // may remove the downloaded archive as soon as this returns.
    internal static void Start(string archive,Version expected,string sha256){
        if(expected==null||expected.Build<0)throw new InvalidDataException("无法识别目标版本。");
        if(expected.Revision<0)expected=new Version(expected.Major,expected.Minor,expected.Build,0);
        if(!Path.GetFileName(Self).Equals(App,Paths))
            throw new IOException("请保留原文件名 PlayDock.exe，或完整解压新版后手动升级。");
        CheckPath(Self);
        CheckPath(archive);
        var root=Path.GetDirectoryName(Self);
        var notes=Path.Combine(root,Notes);
        if(File.Exists(notes))CheckPath(notes);
        var stage=Path.Combine(root,Prefix+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stage);
        try{
            CheckPath(stage);
            using(var input=File.OpenRead(archive)){
                if(!Digest(input).Equals(sha256,Paths))throw new InvalidDataException("更新包 SHA-256 校验失败。");
                input.Position=0;
                using(var zip=new ZipArchive(input,ZipArchiveMode.Read)){
                    Extract(zip,stage,App,64*1024*1024);
                    Extract(zip,stage,Notes,1024*1024);
                }
            }
            var next=Path.Combine(stage,App);
            var identity=AssemblyName.GetAssemblyName(next);
            if(identity.Name!="PlayDock"||identity.Version!=expected||expected<=typeof(LauncherInstaller).Assembly.GetName().Version)
                throw new InvalidDataException("安装包中的启动器名称或版本不匹配。");
            var hashes=Digest(next)+Digest(Path.Combine(stage,Notes));
            var helper=Path.Combine(stage,Tool);
            File.Copy(Self,helper);
            if(Digest(helper)!=Digest(Self))throw new IOException("无法验证更新助手。");
            using(var child=Launch(helper,Apply,true)){
                child.StandardInput.WriteLine(hashes);
                var ready=child.StandardOutput.ReadLineAsync();
                if(!ready.Wait(15000)||ready.Result!="ready"){
                    child.StandardInput.Close();
                    child.WaitForExit(1000);
                    throw new IOException("更新助手未能就绪，当前版本保持不变。");
                }
                // A timeout or early exit before this acknowledgement is a cancellation.
                child.StandardInput.WriteLine("install");
                child.StandardInput.Close();
            }
        }catch{
            Clean(stage);
            throw;
        }
    }

    // Resolve the actual spawning process, never a PID or destination supplied
    // on the command line. Keep its handle open until it exits.
    [StructLayout(LayoutKind.Sequential)]
    struct BasicInfo {internal IntPtr Status,Peb,Affinity,Priority,Id,ParentId;}
    [DllImport("ntdll.dll")]
    static extern int NtQueryInformationProcess(IntPtr process,int kind,out BasicInfo info,int size,out int written);
    static Process Parent(){
        BasicInfo info;int written;
        using(var self=Process.GetCurrentProcess()){
            if(NtQueryInformationProcess(self.Handle,0,out info,Marshal.SizeOf(typeof(BasicInfo)),out written)!=0)
                throw new IOException("无法确认更新进程。");
        }
        return Process.GetProcessById(info.ParentId.ToInt32());
    }
    static bool IsStage(string path){
        Guid id;
        string name=Path.GetFileName(path);
        return name.StartsWith(Prefix,StringComparison.Ordinal)&&Guid.TryParseExact(name.Substring(Prefix.Length),"N",out id);
    }
    static void Clean(string stage){
        try{
            CheckPath(stage);
            if(!IsStage(stage))return;
            foreach(var name in new[]{App,Notes,Tool}){
                var item=Path.Combine(stage,name);
                if(File.Exists(item)){CheckPath(item);File.Delete(item);}
            }
            Directory.Delete(stage,false);
        }catch(IOException){}catch(UnauthorizedAccessException){}
    }
    static bool CleanAfterRestart(){
        try{
            using(var parent=Parent()){
                var tool=parent.MainModule.FileName;
                var stage=Path.GetDirectoryName(tool);
                if(!IsStage(stage)||!Path.GetFileName(tool).Equals(Tool,Paths)||
                    !Self.Equals(Path.Combine(Path.GetDirectoryName(stage),App),Paths))return false;
                var waiter=Process.GetProcessById(parent.Id);
                Task.Run(()=>{using(waiter)if(waiter.WaitForExit(30000))Clean(stage);});
                return true;
            }
        }catch(Exception){return false;} // Cleanup must not prevent the launcher from opening.
    }
    static void ApplyUpdate(){
        var stage=Path.GetDirectoryName(Self);
        if(!IsStage(stage)||!Path.GetFileName(Self).Equals(Tool,Paths))return;
        var root=Path.GetDirectoryName(stage);
        var app=Path.Combine(root,App);
        var notes=Path.Combine(root,Notes);
        var next=Path.Combine(stage,App);
        var text=Path.Combine(stage,Notes);
        var old=Path.Combine(stage,"old.exe");
        var oldText=Path.Combine(stage,"old.txt");
        string expected;
        using(var parent=Parent()){
            if(!app.Equals(parent.MainModule.FileName,Paths)||Digest(app)!=Digest(Self))return;
            expected=Console.ReadLine();
            if(expected!=Digest(next)+Digest(text))return;
            Console.WriteLine("ready");Console.Out.Flush();
            if(Console.ReadLine()!="install"||!parent.WaitForExit(30000))return;
        }
        bool replaced=false,updatedText=false,hadNotes=File.Exists(notes);
        try{
            CheckPath(Self);
            if(Digest(app)!=Digest(Self)||Digest(next)+Digest(text)!=expected)
                throw new InvalidDataException("更新文件已更改。");
            if(hadNotes)CheckPath(notes);
            if(File.Exists(old)||File.Exists(oldText))throw new IOException("更新备份路径已被占用。");
            if(hadNotes)File.Replace(text,notes,oldText);
            else File.Move(text,notes);
            updatedText=true;
            File.Replace(next,app,old);
            replaced=true;
            using(var process=Launch(app,Done,false)){
                if(process.WaitForExit(3000)&&process.ExitCode!=0)throw new IOException("新版启动失败。");
            }
        }catch{
            // Keep the backups for manual recovery if rollback itself is interrupted.
            if(replaced)File.Replace(old,app,null);
            if(updatedText){
                if(hadNotes)File.Replace(oldText,notes,null);
                else File.Delete(notes);
            }
            if(Digest(app)==Digest(Self))using(var restored=Launch(app,Restored,false))restored.WaitForExit(1500);
            return;
        }
        File.Delete(old);
        if(hadNotes)File.Delete(oldText);
    }
    // The entry point must return a nonzero exit code immediately on startup
    // failure. A modal error here would outlive the helper's rollback window.
    internal static bool IsRestart(string[] args){
        return args!=null&&args.Length==1&&args[0]==Done;
    }
    internal static bool RunHelper(string[] args){
        if(args.Length!=1)return false;
        if(IsRestart(args)||args[0]==Restored){
            if(CleanAfterRestart()&&args[0]==Restored)MessageBox.Show("启动器更新失败，已恢复原版本。","PlayDock",MessageBoxButton.OK,MessageBoxImage.Warning);
            return false;
        }
        if(args[0]!=Apply)return false;
        try{ApplyUpdate();}
        catch(Exception e){
            MessageBox.Show("更新助手无法完成操作。"+e.Message+"\n请重新打开 PlayDock 或手动下载新版。",
                "PlayDock",MessageBoxButton.OK,MessageBoxImage.Warning);
        }
        return true;
    }
}
}
