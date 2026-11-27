using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

internal sealed class SiteCookies : IDisposable
{
    public readonly string Path;

    private SiteCookies(string path) { Path = path; }

    public static string Serialize(object payload, string sourceUrl)
    {
        if (payload == null)
            return null;
        var entries = payload as IEnumerable;
        if (entries == null || payload is string)
            throw new InvalidOperationException("The browser cookie data was invalid.");

        var source = new Uri(sourceUrl);
        var jar = new StringBuilder("# Netscape HTTP Cookie File\r\n");
        int count = 0;
        foreach (var entry in entries.OfType<Dictionary<string, object>>())
        {
            var domain = Field(entry, "domain").TrimStart('.').ToLowerInvariant();
            var path = Field(entry, "path");
            var name = Field(entry, "name");
            var value = Field(entry, "value");
            bool hostOnly = Flag(entry, "hostOnly");
            bool secure = Flag(entry, "secure");
            long expires;
            var hostname = Uri.CheckHostName(domain);
            bool matchesHost = source.IdnHost.Equals(domain, StringComparison.OrdinalIgnoreCase);
            bool matchesDomain = !hostOnly && hostname == UriHostNameType.Dns &&
                source.IdnHost.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase);
            if ((hostname != UriHostNameType.Dns && hostname != UriHostNameType.IPv4) ||
                    (!matchesHost && !matchesDomain) || !path.StartsWith("/", StringComparison.Ordinal) ||
                    path.Any(char.IsControl) || value.Any(char.IsControl) || value.IndexOf(';') >= 0 ||
                    name.Length == 0 || name.Any(c => char.IsControl(c) || char.IsWhiteSpace(c) || c == '=' || c == ';') ||
                    !long.TryParse(Field(entry, "expires"), NumberStyles.None, CultureInfo.InvariantCulture, out expires))
                continue;

            jar.Append(Flag(entry, "httpOnly") ? "#HttpOnly_" : "")
                .Append(hostOnly ? "" : ".").Append(domain).Append('\t')
                .Append(hostOnly ? "FALSE" : "TRUE").Append('\t').Append(path).Append('\t')
                .Append(secure ? "TRUE" : "FALSE").Append('\t')
                .Append(expires.ToString(CultureInfo.InvariantCulture)).Append('\t')
                .Append(name).Append('\t').Append(value).Append("\r\n");
            count++;
        }
        if (count == 0)
            throw new InvalidOperationException("No usable browser cookies were available for this source.");
        return jar.ToString();
    }

    public static SiteCookies Create(string content)
    {
        if (content == null)
            return new SiteCookies(null);
        var folder = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "cookie-sessions");
        Directory.CreateDirectory(folder);
        var path = System.IO.Path.Combine(folder, Guid.NewGuid().ToString("N") + ".txt");
        var jar = new SiteCookies(path);
        try
        {
            using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(file, new UTF8Encoding(false)))
                writer.Write(content);
            return jar;
        }
        catch
        {
            jar.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        if (Path != null)
            File.Delete(Path);
    }

    private static string Field(Dictionary<string, object> entry, string key)
    {
        object value;
        return entry.TryGetValue(key, out value) ? Convert.ToString(value, CultureInfo.InvariantCulture) : "";
    }

    private static bool Flag(Dictionary<string, object> entry, string key)
    {
        object value;
        return entry.TryGetValue(key, out value) && value is bool && (bool)value;
    }
}
