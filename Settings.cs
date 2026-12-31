using System;
using System.IO;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows;
using System.Windows.Input;
using Path=System.IO.Path;

namespace PlayDock {
internal sealed partial class Shell {
    readonly Dictionary<string,long> played=new Dictionary<string,long>(StringComparer.OrdinalIgnoreCase);
    string HistoryPath {get{return Path.Combine(data,"recent.json");}}
    // The destination parent and the full installed folder are different paths.
    string ChosenPath {get;set;}
    string OriginalPath {get{return pending==bundled?bundled.Folder:store.RootFor(pending);}}

    void ConnectSettings() {
        try {
            if(File.Exists(HistoryPath)) {
                var previous=json.Deserialize<Dictionary<string,long>>(File.ReadAllText(HistoryPath));
                if(previous!=null)foreach(var pair in previous)
                    if(pair.Value>0&&pair.Value<=DateTime.MaxValue.Ticks)played[pair.Key]=pair.Value;
            }
        } catch(IOException) {} catch(UnauthorizedAccessException) {} catch(ArgumentException) {} catch(InvalidOperationException) {}
        Btn("Locations").Click+=(s,e)=>ShowDefault();
        Btn("PickEntry").Click+=(s,e)=>BrowseEntry();
        Btn("Browse").Click+=(s,e)=>BrowseRoot();
        Btn("ResetPath").Click+=(s,e)=>SetPath(mode=="default"?store.BuiltinRoot:store.DefaultRoot);
        Btn("Folder").Click+=(s,e)=>{
            try {Open(LaunchFolder(pending),null);}
            catch(Exception ex){Text("Warning",ex.Message);}
        };
        Btn("OpenData").Click+=(s,e)=>{
            try {
                string path=store.DefaultRoot;
                if(!Directory.Exists(path))store.SetDefaultRoot(path);
                Open(path,null);
            }catch(Exception ex){Text("Status",ex.Message);}
        };
        Btn("Account").Click+=async(s,e)=>{
            if(identity.Current==null)await SignIn();
            else Show("AccountMenu",!AccountOpen);
        };
        Btn("SignOut").Click+=(s,e)=>SignOut();
        Btn("SettingsAccount").Click+=async(s,e)=>{
            if(identity.Current!=null&&(!identity.UsesDevice||identity.AccessToken!=null))SignOut();
            else await SignIn();
        };
        Btn("InstallPage").Click+=(s,e)=>SettingsTab(true);
        Btn("ProfilePage").Click+=(s,e)=>SettingsTab(false);
        SettingsTab(true);
        win.Deactivated+=(s,e)=>Show("AccountMenu",false);
        win.PreviewKeyDown+=(s,e)=>{
            if(AccountOpen&&e.Key==Key.Escape){Show("AccountMenu",false);Btn("Account").Focus();e.Handled=true;}
        };
        Btn("CopyCode").Click+=(s,e)=>{
            var code=Find<TextBox>("DeviceCode");
            try{Clipboard.SetText(code.Text);Btn("CopyCode").Content="已复制";}
            catch{code.Focus();code.SelectAll();Text("Warning","无法写入剪贴板，请按 Ctrl+C 复制。");}
        };
        UpdateProfile();
    }
    static string When(long ticks) {
        var playedAt=new DateTime(ticks,DateTimeKind.Utc).ToLocalTime();
        int days=(DateTime.Today-playedAt.Date).Days;
        return days==0?"今天":days==1?"昨天":playedAt.ToString("yyyy-MM-dd");
    }
    void RecordPlay(Game g) {
        played[g.Repo]=DateTime.UtcNow.Ticks;
        try {
            Directory.CreateDirectory(data);
            var tmp=Path.Combine(data,Guid.NewGuid().ToString("N")+".tmp");
            File.WriteAllText(tmp,json.Serialize(played));
            if(File.Exists(HistoryPath))File.Replace(tmp,HistoryPath,null);else File.Move(tmp,HistoryPath);
        }catch(Exception ex){Text("Status","无法保存游玩记录。"+ex.Message);}
        RenderRows();
    }
    void ShowDefault() {
        mode="default";
        BeginPane("默认安装位置","新游戏会安装到此目录下的独立子文件夹。已安装的游戏保留原位置，更新时默认沿用各自的目录。");
        SetPath(store.DefaultRoot);
        Btn("Confirm").Content="保存设置";Show("Confirm",true);
    }
    void ShowEntry(){
        var entry=choices.SelectedItem as string;
        var label=Find<TextBlock>("EntryText");
        label.Text=entry??"点击选择启动文件";
        label.ToolTip=Btn("PickEntry").ToolTip=entry==null?"选择此游戏目录内的 EXE 或 HTML 文件":Path.Combine(pending.Folder,entry);
    }
    void SelectEntry(string file){
        if(mode!="manage"||busy||pending==null)return;
        var entry=store.RelativeEntry(pending,file,pending==bundled);
        if(!choices.Items.Contains(entry))choices.Items.Add(entry);
        choices.SelectedItem=entry;
        ShowEntry();
        Text("Warning","");Show("Confirm",true);
    }
    void BrowseEntry(){
        if(mode!="manage"||busy||pending==null)return;
        try{
            var picker=new Microsoft.Win32.OpenFileDialog{
                Title="选择当前游戏目录内的启动文件",InitialDirectory=LaunchFolder(pending),
                Filter="游戏启动文件 (*.exe, *.html, *.htm)|*.exe;*.html;*.htm",
                CheckFileExists=true,CheckPathExists=true,DereferenceLinks=false,RestoreDirectory=true
            };
            if(picker.ShowDialog(win)==true)SelectEntry(picker.FileName);
        }catch(Exception ex){Text("Warning","无法更改启动位置。"+ex.Message);}
    }
    void BrowseRoot() {
        using(var picker=new System.Windows.Forms.FolderBrowserDialog()){
            picker.Description=mode=="default"?"选择新游戏的默认安装目录":
                mode=="manage"?"选择游戏要移动到的目录，保存设置后生效。":"选择这款游戏的安装目录";
            picker.SelectedPath=ChosenPath;
            if(picker.ShowDialog()==System.Windows.Forms.DialogResult.OK)SetPath(picker.SelectedPath);
        }
    }
    void SetPath(string path) {
        Show("PathPanel",true);
        bool managing=mode=="manage";
        if(managing&&Same(path,pending.Folder))path=OriginalPath;
        ChosenPath=path;
        bool moving=managing&&!Same(path,OriginalPath);
        string shown=managing&&!moving?pending.Folder:path;
        var box=Find<TextBox>("InstallPath");box.Text=shown;box.ToolTip=shown;
        Show("Folder",managing);
        Show("ResetPath",!managing);
        Btn("Browse").Content=managing?"移动游戏位置":"选择文件夹";
        Btn("ResetPath").Content=mode=="default"?"恢复初始":"使用默认";
        Text("PathTitle",mode=="default"?"新游戏安装目录":moving?"移动到":managing?"当前安装位置":"本次安装位置");
        Show("PathDetail",!managing||moving);
        if(managing){
            Btn("Confirm").Content=items.Contains(pending)?"保存设置":"保存到游戏库";
            Text("PathDetail",moving?(pending==bundled?"保存后将从新位置启动，随包副本会保留。":"请先退出游戏。保存后将移动游戏文件并校验，再清理原副本。"):"");
        }else Text("PathDetail",mode=="default"?"安装单款游戏时仍可更改。":"只影响这款游戏，之后更新时沿用此位置。");
    }
    async Task SaveGame() {
        var before=pending;
        bool moving=!Same(OriginalPath,ChosenPath);
        string title=Find<TextBox>("Rename").Text.Trim(), entry=choices.SelectedItem as string;
        if(String.IsNullOrWhiteSpace(entry)) {Text("Warning","请点击「启动位置」选择一个启动文件。");return;}
        if(title.Length==0) {Text("Warning","请输入游戏名称。");return;}
        var next=new Game{Title=title,Repo=before.Repo,Entry=entry,Folder=before.Folder,Root=before.Root,Hash=before.Hash,Tag=before.Tag};
        string status="已保存 "+title+"。点击「开始游戏」即可启动。";
        try {
            if(moving) {
                SetBusy(true);
                try {
                    Text("Note","正在复制并校验游戏文件…");
                    var current=task;
                    var progress=new Progress<double>(value=>{
                        if(!busy||task!=current)return;
                        var bar=Find<ProgressBar>("Progress");bar.IsIndeterminate=false;bar.Value=value;
                    });
                    var source=next;
                    CheckIndex();
                    next=await store.CopyToRoot(source,ChosenPath,progress,current.Token);
                    try{Commit(next);}
                    catch(Exception ex){throw new IOException("原游戏未移除。新副本在 "+next.Folder+"。"+ex.Message,ex);}
                    pending=next;SetPath(store.RootFor(next));
                    Text("Note","正在核对并切换安装位置…");
                    Btn("Cancel").IsEnabled=Btn("ClosePane").IsEnabled=false;
                    status="已切换至 "+next.Folder;
                    if(before!=bundled && !await Task.Run(()=>store.TryRemoveOriginal(source,next)))
                        status="已切换到新位置。原文件可能正在使用或已变化，请检查原目录 "+before.Folder;
                }finally {SetBusy(false);Btn("Cancel").IsEnabled=Btn("ClosePane").IsEnabled=true;}
            }else if(before==bundled){
                store.LaunchPath(next,true);
                var original=bundled.Entry;
                if(!Same(original,entry)){
                    bundled.Entry=entry;
                    try{Save();}catch{bundled.Entry=original;throw;}
                }
            }else Commit(next);
            Dismiss();
            if(page==Page.Results)RenderRows();else Navigate(Page.Library);
            Text("Status",status);
        }catch(OperationCanceledException){Text("Note","启动位置");Text("Warning","已取消移动，原位置保持不变。");}
         catch(Exception ex){Text("Note","启动位置");Text("Warning","未能保存。"+ex.Message);}
    }

