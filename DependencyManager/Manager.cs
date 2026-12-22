using System;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Diagnostics;
using System.Windows.Forms;
using System.Threading.Tasks;
using System.Collections.Generic;
using System.Reflection;

[assembly: AssemblyTitle("OPOP Dependency Manager")]
[assembly: AssemblyVersion("1.7.1.0")]

class Manager : Form {
    static string Local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    static string Programs = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
    static string Winget = Path.Combine(Local, @"Microsoft\WindowsApps\winget.exe");
    static string[] Names = { ".NET 8 Desktop Runtime", "FFmpeg", "NDI runtime", "LibVLC", "OpenCV" };
    static string[] Uses = { "Playlist Editor", "Conversion and fallback playback", "Optional live inputs and outputs", "Server video components", "Server capture components" };
    static string[] Links = { "https://dotnet.microsoft.com/download/dotnet/8.0", "https://ffmpeg.org/download.html", "https://ndi.video/tools/?download=windows" };
    static string[] Packages = { "Microsoft.DotNet.DesktopRuntime.8", "Gyan.FFmpeg" };
    static string[] Apps = { "Server", "Client", "PlaylistEditor" };
    string folder;
    string[] found, apps;
    Label location, summary;
    Label[] states = new Label[5];
    Button[] actions = new Button[5];
    Button open;
    ComboBox choices;
    ToolTip tip = new ToolTip();
    Color ink = Color.FromArgb(26,44,64), teal = Color.FromArgb(0,104,100);
    static string AppPath(string root,string name) {
        string exe = "OPOP."+name+".exe";
        string release = Path.Combine(root,"playout."+name.ToLowerInvariant(),@"bin\Release\net8.0-windows\win-x64");
        return new[]{Path.Combine(root,exe),Path.Combine(root,name,exe),Path.Combine(release,exe),Path.Combine(release,"publish",exe)}.FirstOrDefault(File.Exists);
    }
    static string DefaultFolder() {
        string here = AppDomain.CurrentDomain.BaseDirectory;
        string installed = Path.Combine(Local,"OPOP");
        return Apps.Any(a=>AppPath(here,a)!=null) || File.Exists(Path.Combine(here,"OPOP.sln")) ? here : installed;
    }
    static string FindNdi(string root) {
        foreach(string dir in new[]{root, Environment.GetEnvironmentVariable("NDI_RUNTIME_DIR"),Path.Combine(Programs,"NDI"),Path.Combine(Programs,"NewTek"),Path.Combine(Programs,"NDI Tools")}) {
            if(!Directory.Exists(dir)) continue;
            try {
                string file = Directory.EnumerateFiles(dir,"Processing.NDI.Lib.x64.dll",dir==root?SearchOption.TopDirectoryOnly:SearchOption.AllDirectories).FirstOrDefault();
                if(file!=null) return file;
            } catch(IOException) {} catch(UnauthorizedAccessException) {}
        }
        return null;
    }
    static string[] Probe(string root) {
        string desktop=Path.Combine(Programs,@"dotnet\shared\Microsoft.WindowsDesktop.App");
        string runtime=Directory.Exists(desktop)?Directory.GetDirectories(desktop,"8.0.*").FirstOrDefault(d=>File.Exists(Path.Combine(d,"PresentationFramework.dll")) && !Path.GetFileName(d).Contains("-")):null;
        string ff=(Environment.GetEnvironmentVariable("PATH")??"").Split(';').Concat(new[]{Path.Combine(Programs,@"ffmpeg\bin"),@"C:\ffmpeg\bin",@"C:\ffmpeg",Path.Combine(Local,@"Microsoft\WinGet\Links"),root,Path.Combine(root,"ffmpeg")})
            .Where(d=>!String.IsNullOrWhiteSpace(d)).Select(d=>Path.Combine(d.Trim('"'),"ffmpeg.exe")).FirstOrDefault(File.Exists);
        string server=AppPath(root,"Server");
        string dir=server==null?root:Path.GetDirectoryName(server);
        string vlc=new[]{dir,Path.Combine(dir,@"libvlc\win-x64")}.FirstOrDefault(d=>File.Exists(Path.Combine(d,"libvlc.dll")) && File.Exists(Path.Combine(d,"libvlccore.dll")) && Directory.Exists(Path.Combine(d,"plugins")));
        string cv=new[]{dir,Path.Combine(dir,@"runtimes\win-x64\native")}.Select(d=>Path.Combine(d,"OpenCvSharpExtern.dll")).FirstOrDefault(File.Exists);
        return new[]{runtime,ff,FindNdi(dir),vlc,cv};
    }
    Label TextAt(string text,int x,int y,int width,int height,float size,bool bold) {
        var l=new Label{Text=text,Location=new Point(x,y),Size=new Size(width,height),Font=new Font("Segoe UI",size,bold?FontStyle.Bold:FontStyle.Regular),ForeColor=ink,TextAlign=ContentAlignment.MiddleLeft,AutoEllipsis=true,UseMnemonic=false};
        Controls.Add(l);return l;
    }
    Button ActionAt(string text,int x,int y,int width,Action click) {
        var b=new Button{Text=text,Location=new Point(x,y),Size=new Size(width,34),FlatStyle=FlatStyle.Flat,BackColor=Color.White,ForeColor=teal};
        b.FlatAppearance.BorderColor=Color.FromArgb(161,190,193);
        b.Click+=(s,e)=>{try{click();}catch(Exception ex){MessageBox.Show(this,ex.Message,Text);}};
        Controls.Add(b);return b;
    }
    Manager() {
        Font=new Font("Segoe UI",10);AutoScaleDimensions=new SizeF(96,96);AutoScaleMode=AutoScaleMode.Dpi;
        Text="OPOP Dependency Manager";Icon=Icon.ExtractAssociatedIcon(Application.ExecutablePath);
        BackColor=Color.White;ClientSize=new Size(770,592);FormBorderStyle=FormBorderStyle.FixedSingle;
        MaximizeBox=false;StartPosition=FormStartPosition.CenterScreen;folder=DefaultFolder();
        var header=TextAt("    OPOP     /     Dependency Manager",0,0,770,66,17,true);
        header.BackColor=ink;header.ForeColor=Color.White;
        location=TextAt("",26,77,565,35,10,false);
        ActionAt("Choose folder",600,78,144,Choose);
        for(int i=0;i<5;i++){
            int row=i,y=128+65*i;
            TextAt(Names[i],26,y,320,25,11,true);
            TextAt(Uses[i],26,y+24,330,24,9,false).ForeColor=Color.SlateGray;
            states[i]=TextAt("",363,y+8,224,32,10,true);
            actions[i]=ActionAt("",600,y+8,144,()=>Resolve(row));
            TextAt("",26,y+56,718,1,8,false).BackColor=Color.Gainsboro;
        }
        summary=TextAt("",26,456,720,53,10,false);
        ActionAt("Check again",26,530,142,RefreshChecks);
        choices=new ComboBox{Location=new Point(320,533),Width=198,DropDownStyle=ComboBoxStyle.DropDownList};
        choices.Items.AddRange(Apps);choices.SelectedIndex=0;Controls.Add(choices);
        choices.SelectedIndexChanged+=(s,e)=>UpdateLaunch();
        open=ActionAt("Open OPOP",532,529,212,Launch);open.BackColor=teal;open.ForeColor=Color.White;
        Shown+=(s,e)=>RefreshChecks();
    }
    void Choose(){
        using(var picker=new FolderBrowserDialog{Description="Choose the OPOP installation or source root",SelectedPath=folder,ShowNewFolderButton=false}){
            if(picker.ShowDialog(this)==DialogResult.OK){folder=picker.SelectedPath;RefreshChecks();}
        }
    }
    void UpdateLaunch(){int i=choices.SelectedIndex;open.Enabled=apps!=null && i>=0 && apps[i]!=null && (i!=2 || found[0]!=null);open.BackColor=open.Enabled?teal:Color.Gainsboro;}
    void Launch(){
        string exe=apps[choices.SelectedIndex];
        if(MessageBox.Show(this,"Launch this application?\n\n"+exe,Text,MessageBoxButtons.YesNo,MessageBoxIcon.Question)==DialogResult.Yes)
            Process.Start(new ProcessStartInfo(exe){WorkingDirectory=Path.GetDirectoryName(exe),UseShellExecute=false});
    }
    void RefreshChecks(){
        location.Text=folder;tip.SetToolTip(location,folder);
        apps=Apps.Select(a=>AppPath(folder,a)).ToArray();
        found=Probe(folder);
        for(int i=0;i<5;i++){
            bool exists=found[i]!=null;
            states[i].Text=exists?"Found":i==4?"Unverified":i==2?"Optional / not found":"Not found";
            states[i].ForeColor=exists?teal:Color.SaddleBrown;
            tip.SetToolTip(states[i],found[i]??"No separate file found in checked locations");
            actions[i].Text=exists?"Details":i<2 && File.Exists(Winget)?"Install":i<3?"Download page":"Build help";
        }
        summary.Text=apps.All(a=>a==null)?"No OPOP apps found here. Choose an installation folder or build the Release solution.":"Checks confirm file presence only. OpenCV may be embedded in the Server executable.";
        if(apps[choices.SelectedIndex]==null && apps.Any(a=>a!=null))choices.SelectedIndex=Array.FindIndex(apps,a=>a!=null);
        UpdateLaunch();
    }
    async void Resolve(int i){
        try {
            if(found[i]!=null){MessageBox.Show(this,found[i]+"\n\nFile detection does not verify playback.",Names[i]);return;}
            if(i>=3){
                MessageBox.Show(this,(i==4?"OpenCV can be embedded in a single-file build. Test camera capture first.\n\n":"")+"Restore the original Server package including its subfolders. For source builds, run Setup-Dependencies.ps1 -Restore and rebuild OPOP.sln in Release mode.",Names[i]);return;
            }
            if(i==2 || !File.Exists(Winget)){Process.Start(new ProcessStartInfo(Links[i]){UseShellExecute=true});return;}
            if(MessageBox.Show(this,"Install "+Names[i]+" using Windows Package Manager?\n\nPackage: "+Packages[i]+"\nSource: winget\n\nReview any installer prompts before continuing.",Text,MessageBoxButtons.YesNo,MessageBoxIcon.Question,MessageBoxDefaultButton.Button2)!=DialogResult.Yes)return;
            Enabled=false;summary.Text="Waiting for WinGet. Check the installer window for prompts.";
            int code=await Task.Run(()=>{
                using(var proc=Process.Start(new ProcessStartInfo(Winget,"install --id "+Packages[i]+" --exact --source winget --architecture x64"){UseShellExecute=false})){
                    proc.WaitForExit();return proc.ExitCode;
                }
            });
            Enabled=true;RefreshChecks();
            if(code!=0 || found[i]==null){
                if(MessageBox.Show(this,"WinGet exit code: "+code+". Restart the manager to refresh PATH.\nOpen the manual download page?",Names[i],MessageBoxButtons.YesNo)==DialogResult.Yes)
                    Process.Start(new ProcessStartInfo(Links[i]){UseShellExecute=true});
            }
        } catch(Exception ex){Enabled=true;MessageBox.Show(this,ex.Message,Text);}
    }
    [STAThread] static int Main(string[] args){
        Application.EnableVisualStyles();
        try {
            using(var form=new Manager()){
                if(args.Length==2 && args[0]=="--test"){
                    form.folder=args[1];form.RefreshChecks();
                    if(form.open.Enabled || form.apps.Any(a=>a!=null))return 2;
                    form.folder=Path.Combine(args[1],"fixture");form.RefreshChecks();
                    if(!form.open.Enabled || form.found.Skip(2).Any(a=>a==null))return 3;
                    form.choices.SelectedIndex=1;
                    if(form.open.Enabled)return 4;
                    form.ShowInTaskbar=false;form.Opacity=0;form.Show();Application.DoEvents();form.folder=DefaultFolder();form.RefreshChecks();
                    using(var bmp=new Bitmap(form.Width,form.Height)){
                        form.DrawToBitmap(bmp,new Rectangle(Point.Empty,form.Size));bmp.Save(Path.Combine(args[1],"preview.png"));
                    }
                    return 0;
                }
                Application.Run(form);
            }
            return 0;
        }catch(Exception ex){if(args.Length==0)MessageBox.Show(ex.Message,"OPOP setup");return 1;}
    }
}


