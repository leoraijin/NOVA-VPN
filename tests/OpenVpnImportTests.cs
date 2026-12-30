using System;
using System.IO;
using System.Reflection;
using System.Diagnostics;
using System.Threading;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using NovaVpn;

static class OpenVpnImportTests
{
    const BindingFlags Hidden=BindingFlags.Instance|BindingFlags.NonPublic;
    static Type Get(string type)=>typeof(OpenVpnProfile).Assembly.GetType("NovaVpn."+type,true);
    static void Check(bool success,string what){if(!success)throw new Exception(what);}
    static void Reject(string text){
        try{OpenVpnProfile.Parse(text);throw new Exception("Unsafe input accepted");}catch(FormatException){}
    }
    [STAThread] static int Main(string[] args)
    {
        try{Run(args);return 0;}
        catch(Exception e){Console.Error.WriteLine(e.GetBaseException().GetType().Name+" @ "+e.GetBaseException().StackTrace);return 1;}
    }
    static void Run(string[] args)
    {
        var bin=Path.GetFullPath(args[0]);
        bool tun=args.Length==2 && args[1]=="--runner-tun";
        if(tun && (Environment.GetEnvironmentVariable("GITHUB_ACTIONS")!="true" ||
            Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT")!="github-hosted"))throw new Exception();
        var work=Path.GetFullPath("ovpn-check-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try{
            var app=new Application{ShutdownMode=ShutdownMode.OnExplicitShutdown};
            var window=new MainWindow(true);
            var button=(Button)typeof(MainWindow).GetMethod("OpenVpnButton",Hidden).Invoke(window,null);
            Check(button.Name=="OpenVpnProfiles" && button.IsEnabled,"WPF entry");
            Console.WriteLine("WPF OpenVPN entry OK");
            var ssl=new ProcessStartInfo(Path.Combine(bin,"openssl.exe"),
                "req -x509 -newkey rsa:2048 -nodes -days 1 -subj /CN=NOVA-fixture -addext keyUsage=digitalSignature,keyEncipherment,keyCertSign -addext extendedKeyUsage=serverAuth,clientAuth -out fixture.crt -keyout fixture.key"){
                CreateNoWindow=true,UseShellExecute=false,RedirectStandardError=true,WorkingDirectory=work};
            ssl.EnvironmentVariables["OPENSSL_CONF"]="NUL";
            using(var gen=Process.Start(ssl)){gen.BeginErrorReadLine();Check(gen.WaitForExit(15000)&&gen.ExitCode==0,"cert generation");}
            var cert=File.ReadAllText(Path.Combine(work,"fixture.crt"));
            var key=File.ReadAllText(Path.Combine(work,"fixture.key"));
            string basis="client\ndev tun\nremote 127.0.0.1 39847\nnobind\nremote-cert-tls server\n<ca>\n"+cert+"</ca>\n";
            var certPair="<cert>\n"+cert+"</cert>\n<key>\n"+key+"</key>\n";
            string valid=basis+certPair;
            foreach(string extra in new[]{"up cmd","down cmd","plugin dll","config nested","management 127.0.0.1 1",
                "log bad","auth-user-pass pass.txt","ca ../ca.pem","script-security 2","cert C:\\key",
                "tls-verify test","<connection>\nup test\n</connection>","setenv opt up cmd","remote a 0",
                "remote a 99999","remote a 443 tcp-server","proto tcp-server","remote-cert-tls client","<auth-user-pass>\na\nb\n</auth-user-pass>"})
                Reject(valid+extra);
            Reject(basis); Reject(valid.Replace("</key>","</key>\nup test"));Reject(valid.Replace("client","client\0"));
            var auth=OpenVpnProfile.Parse(basis+"auth-user-pass\n");
            Check(auth.RequiresPassword,"auth");
            var input=typeof(OpenVpnProfile).GetMethod("Input",Hidden);
            foreach(string unsafeValue in new[]{"","x\ny","</auth-user-pass>","a\0b"}){
                try{input.Invoke(auth,new object[]{"test",unsafeValue});throw new Exception("auth injection");}
                catch(TargetInvocationException ex)when(ex.InnerException is FormatException){}
            }
            var cat=Get("OpenVpnCatalog");
            object vault=Activator.CreateInstance(cat,Hidden,null,new object[]{work},null);
            var path=(string)cat.GetMethod("Save",Hidden).Invoke(vault,new object[]{OpenVpnProfile.Parse(valid)});
            Check(!File.ReadAllText(path).Contains("PRIVATE KEY"),"plaintext");
            var loaded=(System.Collections.IDictionary)cat.GetMethod("Load",Hidden).Invoke(vault,null);
            Check(loaded.Count==1 && ((OpenVpnProfile)loaded[path]).Config==OpenVpnProfile.Parse(valid).Config,"roundtrip");
            Console.WriteLine("Unsafe options, auth, encrypted save/load OK");
            foreach(string proto in new[]{"udp","tcp"}){
                var file=Path.Combine(work,"profile.ovpn");
                File.WriteAllText(file,valid+"proto "+proto+"\n"+(proto=="tcp"?"auth-user-pass\n":""));
                var profile=OpenVpnProfile.FromFile(file);
                Check(profile.Config.Contains("39847 "+(proto=="tcp"?"tcp-client":"udp")),"proto");
                var start=new ProcessStartInfo(Path.Combine(bin,"openvpn.exe"),
                    "--dev null --disable-dco --ifconfig-noexec --route-noexec --ifconfig 10.77.88.1 10.77.88.2 --tls-server --ca fixture.crt --cert fixture.crt --key fixture.key --dh none --proto "+
                    (proto=="tcp"?"tcp-server":"udp")+" --local 127.0.0.1 --port 39847 --verb 3"+
                    (tun?" --push \"topology subnet\" --push \"ifconfig 10.77.88.2 255.255.255.0\"":"")){
                    CreateNoWindow=true,UseShellExecute=false,RedirectStandardOutput=true,RedirectStandardError=true,WorkingDirectory=work};
                using var server=Process.Start(start);
                try{
                    server.BeginOutputReadLine();server.BeginErrorReadLine();
                    Thread.Sleep(650);Check(!server.HasExited,"server");
                    var type=Get("OpenVpnSession");
                    using var client=(IDisposable)Activator.CreateInstance(type,true);
                    if(tun)type.GetMethod("Start",Hidden).Invoke(client,new object[]{profile,"test","test"});
                    else{
                        string config=(string)input.Invoke(profile,new object[]{"test","test"});
                        config=config.Replace("dev tun\n","dev null\ndisable-dco\nroute-noexec\nifconfig-noexec\n");
                        type.GetMethod("Launch",Hidden).Invoke(client,new object[]{bin,config,"Test-"+Guid.NewGuid().ToString("N")});
                    }
                    var proc=(Process)type.GetField("process",Hidden).GetValue(client);
                    string status="";
                    for(int i=0;i<200 && !proc.HasExited;i++){
                        status=(string)type.GetProperty("Status",Hidden).GetValue(client);
                        if(status.StartsWith("Туннель"))break;
                        Thread.Sleep(150);
                    }
                    Console.WriteLine(proto+" "+status+" exit="+proc.HasExited);
                    Check(!proc.HasExited && status.StartsWith("Туннель"),"TLS");
                    if(tun)Check(System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
                        .Any(n=>n.GetIPProperties().UnicastAddresses.Any(a=>a.Address.ToString()=="10.77.88.2")),"tun");
                    var timer=Stopwatch.StartNew();
                    client.Dispose();Check(timer.ElapsedMilliseconds<5900,"graceful exit");
                }finally{if(!server.HasExited)server.Kill();server.WaitForExit(4000);}
            }
            Console.WriteLine("OpenVPN import and loopback tests PASS");
        }finally{
            foreach(string f in Directory.GetFiles(work))File.Delete(f);
            foreach(string f in Directory.GetFiles(work,"*.nova-ovpn",SearchOption.AllDirectories))File.Delete(f);
            if(Directory.Exists(Path.Combine(work,"OpenVPN")))Directory.Delete(Path.Combine(work,"OpenVPN"));
            Directory.Delete(work);
        }
    }
}
