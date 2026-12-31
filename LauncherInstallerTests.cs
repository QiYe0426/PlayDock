using System;
using System.CodeDom.Compiler;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Threading;
using Microsoft.CSharp;

namespace PlayDock {
internal static class LauncherInstallerTests {
    static readonly string Here=AppDomain.CurrentDomain.BaseDirectory;
    static readonly Version Expected=new Version(2,3,4,0);
    static string Hash(string path) {
        using(var input=File.OpenRead(path))
        using(var sha=SHA256.Create())return BitConverter.ToString(sha.ComputeHash(input)).Replace("-","").ToLowerInvariant();
    }
    static void Check(bool value,string reason){if(!value)throw new Exception(reason);}
    static string Fixture(string dir,bool bad){
        var name=Path.Combine(dir,"PlayDock.exe");
        Directory.CreateDirectory(dir);
        using(var language=new CSharpCodeProvider()){
            var options=new CompilerParameters(new[]{"System.dll"},name){
                GenerateExecutable=true,CompilerOptions="/target:winexe /platform:x64"
            };
            var code=@"using System.IO;
[assembly:System.Reflection.AssemblyVersion(""2.3.4.0"")]
class Next { static int Main(string[] args){
  if(args.Length!=1||args[0]!=""--playdock-restarted"")return 19;
  File.WriteAllText(Path.Combine(System.AppDomain.CurrentDomain.BaseDirectory,""launched""),""new"");
  return "+(bad?"27":"0")+";}}";
            var result=language.CompileAssemblyFromSource(options,code);
            if(result.Errors.HasErrors)throw new Exception(result.Errors[0].ErrorText);
        }
        return name;
    }
    static void Add(ZipArchive zip,string name,string text){
        using(var writer=new StreamWriter(zip.CreateEntry(name).Open()))writer.Write(text);
    }
    static void Package(string path,string exe,string scenario){
        using(var output=File.Create(path))
        using(var zip=new ZipArchive(output,ZipArchiveMode.Create)){
            using(var source=File.OpenRead(exe))
            using(var file=zip.CreateEntry("PlayDock/PlayDock.exe").Open())source.CopyTo(file);
            if(scenario!="missing")Add(zip,"PlayDock/说明.txt","new");
            if(scenario=="duplicate")Add(zip,"PlayDock/PLAYDOCK.exe","duplicate");
            Add(zip,"PlayDock/../../stray.txt","ignored");
            Add(zip,"PlayDock/Games/EmojiRumble/game.data","do not replace game");
        }
    }
    static void Wait(string file){
        var clock=Stopwatch.StartNew();
        while(!File.Exists(file)&&clock.ElapsedMilliseconds<15000)Thread.Sleep(60);
        Check(File.Exists(file),"no launch marker "+file);
    }
    static int Client(string scenario){
        var archive=Path.Combine(Here,"download.zip");
        var sha=scenario=="hash"?new string('a',64):Hash(archive);
        var version=scenario=="version"?new Version(7,0,0,0):scenario=="nodoc"?new Version(2,3,4):Expected;
        bool valid=scenario=="success"||scenario=="rollback"||scenario=="nodoc";
        try{
            LauncherInstaller.Start(archive,version,sha);
            Check(valid,"accepted "+scenario);
            File.Delete(archive);
            Check(!File.Exists(Path.Combine(Here,"launched")),"restarted before parent quit");
            Check(scenario=="nodoc"||File.ReadAllText(Path.Combine(Here,"说明.txt"))=="old","premature update");
        }catch(InvalidDataException){if(valid)throw;}
        return 0;
    }
    static void Run(string root,string scenario,string replacement){
        var dir=Directory.CreateDirectory(Path.Combine(root,scenario)).FullName;
        var app=Path.Combine(dir,"PlayDock.exe");
        var notes=Path.Combine(dir,"说明.txt");
        var data=Path.Combine(Directory.CreateDirectory(Path.Combine(dir,"Games","EmojiRumble")).FullName,"game.data");
        var current=typeof(LauncherInstallerTests).Assembly.Location;
        File.Copy(current,app);
        File.WriteAllText(data,"original");
        if(scenario!="nodoc")File.WriteAllText(notes,"old");
        Package(Path.Combine(dir,"download.zip"),replacement,scenario);
        using(var launch=Process.Start(new ProcessStartInfo(app,scenario){
            UseShellExecute=false,WorkingDirectory=dir,CreateNoWindow=true,WindowStyle=ProcessWindowStyle.Hidden
        })){
            Check(launch.WaitForExit(25000)&&launch.ExitCode==0,"fixture "+scenario);
        }
        bool success=scenario=="success"||scenario=="nodoc";
        if(success||scenario=="rollback")Wait(Path.Combine(dir,"launched"));
        if(scenario=="rollback")Wait(Path.Combine(dir,"restored"));
        Check(Hash(app)==Hash(success?replacement:current),"incorrect executable "+scenario);
        Check(File.ReadAllText(notes)==(success?"new":"old"),"incorrect notes "+scenario);
        Check(File.ReadAllText(data)=="original"&&!File.Exists(Path.Combine(root,"stray.txt")),"extra files changed");
        Console.WriteLine("Installer passed "+scenario);
    }
    [STAThread]
    static int Main(string[] args){
        try{
            if(args.Length==1&&args[0]=="--playdock-restored"){
                File.WriteAllText(Path.Combine(Here,"restored"),"old");
                return 0;
            }
            if(LauncherInstaller.RunHelper(args))return 0;
            if(args.Length==1)return Client(args[0]);
            Check(LauncherInstaller.IsRestart(new[]{"--playdock-restarted"}),"new version must signal startup failures to helper");
            Check(!LauncherInstaller.IsRestart(args)&&!LauncherInstaller.IsRestart(new[]{"--playdock-restored"})&&
                  !LauncherInstaller.IsRestart(new[]{"--playdock-apply"})&&!LauncherInstaller.IsRestart(new[]{"--playdock-restarted","extra"}),
                  "normal and restored launches must display startup errors");
            var root=Directory.CreateDirectory(Path.Combine(Here,"安装与升级 "+Guid.NewGuid().ToString("N"))).FullName;
            var replacement=Fixture(Path.Combine(root,"good"),false);
            foreach(var scenario in new[]{"hash","version","missing","duplicate","success","nodoc"})Run(root,scenario,replacement);
            Run(root,"rollback",Fixture(Path.Combine(root,"broken"),true));
            return 0;
        }catch(Exception e){Console.Error.WriteLine(e);return 1;}
    }
}
}
