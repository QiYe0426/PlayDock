using System;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace PlayDock {
internal sealed partial class Shell {
    LauncherUpdate launcherUpdates=null;
    LauncherOffer launcherOffer;
    bool installingLauncher;

    void ConnectLauncherUpdate(){
#if !QA
        launcherUpdates=new LauncherUpdate(()=>identity.AccessToken);
#endif
        Btn("ResumeLauncherUpdate").Click+=(s,e)=>ShowLauncherOffer();
        Btn("ReleasePage").Click+=(s,e)=>{
            if(launcherOffer!=null)Open("https://github.com/QiYe0426/PlayDock/releases/tag/v"+launcherOffer.Version,null);
        };
    }

    static Version LauncherVersion {get{return Assembly.GetExecutingAssembly().GetName().Version;}}

    async Task CheckLauncherUpdate(CancellationToken token){
        if(launcherUpdates==null)return;
        LauncherOffer offer;
        try{
            offer=await Task.Run(()=>launcherUpdates.Check(LauncherVersion,token),token);
        }catch(IOException){return;} // Offline startup must still work.
        if(offer==null||token.IsCancellationRequested)return;
        // Never replace a game / account dialog or an open launch menu.
        while(!CanOfferLauncher()||win.WindowState==WindowState.Minimized)
            await Task.Delay(400,token);
        if(token.IsCancellationRequested)return;
        launcherOffer=offer;
        Btn("ResumeLauncherUpdate").Content="更新至 v"+offer.Version;
        Show("ResumeLauncherUpdate",true);
        ShowLauncherOffer();
    }

    bool CanOfferLauncher(){
        return !busy&&menuRow==null&&!AccountOpen&&Find<Grid>("Overlay").Visibility!=Visibility.Visible;
    }

    static string ReleaseNotes(string body){
        if(String.IsNullOrWhiteSpace(body))return "此版本未附更新说明。";
        // Release text is untrusted. Render plain text only, with a separate fixed GitHub link.
        string text=body.Replace("\r","").Trim();
        var section=Regex.Match(text,@"(?m)^#{1,3}[ \t]+(?:这次更新|本次更新|更新内容|更新日志)[ \t]*$");
        if(section.Success){
            string rest=text.Substring(section.Index+section.Length).Trim();
            string changes=Regex.Split(rest,@"(?m)^#{1,2}[ \t]+")[0].Trim();
            if(changes.Length!=0)text=changes;
        }
        if(text.Length>12000)text=text.Substring(0,12000)+"…";
        text=Regex.Replace(text,@"!?\[([^\]\n]{1,512})\]\(https?://[^)\n]*\)","$1");
        text=Regex.Replace(text,@"(?m)^#{1,6}[ \t]+","").Replace("**","").Replace("`","");
        return Regex.Replace(text,@"(?m)^[ \t]*[-*+][ \t]+","•  ").Trim();
    }

    void ShowLauncherOffer(){
        var offer=launcherOffer;
        if(offer==null||!CanOfferLauncher())return;
        mode="launcher";
        BeginPane("发现新版 PlayDock",String.Format(CultureInfo.InvariantCulture,
            "当前 v{0}   →   新版 v{1}     ·     {2:0.#} MB",LauncherVersion.ToString(3),offer.Version,offer.Size/1048576.0));
        Show("LauncherChanges",true);
        Find<TextBlock>("ReleaseBody").Text=ReleaseNotes(offer.Notes);
        Find<ScrollViewer>("ReleaseScroll").ScrollToTop();
        Text("Note","更新后会自动重启 PlayDock。游戏、存档和设置都会保留。");
        Btn("Confirm").Content="立即更新";Show("Confirm",true);
        Btn("Cancel").Content="暂不更新";Btn("Cancel").Focus();
    }

    async Task InstallLauncherUpdate(){
        string archive=null;
        bool ready=false;
        var offer=launcherOffer;
        SetBusy(true);
        var token=task.Token;
        try{
            Text("Note","正在下载 PlayDock v"+offer.Version+"…");
            var progress=new Progress<int>(percent=>{
                if(!busy||installingLauncher||task.Token!=token)return;
                var bar=Find<ProgressBar>("Progress");
                bar.IsIndeterminate=false;bar.Value=percent/100.0;
                Text("Note","正在下载 PlayDock v"+offer.Version+"    "+percent+"%");
            });
            archive=await launcherUpdates.Download(offer,progress,token);
            token.ThrowIfCancellationRequested();
            installingLauncher=true;
            Btn("Cancel").IsEnabled=Btn("ClosePane").IsEnabled=false;
            Text("Note","正在准备更新，PlayDock 即将重启…");
            await Task.Run(()=>LauncherInstaller.Start(archive,offer.Version,offer.Sha256));
            ready=true;
        }catch(OperationCanceledException){
            Text("Note","下载已停止。当前版本未更改。");
        }catch(Exception ex){
            Text("Note","未能更新 PlayDock，当前版本未更改。");
            Text("Warning",ex is IOException||ex is InvalidDataException?ex.Message:
                "请检查安装目录是否可写，或打开完整说明手动下载新版。");
        }finally{
            LauncherUpdate.Cleanup(archive);
            installingLauncher=false;
            SetBusy(false);
            Btn("Cancel").IsEnabled=Btn("ClosePane").IsEnabled=true;
            Btn("Cancel").Content="暂不更新";Btn("Confirm").Content="重试更新";
        }
        if(ready)win.Close();
        else if(token.IsCancellationRequested)Dismiss();
    }
}
}
