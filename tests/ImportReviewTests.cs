using System;
using System.IO;
using System.Reflection;
using System.Windows;
using NovaVpn;

static class ImportReviewTests
{
    static int checks;
    static void Check(bool success, string reason) { if (!success) throw new Exception(reason); checks++; }
    [STAThread] static void Main(string[] args)
    {
        var root = Path.GetFullPath(args[0]);
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var window = new MainWindow(true);
        var flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var type = typeof(MainWindow);
        var state = new AppState();
        var original = new VpnProfile { Name="Synthetic", Protocol="vless", Server="one.invalid", Port=443 };
        state.Profiles.Add(original);
        state.SelectedProfileId = original.Id;
        state.Routing.DirectDomains.Add("direct.invalid");
        state.Routing.ProxyProcessPaths.Add(@"C:\Test\example.exe");
        type.GetField("state",flags).SetValue(window,state);
        const string input="vless://00000000-0000-4000-8000-000000000001@two.invalid:443?security=tls&type=tcp#demo";
        var qr = new ZXing.BarcodeWriter { Format=ZXing.BarcodeFormat.QR_CODE,
            Options=new ZXing.Common.EncodingOptions { Width=480,Height=480 } };
        string code=Path.Combine(root,"synthetic.png");
        using(var image=qr.Write(input)) image.Save(code,System.Drawing.Imaging.ImageFormat.Png);
        var values=QrImportService.ReadFile(code);
        Check(values.Length==1 && values[0]==input,"QR");
        var parsed=LinkParser.ImportDetailedAsync(values[0]).GetAwaiter().GetResult();
        var summary=type.GetMethod("ManualImportSummary",flags);
        var merge=type.GetMethod("MergeImportedProfiles",flags);
        string Preview() => (string)summary.Invoke(window,new object[]{parsed});
        Check(Preview().Contains("выборе всех 1"),"added");
        var preview=new ImportPreviewWindow(parsed,state.Visual,Preview());
        Check(!preview.IsVisible && preview.Accepted==null && state.Profiles.Count==1,"cancel without save");
        preview.Close();
        Check((int)merge.Invoke(window,new object[]{parsed})==1,"first import");
        Check(Preview().Contains("повторов 1"),"duplicate preview");
        Check((int)merge.Invoke(window,new object[]{parsed})==0 && state.Profiles.Count==2,"reimport");
        Check(state.SelectedProfileId==original.Id && state.Routing.DirectDomains.Contains("direct.invalid"),"selection and rules");
        string path=Path.Combine(root,"test.nova-settings");
        PortableConfigService.ExportSettingsOnly(state,path);
        var settings=PortableConfigService.ImportSettingsOnly(path);
        Check(settings.Profiles.Count==0 && !File.ReadAllText(path).Contains("two.invalid"),"settings leak");
        var target=new AppState();
        target.Profiles.Add(original);
        PortableConfigService.ApplySettingsOnly(target,settings);
        Check(target.Routing.ProxyProcessPaths.Contains(@"C:\Test\example.exe") && target.Routing.DirectDomains.Contains("direct.invalid") &&
            target.Profiles.Count==1 && ReferenceEquals(target.Profiles[0],original),"restore");
        foreach(var transport in new[]{"tcp","udp"}) {
            string file=Path.Combine(root,transport+".ovpn");
            File.WriteAllText(file,"client\ndev tun\nremote test.invalid 443\nproto "+transport+"\nauth-user-pass\n<ca>\n-----BEGIN CERTIFICATE-----\nQUJD\n-----END CERTIFICATE-----\n</ca>\n");
            var profile=OpenVpnProfile.FromFile(file);
            Check(profile.RequiresPassword && profile.Config.Contains("443 "+transport),"OpenVPN offline parser");
            Check(OpenVpnProfile.FromFile(file).Config==profile.Config && state.SelectedProfileId==original.Id,
                "same OpenVPN file has stable comparison key");
            try { OpenVpnProfile.Parse(File.ReadAllText(file)+"config external\n"); throw new Exception("external file"); }
            catch(FormatException) { checks++; }
        }
        var redact=typeof(LogSanitizer).GetMethod("SanitizeForReport",BindingFlags.Static|BindingFlags.NonPublic);
        foreach (var sample in new[]{"https://test.invalid/private-payload","token=private-payload","password: private-payload",
            "<auth-user-pass>\nprivate-payload\n</auth-user-pass>", "-----BEGIN PRIVATE KEY-----\nprivate-payload",
            "<tls-crypt>\nprivate-payload\n</tls-crypt>"})
            Check(!((string)redact.Invoke(null,new object[]{sample})).Contains("private-payload"),"redaction");
        window.Close();
        app.Shutdown();
        Console.WriteLine("PASS "+checks+" synthetic QR, preview, repeated import, settings, OpenVPN parser checks");
    }
}