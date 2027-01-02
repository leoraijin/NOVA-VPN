using System.Collections;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace NovaVpn;

public sealed class AppReleaseInfo
{
	public Version Version { get; set; }
	public string Tag { get; set; }
	public string AssetName { get; set; }
	public string DownloadUrl { get; set; }
	public string ReleaseUrl { get; set; }
	public long Size { get; set; }
	public string Sha256 { get; set; }
}

public sealed class AppUpdateService : IDisposable
{
	public static System.Diagnostics.ProcessStartInfo CreateInstallerStartInfo(string installerPath, string installDirectory, int processId)
	{
		if (processId <= 0) throw new ArgumentOutOfRangeException(nameof(processId));
		string path = Path.GetFullPath(installerPath);
		if (!String.Equals(Path.GetExtension(path), ".exe", StringComparison.OrdinalIgnoreCase))
			throw new InvalidDataException("Обновление должно быть Windows-установщиком.");
		return new System.Diagnostics.ProcessStartInfo(path) {
			Arguments = "--update-path " + QuoteWindowsArgument(Path.GetFullPath(installDirectory)) +
				" --wait-pid " + processId.ToString(CultureInfo.InvariantCulture) + " --delete-self-on-reboot",
			UseShellExecute = true, Verb = "runas", WorkingDirectory = Path.GetDirectoryName(path)
		};
	}
	public static string QuoteWindowsArgument(string value)
	{
		if (value == null) throw new ArgumentNullException(nameof(value));
		var result = new System.Text.StringBuilder("\"");
		int slashes = 0;
		foreach (char ch in value)
		{
			if (ch == '\\') { slashes++; continue; }
			if (ch == '"') result.Append('\\', slashes * 2 + 1);
			else result.Append('\\', slashes);
			result.Append(ch);
			slashes = 0;
		}
		result.Append('\\', slashes * 2);
		return result.Append('"').ToString();
	}
	private const string Owner = "leoraijin";
	private const string Repository = "NOVA-VPN";
	private const long MaximumInstallerSize = 200L * 1024L * 1024L;
	public static string LatestReleasePageUrl => "https://github.com/" + Owner + "/" + Repository + "/releases/latest";

    private readonly HttpClient client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
    private readonly HttpClient downloadClient;
    private readonly TimeSpan downloadDeadline;

