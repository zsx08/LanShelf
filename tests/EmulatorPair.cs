using System.Diagnostics;
using System.IO;
using System.Net;
using System.Xml.Linq;
using System.Text.RegularExpressions;
using LanShelf.Windows;

// Dedicated disposable AVD only. No physical device, clipboard or user profile.
internal static class EmulatorPair
{
    internal static async Task Run(string adb,string serial,int server)
    {
        if (!Regex.IsMatch(serial,@"^emulator-\d+$")) throw new ArgumentException("Emulator only");
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(4));
        var token = timeout.Token;
        async Task<string> RunAdb(params string[] args)
        {
            var info = new ProcessStartInfo(adb) { UseShellExecute=false, RedirectStandardOutput=true, CreateNoWindow=true };
            foreach (var arg in new[]{"-P",server.ToString(),"-s",serial}.Concat(args)) info.ArgumentList.Add(arg);
            using var child=Process.Start(info)!;
            var result=await child.StandardOutput.ReadToEndAsync(token);
            await child.WaitForExitAsync(token);
            if (child.ExitCode!=0) throw new IOException("Lab ADB failed");
            return result.Trim();
        }
        async Task<XElement[]> Screen()
        {
            var raw=await RunAdb("exec-out","uiautomator","dump","/dev/tty");
            var end=raw.IndexOf("</hierarchy>",StringComparison.Ordinal);
            if (end<0) throw new IOException("Emulator view unavailable");
            return XDocument.Parse(raw[..(end+12)]).Descendants("node")
                .Where(e=>(string?)e.Attribute("package")=="org.lanshelf.validation").ToArray();
        }
        static string Label(XElement e) => (string?)e.Attribute("text") ?? "";
        async Task Tap(XElement e)
        {
            var bounds=Regex.Matches(e.Attribute("bounds")!.Value,@"\d+").Select(m=>int.Parse(m.Value)).ToArray();
            await RunAdb("shell","input","tap",((bounds[0]+bounds[2])/2).ToString(),((bounds[1]+bounds[3])/2).ToString());
        }
        if (await RunAdb("shell","getprop","ro.boot.qemu")!="1") throw new IOException("Emulator required");
        var screen=await Screen();
        var pin=Regex.Match(Label(screen.Single(e=>Label(e).StartsWith("本机证书指纹"))),@"[0-9A-F]{64}").Value;
        if (pin.Length!=64) throw new IOException("Could not read the emulator identity");
        var fields=screen.Where(e=>(string?)e.Attribute("class")=="android.widget.EditText").ToArray();
        if (fields.Length!=2 || fields.Any(e=>e.Attribute("hint") is null && Label(e).Length>=64))
            throw new IOException("Open device management with empty inputs");
        var root=Path.Combine(Path.GetTempPath(),"LanShelf-pair-"+Guid.NewGuid().ToString("N"));
        var local=new LocalShelf(root);
        var trust=new PeerTrust(local.NetworkDirectory);
        using var peer=new ValidationPeer(local.NetworkDirectory) { RequireCode=true };
        var shelf=peer.OpenSharedShelf(local,trust);
        var ready=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var paired=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        peer.ConfirmCode=async code=>
        {
            await Task.Delay(1000,token);
            var dialog=await Screen();
            if (!dialog.Any(e=>Label(e).Contains("两端是否都显示 "+code))) return false;
            await Tap(dialog.Single(e=>Label(e)=="相同"));
            return true;
        };
        var listener=peer.ListenWithShelfAsync(trust,local,_=>{},_=>{},token,()=>ready.SetResult(),
            ()=>paired.TrySetResult(),null,shelf);
        string? port=null;
        try
        {
            await Task.WhenAny(ready.Task,listener).Unwrap();
            await Tap(fields[0]);
            await RunAdb("shell","input","text",peer.Fingerprint);
            await RunAdb("shell","input","keyevent","KEYCODE_BACK");
            await Task.Delay(800,token);
            await Tap(fields[1]);
            await RunAdb("shell","input","text","10.0.2.2");
            await RunAdb("shell","input","keyevent","KEYCODE_BACK");
            await Task.Delay(800,token);
            screen=await Screen();
            if (!screen.Any(e=>Label(e)==peer.Fingerprint) || !screen.Any(e=>Label(e)=="10.0.2.2"))
                throw new IOException("Pairing fields did not match");
            trust.Arm(pin);
            await Tap(screen.Single(e=>Label(e)=="发起配对"));
            await paired.Task.WaitAsync(TimeSpan.FromSeconds(65),token);
            Console.WriteLine("PASS Android initiator and Windows listener verified the same code inside pinned TLS");
            await shelf.ImportTextAsync("windows-to-android-qa",token);
            await Task.Delay(3000,token);
            var devices=await Screen();
            await Tap(devices.Single(e=>Label(e)=="关闭"));
            await RunAdb("shell","am","start","-W","-a","android.intent.action.SEND","-t","text/plain","--es",
                "android.intent.extra.TEXT","android-to-windows-qa","-n","org.lanshelf.validation/.ShelfActivity");
            await Task.Delay(3000,token);
            port=await RunAdb("forward","tcp:0","tcp:48234");
            await peer.SyncAsync(IPAddress.Loopback,pin,shelf,token,int.Parse(port));
            if (!shelf.List().Any(e=>e.Text=="android-to-windows-qa")) throw new IOException("Return content missing");
            Console.WriteLine("PASS Android to Windows via emulator-only ADB forward");
            for (var i=0;i<5;i++)
            {
                if ((await Screen()).Any(e=>Label(e).Contains("windows-to-android-qa")))
                {
                    Console.WriteLine("PASS Windows to Android via emulator NAT, content displayed");
                    return;
                }
                await Task.Delay(2000,token);
            }
            throw new IOException("Android did not render the Windows item");
        }
        finally
        {
            if (port!=null) await RunAdb("forward","--remove","tcp:"+port);
            timeout.Cancel();
            try { await listener; } catch (OperationCanceledException) { }
            using var key=System.Security.Cryptography.CngKey.Open(DeviceIdentity.KeyName(local.NetworkDirectory));
            key.Delete();
        }
    }
}
