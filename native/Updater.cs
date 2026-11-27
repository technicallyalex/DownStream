using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;
using Microsoft.Win32;

internal static class Updater
{
    private const int PackageLimit = 32 * 1024 * 1024;
    private const string HostFile = "StreamDock.Host.exe";
    private static readonly string Base = AppDomain.CurrentDomain.BaseDirectory;
    private static readonly string SettingsPath = Path.Combine(Base, "settings.json");
    private static readonly Regex DigestPattern = new Regex(@"\A[a-fA-F0-9]{64}\z");
    private static readonly Regex AssetName = new Regex(@"\A[a-zA-Z0-9_.-]+\.(?:json|html|js|css|png|svg|webp)\z");
    private static readonly Dictionary<string, string> Registrations = new Dictionary<string, string> {
        { "Chrome", @"Software\Google\Chrome\NativeMessagingHosts\com.streamdock.downloader" },
        { "Edge", @"Software\Microsoft\Edge\NativeMessagingHosts\com.streamdock.downloader" },
        { "Firefox", @"Software\Mozilla\NativeMessagingHosts\com.streamdock.downloader" }
    };

    private sealed class Release
    {
        public Version Version;
        public Uri Package;
        public string Digest;
    }

    private sealed class Asset
    {
        public string Path;
        public byte[] Next, Previous;
        public bool Applied;
    }

    private sealed class Registration
    {
        public string Key, Previous, Next;
        public bool Applied;
    }

    public static string GetFeed()
    {
        return Value(ReadJson(SettingsPath), "updateFeed");
    }

    public static string InstalledChromiumVersion(Dictionary<string, object> settings)
    {
        var folder = Value(settings, "chromiumFolder");
        if (!Path.IsPathRooted(folder))
            return "";
        try
        {
            var version = Value(ReadJson(Path.Combine(folder, "manifest.json")), "version");
            Version parsed;
            return Version.TryParse(version, out parsed) ? version : "";
        }
        catch (IOException) { return ""; }
        catch (UnauthorizedAccessException) { return ""; }
        catch (ArgumentException) { return ""; }
        catch (InvalidOperationException) { return ""; }
    }

    public static string SaveFeed(string source)
    {
        var uri = source.Trim().Length == 0 ? null : FeedUri(source);
        var saved = uri == null ? "" : uri.IsFile ? uri.LocalPath : uri.AbsoluteUri;
        using (InstallLock())
        {
            var settings = ReadJson(SettingsPath);
            settings["updateFeed"] = saved;
            WriteAtomic(SettingsPath, Encoding.UTF8.GetBytes(Json().Serialize(settings)));
        }
        return saved;
    }

    public static object Check(string installed)
    {
        Version current = ReleaseVersion(installed);
        string source = GetFeed();
        if (source.Length == 0)
            return new { configured = false, available = false };
        var release = ReadRelease(source);
        return new { configured = true, available = release.Version > current,
            version = release.Version.ToString(), sha256 = release.Digest };
    }