    public AppUpdateService() : this(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false },
        TimeSpan.FromMinutes(3)) { }

    internal AppUpdateService(HttpMessageHandler handler, TimeSpan deadline)
    {
        downloadClient = new HttpClient(handler);
        downloadDeadline = deadline;
		client.Timeout = TimeSpan.FromSeconds(15);
		client.DefaultRequestHeaders.UserAgent.ParseAdd("NOVA-VPN-Desktop/2.3.15");
		client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
		downloadClient.Timeout = Timeout.InfiniteTimeSpan;
		downloadClient.DefaultRequestHeaders.UserAgent.ParseAdd("NOVA-VPN-Desktop/2.3.15");
	}

	public async Task<AppReleaseInfo> GetLatestAsync()
	{
		string endpoint = "https://api.github.com/repos/" + Uri.EscapeDataString(Owner) + "/" + Uri.EscapeDataString(Repository) + "/releases/latest";
		using (HttpResponseMessage response = await client.GetAsync(endpoint))
		{
            if (response.StatusCode != System.Net.HttpStatusCode.OK)
                throw new HttpRequestException("GitHub не вернул сведения о релизе.");
			return ParseLatestRelease(await response.Content.ReadAsStringAsync());
		}
	}

	public static bool IsOlderThanInstalled(Version installedVersion, Version releaseVersion)
	{
		return installedVersion != null && releaseVersion != null && releaseVersion.CompareTo(installedVersion) < 0;
	}

	public static bool IsUpdateAvailable(Version installedVersion, Version releaseVersion)
	{
		return installedVersion != null && releaseVersion != null && releaseVersion.CompareTo(installedVersion) > 0;
	}

    // Signed query strings are opaque. Match the original path before URI normalization.
    private static bool IsAssetLocation(Uri uri)
    {
        if (uri == null || !uri.IsAbsoluteUri || uri.Scheme != Uri.UriSchemeHttps ||
            uri.Port != 443 || uri.UserInfo.Length != 0 || uri.Fragment.Length != 0) return false;
        string original = uri.OriginalString;
        if (original.IndexOfAny(new[] { '#', '\\', '\r', '\n', '\t', ' ' }) >= 0) return false;
        string path = original.Split('?')[0];
        return Regex.IsMatch(path,
            @"\Ahttps://(?:release-assets|objects|github-releases)\.githubusercontent\.com(?::443)?/github-production-release-asset(?:-2e65be)?/[1-9][0-9]*/[0-9a-f]{8}-(?:[0-9a-f]{4}-){3}[0-9a-f]{12}\z",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    private static async Task<T> Bounded<T>(Task<T> operation, Task deadline)
    {
        if (await Task.WhenAny(operation, deadline).ConfigureAwait(false) == operation)
            return await operation.ConfigureAwait(false);
        // Some Framework streams ignore cancellation. Observe late faults and close late responses.
        _ = operation.ContinueWith(t => {
            if (t.IsFaulted) { _ = t.Exception; return; }
            if (!t.IsCanceled && t.Result is IDisposable resource)
                try { resource.Dispose(); } catch { }
        }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        throw new TimeoutException("Время загрузки установщика истекло.");
    }

    private async Task<HttpResponseMessage> GetInstallerAsync(Uri address, Task deadline, CancellationToken token)
    {
        for (int hop = 0; ; hop++)
        {
            token.ThrowIfCancellationRequested();
            var response = await Bounded(downloadClient.GetAsync(address, HttpCompletionOption.ResponseHeadersRead, token),
                deadline).ConfigureAwait(false);
            bool keep = false;
            try
            {
                var final = response.RequestMessage?.RequestUri;
                if (final != null && (!final.Equals(address) || (hop > 0 && !IsAssetLocation(final))))
                    throw new InvalidDataException("Неожиданный адрес ответа установщика.");
                int code = (int)response.StatusCode;
                if (code == 200 && response.Content != null && response.Content.Headers.ContentRange == null)
                {
                    keep = true;
                    return response;
                }
                if (hop >= 3 || (code != 301 && code != 302 && code != 303 && code != 307 && code != 308) ||
                    !IsAssetLocation(response.Headers.Location))
                    throw new InvalidDataException("GitHub не вернул полный установщик по разрешённому адресу.");
                address = response.Headers.Location;
            }
            finally { if (!keep) response.Dispose(); }
        }
    }

    private static void ValidateRelease(AppReleaseInfo release)
    {
        if (release == null || !IsInstallerDownloadUrl(release.DownloadUrl, release.Tag, release.AssetName))
            throw new InvalidDataException("Ссылка установщика NOVA VPN не прошла проверку.");
        if (!TryReleaseVersion(release.Tag.TrimStart('v','V'), out var expected) ||
            expected != release.Version || !TryReleaseVersion(Path.GetFileNameWithoutExtension(release.AssetName).Substring("NOVA.VPN.Setup.".Length), out var asset)
            || asset != expected)
            throw new InvalidDataException("Версии тега и установщика не совпадают.");
        if (release.Size <= 0 || release.Size > MaximumInstallerSize)
            throw new InvalidDataException("Размер установщика NOVA VPN не прошёл проверку.");
        if (release.Sha256 == null || !Regex.IsMatch(release.Sha256, @"\A[0-9a-fA-F]{64}\z"))
            throw new InvalidDataException("GitHub не предоставил SHA-256 установщика. Автоматический запуск отменён.");
    }

    private static void VerifyBytes(FileStream file, AppReleaseInfo release)
    {
        if (file.Length != release.Size || file.ReadByte() != 'M' || file.ReadByte() != 'Z')
            throw new InvalidDataException("Размер или формат установщика изменился.");
        file.Position = 0;
        using var sha = SHA256.Create();
        string actual = BitConverter.ToString(sha.ComputeHash(file)).Replace("-", "");
        if (!String.Equals(actual, release.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("SHA-256 установщика не совпадает с опубликованным GitHub.");
    }

    // The caller holds this read-only handle through ShellExecute, including the elevation prompt.
    internal static FileStream OpenVerifiedInstaller(AppReleaseInfo release, string path)
    {
        ValidateRelease(release);
        string full = Path.GetFullPath(path);
        if (((File.GetAttributes(full) | File.GetAttributes(Path.GetDirectoryName(full))) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("Недопустимый путь установщика.");
        var file = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            VerifyBytes(file, release);
            var info = System.Diagnostics.FileVersionInfo.GetVersionInfo(full);
            var actual = new Version(info.FileMajorPart, info.FileMinorPart, info.FileBuildPart, info.FilePrivatePart);
            if (String.IsNullOrEmpty(info.FileVersion) || actual != release.Version)
                throw new InvalidDataException("Версия файла установщика не совпадает с релизом.");
            return file;
        }
        catch { file.Dispose(); throw; }
    }

    public async Task DownloadInstallerAsync(AppReleaseInfo release, string destinationPath)
    {
        ValidateRelease(release);
		if (String.IsNullOrWhiteSpace(destinationPath)) throw new ArgumentException("Не указан путь сохранения установщика.", nameof(destinationPath));

		string fullPath = Path.GetFullPath(destinationPath);
		string directory = Path.GetDirectoryName(fullPath);
		if (String.IsNullOrWhiteSpace(directory)) throw new InvalidDataException("Не удалось определить папку временного установщика.");
		Directory.CreateDirectory(directory);
		bool complete = false;
		bool fileCreated = false;
		try
		{
            using var timeout = new CancellationTokenSource(downloadDeadline);
            var token = timeout.Token;
            var deadline = Task.Delay(Timeout.Infinite, token);
            using (var response = await GetInstallerAsync(new Uri(release.DownloadUrl), deadline, token).ConfigureAwait(false))
            {
				long? contentLength = response.Content.Headers.ContentLength;
				if (contentLength.HasValue && contentLength.Value != release.Size)
					throw new InvalidDataException("Размер установщика NOVA VPN не совпадает с данными GitHub.");

				long written = 0;
				using (Stream input = await Bounded(response.Content.ReadAsStreamAsync(), deadline).ConfigureAwait(false))
				using (FileStream output = new FileStream(fullPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true))
				{
					fileCreated = true;
					byte[] buffer = new byte[65536];
					int read;
					while ((read = await Bounded(input.ReadAsync(buffer, 0, buffer.Length, token), deadline).ConfigureAwait(false)) > 0)
					{
						written += read;
						if (written > MaximumInstallerSize || written > release.Size)
							throw new InvalidDataException("Скачанный установщик NOVA VPN превышает допустимый размер.");
						token.ThrowIfCancellationRequested();
						await output.WriteAsync(buffer, 0, read, token).ConfigureAwait(false);
					}
					await output.FlushAsync(token).ConfigureAwait(false);
				}

				if (written != release.Size) throw new InvalidDataException("Установщик NOVA VPN скачан не полностью.");
			}

            token.ThrowIfCancellationRequested();
            using (var installer = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read))
                VerifyBytes(installer, release);
            token.ThrowIfCancellationRequested();
			complete = true;
		}
		finally
		{
			if (!complete && fileCreated)
			{
				try { if (File.Exists(fullPath)) File.Delete(fullPath); } catch { }
			}
		}
	}

	public static AppReleaseInfo ParseLatestRelease(string json)
	{
		if (String.IsNullOrWhiteSpace(json)) throw new InvalidOperationException("GitHub вернул пустые сведения о релизе.");
		Dictionary<string, object> release = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(json);
		string tag = StringValue(release, "tag_name");
        if (!TryReleaseVersion(tag.TrimStart('v','V'), out var version))
            throw new InvalidOperationException("Тег релиза NOVA VPN имеет некорректный формат версии.");
		string htmlUrl = StringValue(release, "html_url");
		if (htmlUrl != "https://github.com/" + Owner + "/" + Repository + "/releases/tag/" + tag) throw new InvalidOperationException("Ссылка релиза NOVA VPN не прошла проверку.");
		if (!release.TryGetValue("assets", out object rawAssets) || !(rawAssets is IEnumerable assets)) throw new InvalidOperationException("В релизе NOVA VPN нет установщика.");

		foreach (object rawAsset in assets)
		{
			if (!(rawAsset is Dictionary<string, object> asset)) continue;
			string name = StringValue(asset, "name");
			string versionedName = name.StartsWith("NOVA VPN Setup ", StringComparison.OrdinalIgnoreCase)
				? name.Substring("NOVA VPN Setup ".Length)
				: name.StartsWith("NOVA.VPN.Setup.", StringComparison.OrdinalIgnoreCase)
					? name.Substring("NOVA.VPN.Setup.".Length)
				: "";
			if (String.IsNullOrWhiteSpace(versionedName) || !versionedName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) continue;
			versionedName = versionedName.Substring(0, versionedName.Length - 4);
            if (!TryReleaseVersion(versionedName, out var assetVersion) || assetVersion != version) continue;

			string url = StringValue(asset, "browser_download_url");
			if (!IsInstallerDownloadUrl(url, tag, name)) throw new InvalidOperationException("Ссылка установщика NOVA VPN не прошла проверку.");
			long size;
			if (!Int64.TryParse(Convert.ToString(asset.ContainsKey("size") ? asset["size"] : null, CultureInfo.InvariantCulture), NumberStyles.Integer, CultureInfo.InvariantCulture, out size) || size <= 0 || size > MaximumInstallerSize)
				throw new InvalidOperationException("Размер установщика в GitHub некорректен.");
			string digest = StringValue(asset, "digest");
			if (!String.IsNullOrWhiteSpace(digest))
			{
				const string prefix = "sha256:";
				if (!digest.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || digest.Length != prefix.Length + 64)
					throw new InvalidOperationException("Хеш установщика в GitHub имеет неподдерживаемый формат.");
				digest = digest.Substring(prefix.Length);
				for (int i = 0; i < digest.Length; i++)
					if (!Uri.IsHexDigit(digest[i])) throw new InvalidOperationException("Хеш установщика в GitHub содержит недопустимые символы.");
			}
			return new AppReleaseInfo { Version = version, Tag = tag, AssetName = name, DownloadUrl = url, ReleaseUrl = htmlUrl, Size = size, Sha256 = digest };
		}
		throw new InvalidOperationException("В последнем релизе GitHub не найден установщик Windows для этой версии.");
	}

    private static bool TryReleaseVersion(string text, out Version version)
    {
        if (!Version.TryParse(text, out version) || version.Build < 0) return false;
        if (version.Revision < 0) version = new Version(version.Major, version.Minor, version.Build, 0);
        return true;
    }

    private static bool IsInstallerDownloadUrl(string value, string tag, string assetName)
    {
        if (tag == null || !Regex.IsMatch(tag, @"\A[vV]?[0-9]+(?:\.[0-9]+){2,3}\z") ||
            assetName == null || !Regex.IsMatch(assetName,
                @"\A(?:NOVA VPN Setup |NOVA\.VPN\.Setup\.)[0-9]+(?:\.[0-9]+){2,3}\.exe\z",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)) return false;
        return value == "https://github.com/" + Owner + "/" + Repository + "/releases/download/" +
            tag + "/" + Uri.EscapeDataString(assetName);
    }

	private static string StringValue(Dictionary<string, object> data, string key)
	{
		return data != null && data.TryGetValue(key, out object value) ? value as string ?? Convert.ToString(value) : "";
	}

	public void Dispose() { client.Dispose(); downloadClient.Dispose(); }
}
