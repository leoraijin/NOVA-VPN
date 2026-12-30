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
    static void Check(bool success,string what){
        if(!success){Console.Error.WriteLine("Lab assertion failed: "+what);throw new Exception(what);}
    }
    static void Reject(string text){
        try{OpenVpnProfile.Parse(text);throw new Exception("Unsafe input accepted");}catch(FormatException){}
    }
    // Only the synthetic, loopback-only process pair is observed. Never echo log text.
    sealed class FixtureSignals
    {
        readonly string role;
        public volatile bool Ready, PeerId, DataV2Missing;
        readonly System.Collections.Generic.HashSet<string> once=new System.Collections.Generic.HashSet<string>();
        public FixtureSignals(string value){role=value;}
        public void Observe(object sender,DataReceivedEventArgs args){
            string s=args.Data;
            if(string.IsNullOrEmpty(s))return;
            lock(once){
                void Stage(string name){if(once.Add(name))Console.WriteLine(role+" "+name);}
                if(s.Contains("Initialization Sequence Completed")){Ready=true;Stage("ready");}
                if(s.Contains("Peer Connection Initiated"))Stage("tls-peer");
                if(s.Contains("VERIFY ERROR"))Stage("certificate-rejected");
                if(s.Contains("TLS Error"))Stage("tls-error");
                if(s.Contains("PUSH_REPLY")){
                    Stage("push-reply");
                    if(s.Contains("peer-id ")){PeerId=true;Stage("peer-id");}
                }
                if(s.Contains("Server did not request DATA_V2")||s.Contains("incompatible with data channel offload")){
                    DataV2Missing=true;Stage("dco-options-incompatible");
                }
                if(s.Contains("TAP-WIN32")||s.Contains("tap-windows6"))Stage("tap");
                if(s.Contains("ovpn-dco")||s.Contains("DCO device"))Stage("dco");
                if(s.Contains("Access is denied"))Stage("access-denied");
                if(s.Contains("Options error:"))Stage("invalid-options");
                if(s.Contains("No TAP")||s.Contains("no usable")||s.Contains("All ovpn-dco")||s.Contains("All TAP"))Stage("no-free-adapter");
                if(s.Contains("NETSH:")||s.Contains("netsh command failed"))Stage("netsh");
                if(s.Contains("ifconfig") && s.Contains("failed"))Stage("ifconfig-failed");
                if(s.Contains("MULTI: bad source"))Stage("unexpected-client-ip");
                if(s.Contains("Cannot open")||s.Contains("cannot open"))Stage("device-open-failed");
                if(s.Contains("route addition failed"))Stage("route-failed");
                if(s.Contains("SIGUSR1"))Stage("restart");
                if(s.Contains("Data Channel:"))Stage("data-channel");
                if(s.Contains("Exiting due to fatal error"))Stage("fatal");
                if(role=="fixture-server"){
                    foreach(int length in Payloads){
                        if(s.Contains("TUN WRITE ["+(length+28)+"]"))Stage("decrypted-"+length);
                    }
                }
            }
        }
        public bool Received(int size){lock(once)return once.Contains("decrypted-"+size);}
    }
    static readonly int[] Payloads={351,529,701};
    static System.Net.NetworkInformation.NetworkInterface Adapter(string address) =>
        System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(n=>
            n.OperationalStatus==System.Net.NetworkInformation.OperationalStatus.Up &&
            n.GetIPProperties().UnicastAddresses.Any(a=>a.Address.ToString()==address));
    // An Up NIC can expose a tentative address before Winsock accepts bind().
    // Wait only on the two synthetic tunnel addresses, without changing DAD or routing.
    static System.Net.Sockets.UdpClient BindFixtureClient(){
        var local=new System.Net.IPEndPoint(System.Net.IPAddress.Parse("10.77.88.2"),0);
        var timer=Stopwatch.StartNew();
        string last=null;
        while(timer.ElapsedMilliseconds<15000){
            var nic=Adapter("10.77.88.2");
            var addr=nic?.GetIPProperties().UnicastAddresses.FirstOrDefault(a=>a.Address.Equals(local.Address));
            var state=addr?.DuplicateAddressDetectionState;
            var stage=state?.ToString()??"waiting";
            if(last!=stage){Console.WriteLine("fixture-client address state "+stage);last=stage;}
            Check(state!=System.Net.NetworkInformation.DuplicateAddressDetectionState.Duplicate,"duplicate fixture address");
            if(state==System.Net.NetworkInformation.DuplicateAddressDetectionState.Preferred){
                var sock=new System.Net.Sockets.UdpClient(System.Net.Sockets.AddressFamily.InterNetwork);
                try{
                    sock.Client.Bind(local);
                    Console.WriteLine("fixture-client bound in "+timer.ElapsedMilliseconds+" ms");
                    return sock;
                }catch(System.Net.Sockets.SocketException e){
                    sock.Dispose();
                    Console.Error.WriteLine("fixture-client bind Winsock="+e.NativeErrorCode);
                    if(e.SocketErrorCode!=System.Net.Sockets.SocketError.AddressNotAvailable)throw;
                }
            }
            Thread.Sleep(200);
        }
        throw new TimeoutException("fixture-client bind readiness");
    }
    static void CheckTraffic(FixtureSignals server){
        using var sock=BindFixtureClient();
        var clientNic=Adapter("10.77.88.2");
        var serverNic=Adapter("10.77.89.1");
        Check(clientNic!=null && serverNic!=null && clientNic.Id!=serverNic.Id,"distinct adapters");
        Console.WriteLine("Both expected tunnel addresses are up on separate interfaces");
        Check(sock.Client.LocalEndPoint is System.Net.IPEndPoint ep && ep.Address.ToString()=="10.77.88.2","bound to client tunnel");
        sock.Client.SetSocketOption(System.Net.Sockets.SocketOptionLevel.IP,(System.Net.Sockets.SocketOptionName)31,
            System.Net.IPAddress.HostToNetworkOrder(clientNic.GetIPProperties().GetIPv4Properties().Index));
        // Not a local IP. Only the client's on-link /24 covers this destination.
        var target=new System.Net.IPEndPoint(System.Net.IPAddress.Parse("10.77.88.9"),39450);
        foreach(int length in Payloads){
            var bytes=new byte[length];
            for(int i=0;i<20 && !server.Received(length);i++){
                sock.Send(bytes,length,target);Thread.Sleep(250);
            }
            Check(server.Received(length),"server received decrypted test packet");
        }
    }
    [STAThread] static int Main(string[] args)
    {
        try{Run(args);return 0;}
        catch(Exception e){
            if(e.GetBaseException() is System.Net.Sockets.SocketException se)Console.Error.WriteLine("Lab Winsock="+se.NativeErrorCode);
            Console.Error.WriteLine(e.GetBaseException().GetType().Name+" @ "+e.GetBaseException().StackTrace);return 1;}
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
                Console.WriteLine("Lab transport "+proto+" TUN="+tun);
                var file=Path.Combine(work,"profile.ovpn");
                File.WriteAllText(file,valid+"proto "+proto+"\n"+(proto=="tcp"?"auth-user-pass\n":""));
                var profile=OpenVpnProfile.FromFile(file);
                Check(profile.Config.Contains("39847 "+(proto=="tcp"?"tcp-client":"udp")),"proto");
                // A TLS P2P endpoint in pull mode cannot negotiate the peer-id needed by Windows DCO.
                // Multi-client server mode negotiates it, with a different NIC/subnet on each side.
                string eventName=@"Global\NOVA.OpenVPN.Fixture."+Guid.NewGuid().ToString("N");
                using var stop=new EventWaitHandle(false,EventResetMode.ManualReset,eventName);
                string device=tun
                    ? "--mode server --dev tun --disable-dco --topology subnet "+
                      "--ifconfig 10.77.89.1 255.255.255.0 --ifconfig-pool 10.77.88.2 10.77.88.3 255.255.255.0 "+
                      "--push \"topology subnet\" --push \"route-gateway 10.77.88.1\" --ip-win32 netsh "
                    : "--dev null --disable-dco --ifconfig-noexec --route-noexec --ifconfig 10.77.88.1 10.77.88.2 ";
                var start=new ProcessStartInfo(Path.Combine(bin,"openvpn.exe"),
                    device+"--service "+eventName+" 0 --tls-server --ca fixture.crt --cert fixture.crt --key fixture.key --dh none --proto "+
                    (proto=="tcp"?"tcp-server":"udp")+" --local 127.0.0.1 --port 39847 --verb 6"){
                    CreateNoWindow=true,UseShellExecute=false,RedirectStandardOutput=true,RedirectStandardError=true,WorkingDirectory=work};
                var signals=new FixtureSignals("fixture-server");
                using var server=Process.Start(start);
                try{
                    server.OutputDataReceived+=signals.Observe;server.ErrorDataReceived+=signals.Observe;
                    server.BeginOutputReadLine();server.BeginErrorReadLine();
                    if(tun){
                        for(int i=0;i<240&&!server.HasExited&&(!signals.Ready||Adapter("10.77.89.1")==null);i++)Thread.Sleep(200);
                        Check(signals.Ready && Adapter("10.77.89.1")!=null,"real server ready");
                    }else Thread.Sleep(650);
                    Check(!server.HasExited,"server");
                    var type=Get("OpenVpnSession");
                    using var client=(IDisposable)Activator.CreateInstance(type,true);
                    if(tun)type.GetMethod("Start",Hidden).Invoke(client,new object[]{profile,"test","test"});
                    else{
                        string config=(string)input.Invoke(profile,new object[]{"test","test"});
                        config=config.Replace("dev tun\n","dev null\ndisable-dco\nroute-noexec\nifconfig-noexec\n");
                        type.GetMethod("Launch",Hidden).Invoke(client,new object[]{bin,config,"Test-"+Guid.NewGuid().ToString("N")});
                    }
                    var proc=(Process)type.GetField("process",Hidden).GetValue(client);
                    var clientSignals=new FixtureSignals("fixture-client");
                    proc.OutputDataReceived+=clientSignals.Observe;proc.ErrorDataReceived+=clientSignals.Observe;
                    string status="";
                    for(int i=0;i<300 && !proc.HasExited;i++){
                        status=(string)type.GetProperty("Status",Hidden).GetValue(client);
                        if(status.StartsWith("Туннель"))break;
                        Thread.Sleep(150);
                    }
                    Console.WriteLine(proto+" "+status+" exit="+proc.HasExited);
                    Check(!proc.HasExited && status.StartsWith("Туннель"),"TLS");
                    if(tun){
                        Check(signals.PeerId && !clientSignals.DataV2Missing,"DATA_V2 peer-id");
                        CheckTraffic(signals);
                        Check(!proc.HasExited && !server.HasExited,"session survived transfer");
                    }
                    var timer=Stopwatch.StartNew();
                    client.Dispose();Check(timer.ElapsedMilliseconds<5900,"graceful exit");
                }finally{
                    stop.Set();
                    if(!server.WaitForExit(7000)){server.Kill();server.WaitForExit(4000);}
                }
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