    bool AccountOpen {get{return Find<Border>("AccountMenu").Visibility==Visibility.Visible;}}
    void SettingsTab(bool install){
        Btn("InstallPage").Tag=install?"selected":"";
        Btn("ProfilePage").Tag=install?"":"selected";
        Show("InstallSettings",install);Show("ProfileSettings",!install);
    }
    void AccountSummary(){
        var user=identity.Current;
        bool expired=user!=null&&identity.UsesDevice&&identity.AccessToken==null;
        Text("AccountLabel",user==null?"GitHub 登录":"@"+user.Login);
        Btn("SettingsAccount").Content=user==null?"GitHub 登录":expired?"重新授权":"退出账号";
        Text("AccountInfo",user==null?"未登录，正在使用游客查询额度。":"@"+user.Login+
             (expired?"　请重新授权以使用账号查询额度。":identity.AccessToken!=null?"　公开游戏和版本查询使用账号额度。":"　已验证公开身份。"));
        Text("Privacy",identity.UsesDevice?"仅查询公开信息。登录凭证由 Windows 加密保存在本机，退出账号时清除。":"游戏库、安装位置和游玩记录保存在本机。");
    }
    async void UpdateProfile() {
        AccountSummary();
        var user=identity.Current;
        Show("Avatar",false);Find<Image>("Avatar").Source=null;
        if(user==null)return;
        try {
            byte[] bytes=await identity.Avatar(windowLifetime.Token);
            if(bytes==null||identity.Current!=user)return;
            using(var input=new MemoryStream(bytes)){
                var bitmap=new BitmapImage();
                bitmap.BeginInit();bitmap.CacheOption=BitmapCacheOption.OnLoad;
                bitmap.DecodePixelWidth=64;bitmap.StreamSource=input;bitmap.EndInit();bitmap.Freeze();
                Find<Image>("Avatar").Source=bitmap;Show("Avatar",true);
            }
        }catch(Exception){ /* An unavailable avatar must not block the library. */ }
    }
    void SignOut(){
        Show("AccountMenu",false);
        try{
            identity.SignOut();store.ResetQuota();
            UpdateProfile();
        }catch(Exception ex){Text("Status","退出失败。"+ex.Message);}
    }
    async Task SignIn(){
        if(busy)return;
        mode="account";
        BeginPane("使用 GitHub 登录",identity.UsesDevice?"在 GitHub 网页输入下方验证码。登录后，公开游戏和版本查询将使用账号额度。":"请在系统浏览器中确认 GitHub 身份。");
        SetBusy(true);
        bool done=false,stopped=false;
        try {
            Text("Note","正在连接 GitHub…");
            await identity.SignIn(task.Token,code=>{
                Find<TextBox>("DeviceCode").Text=code;
                Btn("CopyCode").Content="复制验证码";Show("VerifyPanel",true);
                Text("Note","仅在 github.com/login/device 输入此码，请勿分享。");
            });
            done=true;
        }catch(OperationCanceledException){stopped=task.IsCancellationRequested;if(!stopped)Text("Warning","授权已取消或超时。");}
         catch(Exception ex){Text("Warning",ex.Message);}
        finally{
            SetBusy(false);
            Show("VerifyPanel",false);Find<TextBox>("DeviceCode").Clear();
        }
        if(done){store.ResetQuota();UpdateProfile();Dismiss();}
        else if(stopped)Dismiss();
        else {Text("Note","登录未完成。");Btn("Confirm").Content="重新登录";Show("Confirm",true);}
    }
}
}
