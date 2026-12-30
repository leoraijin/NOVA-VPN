using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Security.Cryptography;

namespace NovaVpn;

// No part of the original option stream is passed through. Only inline, bounded
// data and a small set of typed client options survive the import.
public sealed class OpenVpnProfile
{
    const int Limit = 1024 * 1024;
    public string Config { get; private set; }
    public string Endpoint { get; private set; }
    public bool RequiresPassword { get; private set; }
    public override string ToString() => Endpoint;
    private OpenVpnProfile() {}
    static FormatException Bad(int line) => new FormatException("OpenVPN · строка " + line +
        ". Недопустимый параметр. Нужен клиентский TUN-профиль со встроенными сертификатами, без внешних файлов, скриптов и плагинов.");
    public static OpenVpnProfile FromFile(string path)
    {
        if (!string.Equals(Path.GetExtension(path), ".ovpn", StringComparison.OrdinalIgnoreCase))
            throw new FormatException("Выберите файл .ovpn.");
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if(input.Length < 1 || input.Length > Limit) throw new FormatException("Размер .ovpn должен быть от 1 байта до 1 МБ.");
        var data = new byte[(int)input.Length];
        for(int i=0,n;i<data.Length;i+=n) if((n=input.Read(data,i,data.Length-i))==0) throw new EndOfStreamException();
        return Parse(new UTF8Encoding(false,true).GetString(data).TrimStart('\uFEFF'));
    }
    static string Protocol(string value)
    {
        if (value=="tcp" || value=="tcp4" || value=="tcp6") return value+"-client";
        if (!Regex.IsMatch(value,@"\A(?:udp[46]?|tcp[46]?-client)\z")) return null;
        return value;
    }
    static string Port(string value,int line)
    {
        if (!Regex.IsMatch(value,@"\A[0-9]{1,5}\z") || !ushort.TryParse(value,out var p) || p==0) throw Bad(line);
        return p.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }
    static readonly Dictionary<string,string> Allowed = new Dictionary<string,string> {
        {"auth","SHA(1|256|384|512)"},{"cipher","AES-(128|192|256)-(CBC|GCM)|CHACHA20-POLY1305"},
        {"data-ciphers","(?:AES-(?:128|192|256)-(?:GCM|CBC)|CHACHA20-POLY1305)(?::(?:AES-(?:128|192|256)-(?:GCM|CBC)|CHACHA20-POLY1305)){0,7}"},
        {"data-ciphers-fallback","AES-(128|192|256)-(CBC|GCM)"},{"tls-version-min",@"1\.[23]"},
        {"key-direction","0|1"},{"topology","subnet|net30|p2p"},{"explicit-exit-notify","[1-5]?"},
        {"verify-x509-name",@"[a-zA-Z0-9._-]{1,200}(?: name)?"},
        {"tun-mtu","1[0-9]{3}"},{"mssfix","(?:[89][0-9]{2}|1[0-9]{3})?"},
        {"remote-random",""},{"persist-key",""},{"persist-tun",""},{"auth-nocache",""},
        {"redirect-gateway","(?:def1)?(?: ipv6)?"},{"block-outside-dns",""},
        {"reneg-sec","[0-9]{1,6}"},{"keepalive","[1-9][0-9]{0,2} [1-9][0-9]{0,3}"}
    };
    public static OpenVpnProfile Parse(string source)
    {
        if (string.IsNullOrEmpty(source) || source.Length>Limit || source.IndexOf('\0')>=0) throw Bad(1);
        var lines=source.Replace("\r\n","\n").Split('\n');
        var blocks=new Dictionary<string,string>();
        var options=new List<string>();
        var remotes=new List<string[]>();
        var seen=new HashSet<string>();
        string proto="udp",port="1194";
        for(int i=0;i<lines.Length;i++){
            int n=i+1;
            var raw=lines[i].Trim();
            if(raw.Length==0 || raw.StartsWith("#") || raw.StartsWith(";")) continue;
            if(raw.Length>512 || Regex.IsMatch(raw,@"[^\x20-\x7e\t]")) throw Bad(n);
            if(raw.StartsWith("<")){
                if(!Regex.IsMatch(raw,@"\A<(ca|cert|key|tls-auth|tls-crypt)>\z")) throw Bad(n);
                var tag=raw.Trim('<','>');
                if(blocks.ContainsKey(tag)) throw Bad(n);
                var blob=new StringBuilder();
                while(++i<lines.Length && lines[i].Trim()!="</"+tag+">"){
                    string l=lines[i].Trim();
                    if(l.Length==0 || l.StartsWith("#"))continue;
                    if(l.Length>256 || !Regex.IsMatch(l,@"\A[A-Za-z0-9+/= -]+\z"))throw Bad(i+1);
                    blob.Append(l).Append('\n');
                    if(blob.Length>131072)throw Bad(n);
                }
                string body=blob.ToString();
                string kind=tag=="key"?"(?:RSA |EC |)PRIVATE KEY":tag.StartsWith("tls-")?"OpenVPN Static key V1":"CERTIFICATE";
                if(i==lines.Length || !Regex.IsMatch(body,@"\A-----BEGIN "+kind+@"-----\n") ||
                   !Regex.IsMatch(body,@"\n-----END "+kind+@"-----\n\z") || body.Contains("ENCRYPTED"))throw Bad(n);
                blocks[tag]=raw+"\n"+body+"</"+tag+">\n";continue;
            }
            var tokens=Regex.Split(Regex.Replace(raw,@"[ \t]+[#;].*$","").Trim(),@"[ \t]+");
            string key=tokens[0], arg=string.Join(" ",tokens.Skip(1));
            if(key!="remote" && !seen.Add(key))throw Bad(n);
            switch(key){
                case "remote":
                    if(tokens.Length<2 || tokens.Length>4 || remotes.Count>=16 ||
                       !Regex.IsMatch(tokens[1],@"\A[A-Za-z0-9:][A-Za-z0-9.:-]{0,252}\z") ||
                       Uri.CheckHostName(tokens[1])==UriHostNameType.Unknown)throw Bad(n);
                    if(tokens.Length==4 && Protocol(tokens[3])==null)throw Bad(n);
                    remotes.Add(new[]{tokens[1],tokens.Length>2?Port(tokens[2],n):null,tokens.Length==4?Protocol(tokens[3]):null});
                    break;
                case "proto": proto=Protocol(arg)??throw Bad(n);break;
                case "port":case "rport": if(seen.Contains("port")&&seen.Contains("rport"))throw Bad(n);port=Port(arg,n);break;
                case "client":case "nobind":case "pull":case "tls-client":case "auth-user-pass":
                    if(arg!="")throw Bad(n);break;
                case "remote-cert-tls":if(arg!="server")throw Bad(n);break;
                case "dev":if(arg!="tun")throw Bad(n);break;
                case "resolv-retry":if(!Regex.IsMatch(arg,@"\A(infinite|[0-9]{1,3})\z"))throw Bad(n);break;
                case "verb":if(!Regex.IsMatch(arg,@"\A[0-9]\z"))throw Bad(n);break;
                case "ca":case "cert":case "key":case "tls-crypt":case "tls-auth":
                    if(arg!="[inline]")throw Bad(n);break;
                default:
                    if(!Allowed.TryGetValue(key,out var pattern)||!Regex.IsMatch(arg,@"\A(?:"+pattern+@")\z"))throw Bad(n);
                    options.Add(key+(arg==""?"":" "+arg));break;
            }
        }
        bool auth=seen.Contains("auth-user-pass");
        if(!seen.Contains("client") || !seen.Contains("dev") || remotes.Count==0 || !blocks.ContainsKey("ca") ||
           blocks.ContainsKey("cert")!=blocks.ContainsKey("key") || (!auth&&!blocks.ContainsKey("cert")) ||
           (blocks.ContainsKey("tls-auth")&&blocks.ContainsKey("tls-crypt")) ||
           (seen.Contains("key-direction")&&!blocks.ContainsKey("tls-auth")) ||
           new[]{"ca","cert","key","tls-auth","tls-crypt"}.Any(k=>seen.Contains(k)&&!blocks.ContainsKey(k)))
            throw new FormatException("Нужны client, dev tun, remote, встроенный CA и пара cert/key либо auth-user-pass. Проверьте блоки TLS.");
        var output=new StringBuilder("client\ndev tun\nnobind\nremote-cert-tls server\n");
        foreach(var r in remotes)output.Append("remote "+r[0]+" "+(r[1]??port)+" "+(r[2]??proto)+"\n");
        foreach(var opt in options)output.Append(opt+"\n");
        if(auth)output.Append("auth-user-pass\n");
        foreach(var block in blocks.Values)output.Append(block);
        if(output.Length>Limit)throw Bad(1);
        var first=remotes[0];
        return new OpenVpnProfile{Config=output.ToString(),RequiresPassword=auth,
            Endpoint=first[0]+" · "+(first[2]??proto)+" · "+(first[1]??port)+(remotes.Count>1?" +"+(remotes.Count-1):"")};
    }

    internal string Input(string user,string password)
    {
        var config=Parse(Config).Config;
        if(RequiresPassword){
            foreach(var value in new[]{user,password})
                if(string.IsNullOrWhiteSpace(value)||value.Length>120||!Regex.IsMatch(value,@"\A[\x20-\x3b\x3d\x3f-\x7e]+\z"))
                    throw new FormatException("Введите логин и пароль до 120 символов ASCII без угловых скобок.");
            config=config.Replace("\nauth-user-pass\n","\n<auth-user-pass>\n"+user+"\n"+password+"\n</auth-user-pass>\n");
        }
        return "script-security 1\nverb 3\nauth-retry none\nconnect-retry-max 2\n"+config;
    }
}
