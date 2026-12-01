using System;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.Win32.SafeHandles;

internal static class OriginalDownload
{
    private static readonly Regex PlaylistType = new Regex(
        @"\A(?:(?:audio|application)/(?:vnd\.apple\.mpegurl|x-mpegurl|mpegurl)|application/dash\+xml)\z",
        RegexOptions.IgnoreCase);
    private static readonly Regex ReservedName = new Regex(
        @"\A(?:CON|PRN|AUX|NUL|CONIN\$|CONOUT\$|(?:COM|LPT)[0-9¹²³])(?:\.|\z)", RegexOptions.IgnoreCase);

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle OpenFile(string path, uint access, uint share, IntPtr security,
        uint creation, uint attributes, IntPtr template);

    public static string Save(string url, string cookies, string referrer, string folder, string title,
        CancellationToken cancel, Action<string> progress)
    {
        var uri = new Uri(url);
        const int maxRedirects = 5;
        for (int redirects = 0; redirects <= maxRedirects; redirects++)
        {
            cancel.ThrowIfCancellationRequested();
            var request = (HttpWebRequest)WebRequest.Create(uri);
            request.AllowAutoRedirect = false;
            request.Timeout = 30000;
            request.ReadWriteTimeout = 30000;
            request.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;
            if (redirects == 0)
            {
                request.Referer = referrer;
                var cookie = CookieHeader(cookies, uri);
                if (cookie.Length != 0)
                    request.Headers[HttpRequestHeader.Cookie] = cookie;
            }
            using (cancel.Register(request.Abort))
            using (var response = Receive(request))
            {
                int status = (int)response.StatusCode;
                if (status == 301 || status == 302 || status == 303 || status == 307 || status == 308)
                {
                    Uri next;
                    if (!Uri.TryCreate(uri, response.Headers[HttpResponseHeader.Location], out next) ||
                        (next.Scheme != "https" && next.Scheme != "http") || next.UserInfo.Length != 0 ||
                        (uri.Scheme == "https" && next.Scheme != "https"))
                        throw new InvalidOperationException("The server redirected to an invalid download address.");
                    uri = next;
                    continue;
                }
                if (response.StatusCode != HttpStatusCode.OK || response.Headers[HttpResponseHeader.ContentRange] != null)
                    throw new InvalidOperationException("The server did not return a complete file.");
                var type = response.ContentType.Split(';')[0].Trim();
                var extension = Path.GetExtension(uri.AbsolutePath);
                if (PlaylistType.IsMatch(type) || extension.Equals(".m3u8", StringComparison.OrdinalIgnoreCase) ||
                    extension.Equals(".mpd", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Choose a video preset to download this stream.");
                ContentDispositionHeaderValue disposition;
                ContentDispositionHeaderValue.TryParse(response.Headers["Content-Disposition"], out disposition);
                if ((type.Equals("text/html", StringComparison.OrdinalIgnoreCase) ||
                     type.Equals("application/xhtml+xml", StringComparison.OrdinalIgnoreCase)) &&
                    !String.Equals(disposition == null ? null : disposition.DispositionType, "attachment", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("The server returned a webpage instead of the detected file.");
                var name = (disposition == null ? null : disposition.FileNameStar ?? disposition.FileName) ??
                    Uri.UnescapeDataString(uri.Segments.LastOrDefault() ?? "");
                return Write(response, folder, SafeName(name, title), cancel, progress);
            }
        }
        throw new InvalidOperationException("The download address redirected too many times.");
    }

    private static HttpWebResponse Receive(HttpWebRequest request)
    {
        try { return (HttpWebResponse)request.GetResponse(); }
        catch (WebException error)
        {
            using (var response = error.Response as HttpWebResponse)
            {
                if (response == null) throw;
                throw new IOException("HTTP " + (int)response.StatusCode + " while downloading the detected file.");
            }
        }
    }

    private static string Write(HttpWebResponse response, string folder, string name,
        CancellationToken cancel, Action<string> progress)
    {
        var temporary = Path.Combine(folder, ".downstream-" + Guid.NewGuid().ToString("N") + ".part");
        try
        {
            long size = 0;
            using (var input = response.GetResponseStream())
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                var buffer = new byte[65536];
                int count;
                while ((count = input.Read(buffer, 0, buffer.Length)) != 0)
                {
                    cancel.ThrowIfCancellationRequested();
                    output.Write(buffer, 0, count);
                    size += count;
                    if (response.ContentLength > 0)
                        progress((100.0 * size / response.ContentLength).ToString("0.0", CultureInfo.InvariantCulture) + "%");
                }
            }
            if (response.ContentLength >= 0 && size != response.ContentLength)
                throw new IOException("The connection ended before the entire file was downloaded.");
            MarkInternetOrigin(temporary);
            var stem = Path.GetFileNameWithoutExtension(name);
            var extension = Path.GetExtension(name);
            for (int suffix = 0; ; suffix++)
            {
                cancel.ThrowIfCancellationRequested();
                var path = Path.Combine(folder, suffix == 0 ? name : stem + " (" + suffix + ")" + extension);
                try
                {
                    File.Move(temporary, path);
                    return path;
                }
                catch (IOException)
                {
                    if (!File.Exists(path) && !Directory.Exists(path))
                        throw;
                }
            }
        }
        finally { File.Delete(temporary); }
    }

    private static void MarkInternetOrigin(string path)
    {
        // The framework's path validation rejects alternate stream names.
        using (var handle = OpenFile(path + ":Zone.Identifier", 0x40000000, 0, IntPtr.Zero, 2, 0, IntPtr.Zero))
        {
            if (handle.IsInvalid)
            {
                int error = Marshal.GetLastWin32Error();
                if (error == 1 || error == 50 || error == 123) return;
                throw new Win32Exception(error);
            }
            var marker = Encoding.ASCII.GetBytes("[ZoneTransfer]\r\nZoneId=3\r\n");
            using (var stream = new FileStream(handle, FileAccess.Write))
                stream.Write(marker, 0, marker.Length);
        }
    }

    private static string SafeName(string name, string title)
    {
        name = SanitizeName(name.Trim('"').Split('/', '\\').Last());
        if (name.Length == 0)
            name = SanitizeName(title);
        return name.Length == 0 ? "download" : name;
    }

    private static string SanitizeName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        name = new string(name.Where(c => !invalid.Contains(c) && !char.IsControl(c)).ToArray()).Trim(' ', '.');
        if (ReservedName.IsMatch(name))
            name = "_" + name;
        if (name.Length > 150)
        {
            var extension = Path.GetExtension(name);
            name = extension.Length <= 24 ? name.Substring(0, 150 - extension.Length) + extension : name.Substring(0, 150);
        }
        return name.TrimEnd(' ', '.');
    }

    private static string CookieHeader(string jar, Uri uri)
    {
        if (jar == null || uri.Scheme != "https")
            return "";
        var path = uri.AbsolutePath;
        var now = (long)(DateTime.UtcNow - new DateTime(1970, 1, 1)).TotalSeconds;
        return String.Join("; ", jar.Split('\n').Skip(1)
            .Select(line => line.TrimEnd('\r').Split('\t'))
            .Where(fields => fields.Length == 7 &&
                (path == fields[2] || path.StartsWith(fields[2].EndsWith("/", StringComparison.Ordinal) ?
                    fields[2] : fields[2] + "/", StringComparison.Ordinal)) &&
                (fields[4] == "0" || Int64.Parse(fields[4], CultureInfo.InvariantCulture) > now))
            .OrderByDescending(fields => fields[2].Length)
            .Select(fields => fields[5] + "=" + fields[6]));
    }
}