    public static object Install(string installed, string expectedVersion, string expectedDigest, string browser)
    {
        var current = ReleaseVersion(installed);
        using (InstallLock())
        {
            var registrations = ActiveRegistrations();
            if (registrations.Count == 0)
                throw new InvalidOperationException("This companion was replaced. Reload DownStream before updating again.");
            var settings = ReadJson(SettingsPath);
            var release = ReadRelease(Value(settings, "updateFeed"));
            if (release.Version <= current || release.Version != ReleaseVersion(expectedVersion) ||
                    !release.Digest.Equals(expectedDigest, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The available release changed. Check for updates again.");

            var bytes = ReadResource(release.Package, PackageLimit);
            if (!Hash(bytes).Equals(release.Digest, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The update package failed its SHA-256 check.");

            var assets = new List<Asset>();
            var family = browser == "firefox" ? "firefox" : "chromium";
            using (var zip = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read))
            {
                PrepareFamily(zip, family, Value(settings, family + "Folder"), release.Version, assets);
                string other = family == "firefox" ? "chromium" : "firefox";
                string otherFolder = Value(settings, other + "Folder");
                if (Directory.Exists(otherFolder))
                    PrepareFamily(zip, other, otherFolder, release.Version, assets);

                var binaries = zip.Entries.Where(entry => Normalized(entry) == "companion/" + HostFile).ToList();
                if (binaries.Count != 1)
                    throw new InvalidOperationException("The update is missing its Windows companion.");
                byte[] binary = OpenEntry(binaries[0], PackageLimit);
                if (binary.Length < 2 || binary[0] != 'M' || binary[1] != 'Z')
                    throw new InvalidOperationException("The update contains an invalid Windows companion.");
                string installedHost = Path.Combine(Base, HostFile);
                if (!Hash(File.ReadAllBytes(installedHost)).Equals(Hash(binary), StringComparison.OrdinalIgnoreCase))
                {
                    string replacement = Path.Combine(Directory.GetParent(Base.TrimEnd('\\')).FullName, Hash(binary).Substring(0, 16));
                    Directory.CreateDirectory(replacement);
                    string executable = Path.Combine(replacement, HostFile);
                    if (!File.Exists(executable))
                        WriteAtomic(executable, binary);
                    else if (!Hash(File.ReadAllBytes(executable)).Equals(Hash(binary), StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException("A companion file in the update destination does not match the release.");
                    WriteAtomic(Path.Combine(replacement, "settings.json"), File.ReadAllBytes(SettingsPath));
                    foreach (var item in registrations)
                    {
                        var manifest = ReadJson(item.Previous);
                        manifest["path"] = executable;
                        item.Next = Path.Combine(replacement, Path.GetFileName(item.Previous));
                        WriteAtomic(item.Next, Encoding.UTF8.GetBytes(Json().Serialize(manifest)));
                    }
                }
            }

            try
            {
                foreach (var asset in assets)
                {
                    WriteAtomic(asset.Path, asset.Next);
                    asset.Applied = true;
                }
                foreach (var registration in registrations.Where(item => item.Next != null))
                {
                    using (var key = Registry.CurrentUser.OpenSubKey(registration.Key, true))
                    {
                        if (key == null || !registration.Previous.Equals(key.GetValue("") as string, StringComparison.OrdinalIgnoreCase))
                            throw new InvalidOperationException("A companion registration changed during the update.");
                        key.SetValue("", registration.Next, RegistryValueKind.String);
                        registration.Applied = true;
                    }
                }
            }
            catch
            {
                // Restore only files and registrations this operation changed.
                foreach (var registration in registrations.Where(item => item.Applied).Reverse())
                    using (var key = Registry.CurrentUser.OpenSubKey(registration.Key, true))
                        if (key != null) key.SetValue("", registration.Previous, RegistryValueKind.String);
                foreach (var asset in assets.Where(item => item.Applied).Reverse())
                {
                    if (asset.Previous == null) File.Delete(asset.Path);
                    else WriteAtomic(asset.Path, asset.Previous);
                }
                throw;
            }
            return new { version = release.Version.ToString() };
        }
    }

    private static void PrepareFamily(ZipArchive zip, string family, string folder, Version version, List<Asset> assets)
    {
        if (!Path.IsPathRooted(folder) || !Directory.Exists(folder))
            throw new InvalidOperationException("Run Install.ps1 with the folder DownStream was loaded from.");
        folder = Path.GetFullPath(folder);
        if ((File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidOperationException("DownStream must be installed in a regular folder to update in place.");

        string manifestPath = Path.Combine(folder, "manifest.json");
        var current = ReadJson(manifestPath);
        if (Value(current, "name") != "DownStream")
            throw new InvalidOperationException("The configured extension folder does not contain DownStream.");
        if (ReleaseVersion(Value(current, "version")) > version)
            return;

        string prefix = family + "/";
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var package = new List<Asset>();
        int total = 0;
        foreach (var entry in zip.Entries.Where(item => Normalized(item).StartsWith(prefix, StringComparison.Ordinal)))
        {
            string name = Normalized(entry).Substring(prefix.Length);
            if (name.Length == 0) continue;
            if (name.Length > 120 || !AssetName.IsMatch(name) || !names.Add(name))
                throw new InvalidOperationException("The update contains an unexpected extension file path.");
            var destination = Path.Combine(folder, name);
            if (File.Exists(destination) && (File.GetAttributes(destination) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException("Cannot replace a linked extension file.");
            var next = OpenEntry(entry, 4 * 1024 * 1024);
            total += next.Length;
            if (total > PackageLimit)
                throw new InvalidOperationException("The unpacked extension exceeds the update size limit.");
            package.Add(new Asset {
                Path = destination, Next = next, Previous = File.Exists(destination) ? File.ReadAllBytes(destination) : null
            });
        }
        var manifest = package.FirstOrDefault(asset => asset.Path.Equals(manifestPath, StringComparison.OrdinalIgnoreCase));
        if (manifest == null || !names.Contains("background.js") || !names.Contains("popup.html"))
            throw new InvalidOperationException("The update is missing required extension files.");
        var nextManifest = Json().Deserialize<Dictionary<string, object>>(Encoding.UTF8.GetString(manifest.Next));
        if (Value(nextManifest, "name") != "DownStream" ||
                ReleaseVersion(Value(nextManifest, "version")) != version ||
                Identity(current, family) != Identity(nextManifest, family) || Identity(current, family).Length == 0)
            throw new InvalidOperationException("The update does not match the installed DownStream extension.");
        assets.AddRange(package.OrderBy(asset => asset == manifest));
    }

    private static string Identity(Dictionary<string, object> manifest, string family)
    {
        if (family != "firefox") return Value(manifest, "key");
        object browser, gecko;
        var fields = manifest.TryGetValue("browser_specific_settings", out browser) ? browser as Dictionary<string, object> : null;
        var settings = fields != null && fields.TryGetValue("gecko", out gecko) ? gecko as Dictionary<string, object> : null;
        return settings == null ? "" : Value(settings, "id");
    }

    private static List<Registration> ActiveRegistrations()
    {
        var matches = new List<Registration>();
        foreach (var item in Registrations)
        {
            var manifest = Path.Combine(Base, item.Key + ".json");
            using (var key = Registry.CurrentUser.OpenSubKey(item.Value))
                if (key != null && manifest.Equals(key.GetValue("") as string, StringComparison.OrdinalIgnoreCase))
                    matches.Add(new Registration { Key = item.Value, Previous = manifest });
        }
        return matches;
    }

    private static Release ReadRelease(string value)
    {
        if (value.Length == 0)
            throw new InvalidOperationException("Set an update source first.");
        Uri source = FeedUri(value);
        var data = Json().Deserialize<Dictionary<string, object>>(Encoding.UTF8.GetString(ReadResource(source, 262144)));
        if (Value(data, "product") != "DownStream" || !DigestPattern.IsMatch(Value(data, "sha256")))
            throw new InvalidOperationException("The update source does not contain a valid DownStream release.");
        var reference = Value(data, "package");
        Uri package;
        if (reference.Length == 0 || !Uri.TryCreate(source, reference, out package) ||
                (!source.IsFile && !IsHttps(package)) ||
                (source.IsFile && (!package.IsFile || package.IsUnc ||
                    !String.Equals(Path.GetDirectoryName(package.LocalPath), Path.GetDirectoryName(source.LocalPath), StringComparison.OrdinalIgnoreCase))))
            throw new InvalidOperationException("The release package must be available over HTTPS or beside its local update manifest.");
        return new Release { Version = ReleaseVersion(Value(data, "version")), Package = package, Digest = Value(data, "sha256") };
    }

    private static Uri FeedUri(string value)
    {
        var source = value.Trim();
        Uri uri;
        if (Uri.TryCreate(source, UriKind.Absolute, out uri) &&
                (IsHttps(uri) || (uri.IsFile && !uri.IsUnc && Path.IsPathRooted(uri.LocalPath))))
            return uri;
        throw new InvalidOperationException("Enter an HTTPS update manifest URL or an absolute local manifest path.");
    }

    private static bool IsHttps(Uri uri)
    {
        return uri.Scheme == Uri.UriSchemeHttps && uri.UserInfo.Length == 0 && uri.Host.Length > 0;
    }

    private static byte[] ReadResource(Uri uri, int limit)
    {
        if (uri.IsFile)
        {
            using (var stream = File.OpenRead(uri.LocalPath))
                return ReadBounded(stream, limit);
        }

        for (int redirects = 0; redirects < 4; redirects++)
        {
            var request = (HttpWebRequest)WebRequest.Create(uri);
            request.Timeout = 12000;
            request.ReadWriteTimeout = 12000;
            request.AllowAutoRedirect = false;
            request.UserAgent = "DownStream Updater";
            using (var response = (HttpWebResponse)request.GetResponse())
            {
                int status = (int)response.StatusCode;
                if (status >= 300 && status < 400)
                {
                    Uri next;
                    if (!Uri.TryCreate(uri, response.Headers["Location"], out next) || !IsHttps(next))
                        throw new InvalidOperationException("The update source redirected to an invalid URL.");
                    uri = next;
                    continue;
                }
                using (var stream = response.GetResponseStream())
                    return ReadBounded(stream, limit);
            }
        }
        throw new InvalidOperationException("The update source redirected too many times.");
    }

    private static byte[] OpenEntry(ZipArchiveEntry entry, int limit)
    {
        if (entry.Length > limit)
            throw new InvalidOperationException("An update file exceeds the size limit.");
        using (var stream = entry.Open())
            return ReadBounded(stream, limit);
    }

    private static byte[] ReadBounded(Stream stream, int limit)
    {
        using (var bytes = new MemoryStream())
        {
            var buffer = new byte[16384];
            int size;
            while ((size = stream.Read(buffer, 0, buffer.Length)) > 0)
            {
                if (bytes.Length + size > limit)
                    throw new InvalidOperationException("An update file exceeds the size limit.");
                bytes.Write(buffer, 0, size);
            }
            return bytes.ToArray();
        }
    }

    private static FileStream InstallLock()
    {
        string root = Directory.GetParent(Base.TrimEnd('\\')).FullName;
        try { return new FileStream(Path.Combine(root, ".update-lock"), FileMode.OpenOrCreate, FileAccess.Write, FileShare.None); }
        catch (IOException) { throw new InvalidOperationException("Another DownStream update is in progress."); }
    }

    private static void WriteAtomic(string path, byte[] contents)
    {
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temporary, contents);
            if (File.Exists(path)) File.Replace(temporary, path, null);
            else File.Move(temporary, path);
        }
        finally { File.Delete(temporary); }
    }

    private static string Normalized(ZipArchiveEntry entry) { return entry.FullName.Replace('\\', '/'); }
    private static Version ReleaseVersion(string text)
    {
        Version version;
        if (!Version.TryParse(text, out version) || version.Build < 0)
            throw new InvalidOperationException("The DownStream update version is invalid.");
        return version;
    }
    private static string Hash(byte[] contents)
    {
        using (var sha = SHA256.Create()) return BitConverter.ToString(sha.ComputeHash(contents)).Replace("-", "");
    }
    private static JavaScriptSerializer Json() { return new JavaScriptSerializer { MaxJsonLength = 262144 }; }
    private static Dictionary<string, object> ReadJson(string path)
    {
        return Json().Deserialize<Dictionary<string, object>>(File.ReadAllText(path));
    }
    private static string Value(Dictionary<string, object> fields, string key)
    {
        object value;
        return fields != null && fields.TryGetValue(key, out value) ? value as string ?? "" : "";
    }
}
