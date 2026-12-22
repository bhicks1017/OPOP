using System;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using OPOP.Core.Services;

class Test : HttpMessageHandler
{
    string json = "[]";
    int calls;
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage m,CancellationToken token)
    {
        calls++;
        if(json=="offline") throw new HttpRequestException("offline");
        return Task.FromResult(new HttpResponseMessage { Content=new StringContent(json) });
    }

    static void Check(bool ok,string title)
    {
        if(!ok) throw new Exception(title);
        Console.WriteLine("PASS "+title);
    }

    [STAThread] static void Main(string[] args)
    {
        string repo="bhicks1017/OPOP";
        string folder=Path.Combine(Path.GetTempPath(),"opop-update-"+Guid.NewGuid());
        var stub=new Test();
        using var http=new HttpClient(stub);
        var service=new UpdateCheckService(repo,folder,http);
        var button=new Button();
        var window=new Window();
        var notice=new UpdateNotice(window,button,service);
        void Run() => notice.CheckAsync().GetAwaiter().GetResult();
        ReleaseInfo? Read()=>service.CheckForUpdateAsync(true).GetAwaiter().GetResult();
        stub.json="""[{"tag_name":"channel","name":"OPOP 8.0.5 — Public release","draft":false,"prerelease":false}]""";
        Run();
        Check(button.Visibility==Visibility.Visible && (string)button.Content=="Update available · OPOP 8.0.5","nonmodal WPF notice from OPOP title");
        stub.json="""[{"tag_name":"v8.0.9","draft":false,"prerelease":false},{"tag_name":"v8.0.10","name":"OPOP 8.0.1","draft":false,"prerelease":false,"html_url":"https://invalid.example"},{"tag_name":"v9.0.1","draft":true,"prerelease":false}]""";
        Check(Read()?.ReleaseUrl=="https://github.com/bhicks1017/OPOP/releases/tag/v8.0.10","highest stable tag and trusted URL");
        stub.json="offline";
        Run();
        Check(button.Visibility==Visibility.Visible,"no interruption on network error");
        try {Read();throw new Exception("Missed error");}catch(HttpRequestException){Console.WriteLine("PASS manual network failure");}
        stub.json="""[{"tag_name":"v9.0.0-preview.1","name":"OPOP 9.0.0","draft":false,"prerelease":true}]""";
        Run();
        Check(button.Visibility==Visibility.Collapsed,"preview excluded");
        stub.json="""[{"tag_name":"vCURRENT.0","draft":false,"prerelease":false}]""".Replace("CURRENT",UpdateCheckService.GetCurrentVersion());
        Check(Read()==null,"equivalent four-part version");
        service.DisableUpdateCheck();
        var before=stub.calls;
        Run();
        Check(stub.calls==before,"automatic checks disabled");
        Read();
        Check(stub.calls==before+1,"manual check overrides preference");
        window.Close();
        File.Delete(Path.Combine(folder,"update_settings.json"));
        Directory.Delete(folder);
        if(Array.IndexOf(args,"--live")>=0){
            var live=new UpdateCheckService(repo,folder);
            var r=live.CheckForUpdateAsync(true).GetAwaiter().GetResult();
            Console.WriteLine("GitHub check completed: "+(r?.Version??"no newer stable release"));
        }
    }
}
