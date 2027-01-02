using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using NovaVpn;

[assembly: AssemblyFileVersion("9.9.9.0")]

internal static class UpdateDownloadTests
{
    private sealed class Handler : HttpMessageHandler
    {
        internal byte[] Payload;
        internal int Calls;
        internal string Redirect;
        internal int Hops, PerHopMs;
        internal bool UnknownLength, Stall, Partial, Drift;
        internal int DeadlineMs = 5000;
        internal HttpStatusCode Status = HttpStatusCode.OK;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Calls++;
            if (PerHopMs > 0) await Task.Delay(PerHopMs); // Deliberately ignores cancellation.
            var response = new HttpResponseMessage(Status) { RequestMessage = request };
            if (Calls <= Hops)
            {
                response.StatusCode = HttpStatusCode.Redirect;
                if (Redirect != null) response.Headers.Location = new Uri(Redirect, UriKind.RelativeOrAbsolute);
                return response;
            }
            if (Drift) response.RequestMessage = new HttpRequestMessage(HttpMethod.Get, "https://other.invalid/file");
            if (Stall || UnknownLength)
                response.Content = new StreamContent(new FixtureStream(Payload, Stall));
            else response.Content = new ByteArrayContent(Payload);
            if (Partial) response.Content.Headers.ContentRange = new System.Net.Http.Headers.ContentRangeHeaderValue(0, 7, 9);
            return response;
        }
    }
    private sealed class FixtureStream : MemoryStream
    {
        private readonly bool stall;
        internal FixtureStream(byte[] payload, bool stall) : base(payload) { this.stall = stall; }
        public override bool CanSeek => false;
        public override Task<int> ReadAsync(byte[] bytes, int offset, int count, CancellationToken token)
        {
            if (stall) return new TaskCompletionSource<int>().Task;
            return base.ReadAsync(bytes, offset, count, token);
        }
    }
    private static void Check(bool value, string message) { if (!value) throw new Exception(message); }
    private static string Hash(byte[] bytes) { using (var sha = SHA256.Create()) return BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant(); }
    private static AppReleaseInfo Release(byte[] bytes) { return new AppReleaseInfo {
        Version = new Version(9, 9, 9, 0), Tag = "v9.9.9", AssetName = "NOVA.VPN.Setup.9.9.9.exe",
        DownloadUrl = "https://github.com/leoraijin/NOVA-VPN/releases/download/v9.9.9/NOVA.VPN.Setup.9.9.9.exe",
        Size = bytes.Length, Sha256 = Hash(bytes) }; }
    private static void Case(string folder, string name, byte[] bytes, Action<AppReleaseInfo, Handler> change, bool success, bool existing = false)
    {
        string path = Path.Combine(folder, name + ".exe");
        var handler = new Handler { Payload = bytes };
        var release = Release(bytes);
        change(release, handler);
        using (var service = (AppUpdateService)Activator.CreateInstance(typeof(AppUpdateService),
            BindingFlags.NonPublic | BindingFlags.Instance, null,
            new object[] { handler, TimeSpan.FromMilliseconds(handler.DeadlineMs) }, null))
        {
            if (existing) File.WriteAllText(path, "preserve-existing");
            bool completed = false;
            try { service.DownloadInstallerAsync(release, path).GetAwaiter().GetResult(); completed = true; }
            catch (Exception e) {
                if (success || ((handler.Stall || handler.PerHopMs > 0) && !(e is TimeoutException) && !(e is OperationCanceledException))) throw;
            }
            if (handler.PerHopMs > 0) Check(handler.Calls >= 1 && handler.Calls <= handler.Hops + 1, "invalid timed calls");
            else if (handler.Hops > 0) Check(handler.Calls == (success ? handler.Hops + 1 : handler.Hops > 3 ? 4 : 1), name + " unexpected follow");
            if (handler.UnknownLength || handler.Stall) Check(handler.Calls == 1, name + " body not tested");
            cases++;
            Check(completed == success, "Incorrect result: " + name);
            if (existing) Check(File.ReadAllText(path) == "preserve-existing", "Existing destination overwritten");
            else Check(File.Exists(path) == success, "Incomplete or invalid download retained: " + name);
            if (success) Check(Hash(File.ReadAllBytes(path)) == release.Sha256, "Wrong file content");
            if (File.Exists(path)) File.Delete(path);
        }
    }
    private static int cases;
    private static FileStream Verify(AppReleaseInfo release, string path) =>
        (FileStream)typeof(AppUpdateService).GetMethod("OpenVerifiedInstaller", BindingFlags.NonPublic | BindingFlags.Static)
            .Invoke(null, new object[] { release, path });

    private static void RejectLaunch(AppReleaseInfo release, string path)
    {
        try { using (Verify(release, path)) { } }
        catch (TargetInvocationException e) when (e.InnerException is InvalidDataException) { return; }
        throw new Exception("Unverified file accepted");
    }

    private static void Metadata(string folder, byte[] bytes)
    {
        foreach (var name in new[] { "NOVA.VPN.Setup.9.9.9.exe", "NOVA VPN Setup 9.9.9.exe" })
        {
            string root = "https://github.com/leoraijin/NOVA-VPN/releases/";
            var json = new System.Web.Script.Serialization.JavaScriptSerializer().Serialize(new {
                tag_name="v9.9.9", html_url=root+"tag/v9.9.9", assets=new[] {
                    new { name, browser_download_url=root+"download/v9.9.9/"+Uri.EscapeDataString(name),
                        size=bytes.Length, digest="sha256:"+Hash(bytes) }
                }
            });
            var parsed = AppUpdateService.ParseLatestRelease(json);
            Check(parsed.AssetName == name && parsed.Version == new Version(9,9,9,0), "Legacy metadata");
            Case(folder, "legacy-metadata", bytes, (r,h) => {
                r.AssetName = parsed.AssetName; r.DownloadUrl = parsed.DownloadUrl;
            }, true);
        }
    }

    private static void Prelaunch(string folder)
    {
        string path = Path.Combine(folder, "verify.exe");
        var bytes = File.ReadAllBytes(Assembly.GetExecutingAssembly().Location);
        var release = Release(bytes);
        File.WriteAllBytes(path, bytes);
        using (Verify(release, path))
        {
            bool refused = false;
            try { using (File.Open(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite)) { } }
            catch (IOException) { refused = true; }
            Check(refused, "Verified file remained writable");
        }
        release.Version = new Version(9,9,8,0);
        release.Tag = "v9.9.8";
        release.DownloadUrl = release.DownloadUrl.Replace("9.9.9","9.9.8");
        release.AssetName = release.AssetName.Replace("9.9.9","9.9.8");
        RejectLaunch(release, path);
        release = Release(bytes);
        bytes[bytes.Length-1] ^= 1;
        File.WriteAllBytes(path, bytes);
        RejectLaunch(release, path);
        File.WriteAllBytes(path, new byte[] { 77,90,1,2 });
        RejectLaunch(release, path);
        RejectLaunch(Release(File.ReadAllBytes(path)), path);
        File.Delete(path);
    }

    public static int Main(string[] args)
    {
        try {
            string folder = Path.Combine(Path.GetFullPath(args[0]), "updater-fixture-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            byte[] bytes = new byte[] { 77, 90, 1, 2, 3, 4, 5, 6 };
            Case(folder, "valid", bytes, (r,h) => {}, true);
            Case(folder, "hash-mismatch", bytes, (r,h) => r.Sha256 = new string('a',64), false);
            Case(folder, "missing-hash", bytes, (r,h) => r.Sha256 = null, false);
            Case(folder, "invalid-hash", bytes, (r,h) => r.Sha256 = new string('z',64), false);
            Case(folder, "truncated", bytes, (r,h) => r.Size++, false);
            Case(folder, "too-large", bytes, (r,h) => r.Size = 201L * 1024 * 1024, false);
            Case(folder, "wrong-header", new byte[] { 1,2,3,4 }, (r,h) => {}, false);
            Case(folder, "http-error", bytes, (r,h) => h.Status = HttpStatusCode.NotFound, false);
            Case(folder, "untrusted-url", bytes, (r,h) => r.DownloadUrl = "https://example.org/update.exe", false);
            Case(folder, "existing", bytes, (r,h) => {}, false, true);
            const string asset = "https://release-assets.githubusercontent.com/github-production-release-asset/123/12345678-9abc-4def-8012-3456789abcde?sig=fake%2Btest";
            Case(folder, "redirect", bytes, (r,h) => { h.Hops=1; h.Redirect=asset; }, true);
            Case(folder, "legacy", bytes, (r,h) => { h.Hops=1; h.Redirect=asset.Replace("release-assets.", "objects.").Replace("asset/","asset-2e65be/"); }, true);
            Case(folder, "cap", bytes, (r,h) => { h.Hops=3; h.Redirect=asset; }, true);
            Case(folder, "loop", bytes, (r,h) => { h.Hops=4; h.Redirect=asset; }, false);
            int i=0;
            foreach (var bad in new[] { null, "/relative", asset.Replace("https:", "http:"),
                asset.Replace(".com/", ".com:8443/"), asset.Replace(".com/", ".com.invalid/"),
                asset.Replace("https://", "https://user@"), asset.Replace("/123/", "/123/../123/"),
                asset.Replace("/123/", "/123%2Fextra/"), asset.Replace("/123/", "/%2e%2e/123/"),
                asset.Replace("github-production-release-asset", "other"), asset+"#fragment" })
                Case(folder, "blocked"+i++, bytes, (r,h) => { h.Hops=1; h.Redirect=bad; }, false);
            Case(folder, "port", bytes, (r,h) => r.DownloadUrl=r.DownloadUrl.Replace(".com/", ".com:8080/"), false);
            Case(folder, "drift", bytes, (r,h) => h.Drift=true, false);
            Case(folder, "range", bytes, (r,h) => h.Partial=true, false);
            Case(folder, "206", bytes, (r,h) => h.Status=HttpStatusCode.PartialContent, false);
            Case(folder, "stream", bytes, (r,h) => h.UnknownLength=true, true);
            Case(folder, "short", bytes, (r,h) => { h.UnknownLength=true; r.Size++; }, false);
            Case(folder, "over", bytes, (r,h) => { h.UnknownLength=true; r.Size--; }, false);
            var timer = System.Diagnostics.Stopwatch.StartNew();
            Case(folder, "hung", bytes, (r,h) => { h.Stall=true; h.DeadlineMs=150; }, false);
            Check(timer.ElapsedMilliseconds >= 80 && timer.ElapsedMilliseconds < 3000, "Stream deadline not enforced");
            Case(folder, "deadline-chain", bytes, (r,h) => {
                h.Hops=3; h.Redirect=asset; h.PerHopMs=120; h.DeadlineMs=290;
            }, false);
            Case(folder, "wrong-version", bytes, (r,h) => r.Version=new Version(1,2,3,0), false);
            Metadata(folder,bytes);
            Prelaunch(folder);
            string installer = Path.Combine(folder, "installer with spaces.exe");
            string target = Path.Combine(folder, "NOVA VPN") + Path.DirectorySeparatorChar;
            var plan = AppUpdateService.CreateInstallerStartInfo(installer, target, 123);
            Check(plan.FileName == installer && plan.UseShellExecute && plan.Verb == "runas", "Not a local elevated installer launch");
            Check(plan.WorkingDirectory == folder && plan.Arguments == "--update-path " + AppUpdateService.QuoteWindowsArgument(Path.GetFullPath(target)) + " --wait-pid 123 --delete-self-on-reboot", "Incorrect update arguments");
            bool rejected = false;
            try { AppUpdateService.CreateInstallerStartInfo(installer, target, 0); } catch (ArgumentOutOfRangeException) { rejected = true; }
            Check(rejected, "Invalid PID accepted");
            Directory.Delete(folder);
            Console.WriteLine("PASS: " + cases + " download cases; prelaunch lock, version and mutation checks; local elevated installer plan and safe arguments. No real installer or VPN was launched.");
            return 0;
        } catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
    }
}
