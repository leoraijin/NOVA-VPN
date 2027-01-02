using System;
using System.IO;
using System.Diagnostics;
using System.Text;
using System.Threading;
using System.Security.Cryptography;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace NovaVpn;

internal sealed class OpenVpnSession : IDisposable
{
    internal const string Download = "https://swupdate.openvpn.org/community/releases/OpenVPN-2.7.10-I001-amd64.msi";
    internal const string Required = "Установите OpenVPN Community 2.7.10-I001 x64 с драйвером и стандартным каталогом установки.";
    readonly string signal = @"Global\NOVA.OpenVPN." + Guid.NewGuid().ToString("N");
    EventWaitHandle exit;
    Process process;
    MachineTunnelLease lease;
    SafeFileHandle job;
    volatile string message="Подключение…";
    internal bool StopConfirmed { get; private set; } = true;
    internal bool Running => process!=null && !process.HasExited;
    internal string Status => Running ? message : failure ?? "OpenVPN завершил работу. Проверьте драйвер, сервер и профиль.";
    volatile string failure;
    internal static string CheckInstallation(string dir)
    {
        foreach(var pair in new Dictionary<string,string>{
            ["openvpn.exe"]="45C1E0DC48EF98FB6B13B5907F32BC8CECFB58F774218F3232D4AB272E66468C",
            ["libcrypto-3-x64.dll"]="80AD2B316CBADC0077B839C14A9DA3B9CA52EA3262DE6465F6267BC030FA49A3",
            ["libssl-3-x64.dll"]="3054560B7B860052F9E8D29B2BD92AF79721A80D66B0F20252056BFC88E50E44",
            ["libpkcs11-helper-1.dll"]="3D6C0359E43BAEE4BD86317630AEE65E219895253488D51E9DC90917A83CE6F6"
        }){
            var file=Path.Combine(dir,pair.Key);
            if(!File.Exists(file) || (File.GetAttributes(file)&FileAttributes.ReparsePoint)!=0) throw new InvalidOperationException(Required);
            using var sha=SHA256.Create();
            using var stream=File.OpenRead(file);
            if(BitConverter.ToString(sha.ComputeHash(stream)).Replace("-","")!=pair.Value)throw new InvalidOperationException(Required);
        }
        return Path.Combine(dir,"openvpn.exe");
    }

    internal void Start(OpenVpnProfile profile,string user,string password)
    {
        var input=profile.Input(user,password);
        var dir=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),"OpenVPN","bin");
        Launch(dir, input, MachineTunnelLease.DesktopScope);
    }
    private void Launch(string dir,string input,string scope)
    {
        var exe=CheckInstallation(dir);
        lease=MachineTunnelLease.TryCreate(scope)??throw new TunnelLeaseBusyException();
        exit=new EventWaitHandle(false,EventResetMode.ManualReset,signal,out bool created);
        if(!created)throw new InvalidOperationException();
        var info=new ProcessStartInfo(exe,"--service "+signal+" 0 --config stdin"){
            WorkingDirectory=dir,UseShellExecute=false,CreateNoWindow=true,
            RedirectStandardInput=true,RedirectStandardOutput=true,RedirectStandardError=true
        };
        foreach(string key in new[]{"OPENSSL_CONF","OPENSSL_MODULES","OPENSSL_ENGINES","OPENSSL_CONF_INCLUDE"}) info.EnvironmentVariables.Remove(key);
        info.EnvironmentVariables["PATH"]=dir+";"+Environment.SystemDirectory+";"+Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        process=new Process{StartInfo=info};
        process.OutputDataReceived+=Observe; process.ErrorDataReceived+=Observe;
        StopConfirmed=false;
        if(!lease.StartChild(process)) { StopConfirmed=true; throw new InvalidOperationException(); }
        // The child cannot start a connection until we supply its config over the pipe.
        job=OwnedCoreProcess.AttachOpenVpnJob(process);
        process.BeginOutputReadLine(); process.BeginErrorReadLine();
        using(var stdin=process.StandardInput.BaseStream){
            var bytes=Encoding.ASCII.GetBytes(input);
            try{stdin.Write(bytes,0,bytes.Length);}finally{Array.Clear(bytes,0,bytes.Length);}
        }
    }

    void Observe(object sender,DataReceivedEventArgs e)
    {
        var line=e.Data;
        if(line==null)return;
        if(line.EndsWith("Initialization Sequence Completed",StringComparison.Ordinal)){message="Туннель OpenVPN поднят. Интернет отдельно не проверялся.";failure=null;}
        else if(line.Contains("AUTH_FAILED")) failure=message="Сервер отклонил логин или пароль.";
        else if(line.Contains("VERIFY ERROR")||line.Contains("TLS Error")) failure=message="Ошибка TLS. Проверьте сертификаты и доступность сервера.";
        else if(line.Contains("restarting")||line.Contains("Restart pause")) message="Восстановление соединения…";
        else if(line.Contains("Options error:")) failure=message="OpenVPN отклонил параметры профиля.";
        else if(line.Contains("No TAP")||line.Contains("no usable")||line.Contains("All ovpn-dco")) failure=message="Нет доступного адаптера OpenVPN.";
    }
    public void Dispose()
    {
        try {
            if(process!=null){
                try {
                    if(!process.HasExited) { exit?.Set(); if(!process.WaitForExit(6000))process.Kill(); }
                    StopConfirmed=process.HasExited || process.WaitForExit(2000);
                }
                catch(InvalidOperationException){}
                catch(System.ComponentModel.Win32Exception){}
            }
        }finally{
            job?.Dispose(); process?.Dispose();process=null;
            lease?.Dispose();lease=null;exit?.Dispose();exit=null;
        }
    }
}

internal sealed class OpenVpnCatalog
{
    readonly string dir;
    internal OpenVpnCatalog(string root){dir=Path.Combine(root,"OpenVPN");}
    internal Dictionary<string,OpenVpnProfile> Load()
    {
        var profiles=new Dictionary<string,OpenVpnProfile>();
        if(!Directory.Exists(dir))return profiles;
        PrivateRuntimeFiles.PrepareDirectory(dir);
        foreach(var path in Directory.EnumerateFiles(dir,"*.nova-ovpn")){
            var f=new FileInfo(path);
            if((f.Attributes&FileAttributes.ReparsePoint)!=0||f.Length>2*1024*1024)throw new InvalidDataException();
            var plain=ProtectedData.Unprotect(File.ReadAllBytes(path),null,DataProtectionScope.CurrentUser);
            try{profiles.Add(path,OpenVpnProfile.Parse(Encoding.UTF8.GetString(plain)));}
            finally{Array.Clear(plain,0,plain.Length);}
        }
        return profiles;
    }
    internal string Save(OpenVpnProfile profile)
    {
        PrivateRuntimeFiles.PrepareDirectory(dir);
        var plain=Encoding.UTF8.GetBytes(profile.Config);
        try{
            var data=ProtectedData.Protect(plain,null,DataProtectionScope.CurrentUser);
            var path=Path.Combine(dir,Guid.NewGuid().ToString("N")+".nova-ovpn");
            using(var file=new FileStream(path+".new",FileMode.CreateNew,FileAccess.Write,FileShare.None)){
                file.Write(data,0,data.Length);file.Flush(true);
            }
            File.Move(path+".new",path);
            return path;
        }finally{Array.Clear(plain,0,plain.Length);}
    }
}
