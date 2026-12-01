using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

internal static class Host
{
    private sealed class Job
    {
        public string Id = Guid.NewGuid().ToString("N");
        public string Url, Title, Choice, State = "queued", Percent, Speed, Eta, Path, Error;
        public MediaSource[] Sources;
        public bool UseConfig, Refresh, Generic;
        public string Failure;
        public DateTime LastProgress;
        public readonly CancellationTokenSource Cancel = new CancellationTokenSource();

        public object View()
        {
            return new { id = Id, title = Title, state = State, percent = Percent,
                speed = Speed, eta = Eta, path = Path, error = Error, failure = Failure,
                source = new Uri(Url).DnsSafeHost, playable = State == "completed" && IsPlayable(Path),
                exactFormat = IsExactFormat(Choice) };
        }
    }

    private sealed class MediaSource
    {
        public string Url, Cookies, Referrer;
    }

    private sealed class MediaAttempt
    {
        public string Url, Error;
        public int Exit;
        public bool MissingHttp, Generic;
    }

    private static readonly object Gate = new object();
    private static readonly object OutputGate = new object();
    private static readonly List<Job> Jobs = new List<Job>();
    private static readonly CancellationTokenSource Shutdown = new CancellationTokenSource();
    private static readonly Stream Input = Console.OpenStandardInput();
    private static readonly Stream Output = Console.OpenStandardOutput();
    private static readonly Regex FormatId = new Regex(@"\A[a-zA-Z0-9_.-]{1,80}\z");
    private static readonly Regex MissingHttp = new Regex(@"\bHTTP(?:\s+(?:Error|status))?[\s:]+(?:404|410)\b", RegexOptions.IgnoreCase);
    private static readonly Regex MissingFragment = new Regex(@"\bfragment\s+\d+\s+(?:not found|unavailable)\b", RegexOptions.IgnoreCase);
    private static readonly Regex UndetectedMedia = new Regex(@"\b(?:unsupported URL|no video (?:could be |was )?found|no video formats found)\b", RegexOptions.IgnoreCase);
    private static readonly Regex HttpText = new Regex(@"https?://[^\s<>]+", RegexOptions.IgnoreCase);
    private static readonly HashSet<string> PlayableExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
        ".mp4", ".m4v", ".webm", ".mkv", ".mov", ".avi", ".flv", ".wmv", ".ts", ".m2ts", ".mpg", ".mpeg",
        ".3gp", ".ogv", ".mp3", ".m4a", ".wav", ".opus", ".flac", ".ogg", ".oga", ".aac", ".aiff"
    };
    private static string downloader, config, folder, ffmpeg, deno, cache, installerPath;
    private static Dictionary<string, object> settings;
    private static bool downloading;
    private static bool updating;
    private static int probes;

    private static int Main()
    {
        try
        {
            settings = Decode(File.ReadAllText(System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "settings.json")));
            downloader = Read(settings, "ytDlp");
            config = Read(settings, "config");
            folder = Read(settings, "outputFolder");
            ffmpeg = Read(settings, "ffmpeg");
            deno = Read(settings, "deno");
            cache = Read(settings, "cache");
            installerPath = FindInstaller(settings);
            if (!File.Exists(downloader) || !System.IO.Path.IsPathRooted(folder))
                throw new InvalidOperationException("The companion needs a valid yt-dlp executable and download folder. Run the installer again.");

            var header = new byte[4];
            while (ReadExactly(Input, header))
            {
                var size = BitConverter.ToInt32(header, 0);
                if (size < 1 || size > 131072)
                    return 1;
                var body = new byte[size];
                if (!ReadExactly(Input, body))
                    return 1;
                Dispatch(Decode(Encoding.UTF8.GetString(body)));
            }
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(Sanitize(ex.Message));
            return 1;
        }
        finally
        {
            Shutdown.Cancel();
            lock (Gate)
                while (downloading || probes > 0 || updating)
                    if (!Monitor.Wait(Gate, updating ? 115000 : 4000))
                        break;
        }
    }

    private static string FindInstaller(Dictionary<string, object> settings)
    {
        var configured = Read(settings, "installerPath");
        if (Path.IsPathRooted(configured) && File.Exists(configured))
            return configured;

        foreach (var key in new[] { "chromiumFolder", "firefoxFolder" })
        {
            var extensionFolder = Read(settings, key);
            if (!Path.IsPathRooted(extensionFolder) || !Directory.Exists(extensionFolder))
                continue;
            var parent = Directory.GetParent(extensionFolder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            if (parent == null)
                continue;
            foreach (var package in new[] { Path.Combine(parent.FullName, "package"), parent.FullName })
            {
                var installer = Path.Combine(package, "Install.ps1");
                if (File.Exists(installer) && File.Exists(Path.Combine(package, "companion", "StreamDock.Host.exe")))
                    return installer;
            }
        }
        return "";
    }

    private static void Dispatch(Dictionary<string, object> request)
    {
        var id = Read(request, "id");
        try
        {
            lock (Gate)
            {
                switch (Read(request, "action"))
                {
                    case "status":
                        Reply(id, new { folder, installerPath, hasConfig = File.Exists(config), ffmpeg = File.Exists(ffmpeg), browserCookies = true, downloadActions = true,
                            codecPresets = true, originalDownloads = true, updateSupported = true, updateFeed = Updater.GetFeed(),
                            chromiumVersion = Updater.InstalledChromiumVersion(settings),
                            jobs = Jobs.Select(item => item.View()).ToArray() });
                        break;
                    case "update-feed":
                        Reply(id, Updater.SaveFeed(Read(request, "source")));
                        break;
                    case "update-check":
                        var installed = Read(request, "currentVersion");
                        Task.Run(() => {
                            try { Reply(id, Updater.Check(installed)); }
                            catch (Exception ex) { Fail(id, ex.Message); }
                        });
                        break;
                    case "update-install":
                        if (updating || downloading || probes > 0)
                            throw new InvalidOperationException("Wait for current downloads and format checks before installing the update.");
                        updating = true;
                        Task.Run(() => InstallUpdate(id, request));
                        break;
                    case "probe":
                        if (updating)
                            throw new InvalidOperationException("DownStream is installing an update.");
                        if (probes >= 2)
                            throw new InvalidOperationException("Two format checks are already running. Try again shortly.");
                        var probeSources = ReadSources(request, true);
                        probes++;
                        Task.Run(() => Probe(id, probeSources));
                        break;
                    case "download":
                        if (updating)
                            throw new InvalidOperationException("DownStream is installing an update.");
                        var job = new Job {
                            Url = VideoUrl(request),
                            Title = ShortText(Read(request, "title"), 180),
                            Choice = Read(request, "choice"),
                            UseConfig = Read(request, "choice") == "local",
                            Refresh = request.ContainsKey("refresh") && Object.Equals(request["refresh"], true),
                            Generic = request.ContainsKey("generic") && Object.Equals(request["generic"], true)
                        };
                        if (job.Choice != "original")
                            FormatSelector(job.Choice);
                        if (job.Choice == "edit-prores" && !File.Exists(ffmpeg))
                            throw new InvalidOperationException("The ProRes editing preset requires FFmpeg. Run the DownStream installer to set it up.");
                        if (job.UseConfig && !File.Exists(config))
                            throw new InvalidOperationException("The local yt-dlp config could not be found.");
                        if (job.UseConfig && request.ContainsKey("cookies"))
                            throw new InvalidOperationException("Choose a regular format to use the browser session.");
                        if (Jobs.Count(item => item.State == "queued" || item.State == "running") >= 10)
                            throw new InvalidOperationException("The download queue is full.");
                        if (Jobs.Any(item => item.Url == job.Url && item.Choice == job.Choice &&
                                (item.State == "queued" || item.State == "running")))
                            throw new InvalidOperationException("That download is already queued.");
                        job.Sources = ReadSources(request, job.Choice != "original" && !IsExactFormat(job.Choice) && !job.UseConfig);
                        Jobs.Insert(0, job);
                        for (int index = Jobs.Count - 1; index >= 20; index--)
                            if (Jobs[index].State != "running" && Jobs[index].State != "queued")
                                Jobs.RemoveAt(index);
                        Reply(id, job.View());
                        Publish();
                        StartNext();
                        break;
                    case "cancel":
                        var itemToCancel = Jobs.FirstOrDefault(item => item.Id == Read(request, "jobId"));
                        if (itemToCancel == null)
                            throw new InvalidOperationException("This job is no longer available.");
                        if (itemToCancel.State == "queued")
                        {
                            itemToCancel.State = "canceled";
                            itemToCancel.Sources = null;
                        }
                        if (itemToCancel.State == "running")
                            itemToCancel.Cancel.Cancel();
                        Reply(id, itemToCancel.View());
                        Publish();
                        break;
                    case "open-folder":
                        RevealInExplorer(id, folder, false);
                        break;
                    case "show-installer":
                        if (!File.Exists(installerPath))
                            throw new InvalidOperationException("The installer could not be found. Look for Install.ps1 in the DownStream Windows ZIP.");
                        RevealInExplorer(id, installerPath, true);
                        break;
                    case "play-download":
                    case "show-download":
                        OpenDownload(id, Read(request, "jobId"), Read(request, "action") == "play-download");
                        break;
                    default:
                        throw new InvalidOperationException("Unknown companion request.");
                }
            }
        }
        catch (Exception ex) { Fail(id, ex.Message); }
    }

    private static bool IsPlayable(string path)
    {
        return !String.IsNullOrEmpty(path) && PlayableExtensions.Contains(System.IO.Path.GetExtension(path));
    }

    private static void OpenDownload(string id, string jobId, bool play)
    {
        var job = Jobs.FirstOrDefault(item => item.Id == jobId && item.State == "completed");
        if (job == null || !File.Exists(job.Path))
            throw new InvalidOperationException("The finished download is no longer available.");
        string path = System.IO.Path.GetFullPath(job.Path);
        if (play)
        {
            if (!IsPlayable(path))
                throw new InvalidOperationException("Use Show in folder to open this file.");
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
            Reply(id, true);
        }
        else
            RevealInExplorer(id, path, true);
    }

    private static void RevealInExplorer(string id, string path, bool selectFile)
    {
        var thread = new Thread(() => {
            try
            {
                ExplorerWindow.Open(path, selectFile);
                Reply(id, true);
            }
            catch (Exception error) { Fail(id, error.Message); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
    }

    private static void InstallUpdate(string id, Dictionary<string, object> request)
    {
        try
        {
            Reply(id, Updater.Install(Read(request, "currentVersion"), Read(request, "version"),
                Read(request, "sha256"), Read(request, "browser")));
        }
        catch (Exception ex) { Fail(id, ex.Message); }
        finally
        {
            lock (Gate)
            {
                updating = false;
                Monitor.PulseAll(Gate);
            }
        }
    }

    private static void StartNext()
    {
        if (downloading || Shutdown.IsCancellationRequested)
            return;
        var job = Jobs.LastOrDefault(item => item.State == "queued");
        if (job == null)
            return;
        downloading = true;
        job.State = "running";
        Publish();
        Task.Run(() => Download(job));
    }

    private static void Probe(string id, MediaSource[] sources)
    {
        var output = new StringBuilder();
        try
        {
            var args = BaseArguments(false);
            args.AddRange(new[] { "--skip-download", "--dump-single-json", "--no-progress" });
            var attempt = RunWithSourceFallback(args, sources, () => output.Clear(), line => {
                if (output.Length < 12 * 1024 * 1024)
                    output.AppendLine(line);
            }, TimeSpan.FromSeconds(45), CancellationToken.None);
            if (attempt.Exit != 0)
                throw new InvalidOperationException(attempt.Error.Length > 0 ? attempt.Error : "yt-dlp could not read formats for this source.");

            var metadata = Decode(output.ToString());
            object entries;
            if (metadata.TryGetValue("entries", out entries))
            {
                var array = entries as IEnumerable;
                metadata = array == null ? null : array.OfType<Dictionary<string, object>>().FirstOrDefault();
                if (metadata == null)
                    throw new InvalidOperationException("No downloadable video was returned.");
            }

            Reply(id, new { url = attempt.Url, generic = attempt.Generic,
                title = ShortText(Read(metadata, "title"), 180), formats = DescribeFormats(metadata) });
        }
        catch (Exception ex) { Fail(id, MediaError(ex.Message), MediaFailure(ex.Message)); }
        finally
        {
            lock (Gate)
            {
                probes--;
                Monitor.PulseAll(Gate);
            }
        }
    }

    private static List<object> DescribeFormats(Dictionary<string, object> metadata)
    {
        object value;
        var raw = metadata.TryGetValue("formats", out value) ? value as IEnumerable : null;
        var formats = new List<object>();
        var ids = new HashSet<string>();
        var counts = new Dictionary<string, int>();
        foreach (var format in (raw ?? new[] { metadata }).OfType<Dictionary<string, object>>().Reverse())
        {
            var id = Read(format, "format_id");
            var videoCodec = Read(format, "vcodec");
            var audioCodec = Read(format, "acodec");
            var hasVideo = videoCodec != "none" && Read(format, "resolution") != "audio only";
            var hasAudio = audioCodec != "none";
            object drm;
            if (!FormatId.IsMatch(id) || Read(format, "protocol") == "mhtml" ||
                    (format.TryGetValue("has_drm", out drm) && drm is bool && (bool)drm) ||
                    (!hasVideo && !hasAudio) || !ids.Add(id))
                continue;

            var details = new List<string>();
            if (hasVideo)
            {
                var width = FormatNumber(format, "width");
                var height = FormatNumber(format, "height");
                var fps = FormatNumber(format, "fps");
                details.Add(height == "" ? "Resolution unknown" : width == "" ? height + "p" : width + "×" + height);
                details.Add(fps == "" ? "FPS unknown" : fps + " fps");
            }
            var extension = ShortText(Read(format, "ext"), 16);
            details.Add(extension == "" ? "Container unknown" : extension.ToUpperInvariant());
            if (hasVideo) details.Add("V: " + CodecLabel(videoCodec));
            if (hasAudio) details.Add("A: " + CodecLabel(audioCodec));
            if (!hasVideo)
            {
                var bitrate = FormatNumber(format, "abr");
                if (bitrate != "") details.Add(bitrate + " kbps");
            }
            var kind = hasVideo ? (hasAudio ? "combined" : "video") : "audio";
            int count;
            counts.TryGetValue(kind, out count);
            if (count >= 60)
                continue;
            counts[kind] = count + 1;
            formats.Add(new { choice = "format:" + id, kind, label = String.Join(" · ", details) + " (" + id + ")" });
        }
        return formats;
    }

    private static string FormatNumber(Dictionary<string, object> format, string key)
    {
        decimal number;
        return Decimal.TryParse(Read(format, key), NumberStyles.Float, CultureInfo.InvariantCulture, out number) && number > 0
            ? number.ToString("0.##", CultureInfo.InvariantCulture) : "";
    }

    private static string CodecLabel(string codec)
    {
        switch (codec.Split('.')[0].ToLowerInvariant())
        {
            case "avc1":
            case "avc3":
            case "h264": return "H.264";
            case "hev1":
            case "hvc1":
            case "hevc": return "HEVC";
            case "vp09":
            case "vp9": return "VP9";
            case "vp08":
            case "vp8": return "VP8";
            case "av01":
            case "av1": return "AV1";
            case "aac": return "AAC";
            case "mp4a": return codec.StartsWith("mp4a.40", StringComparison.OrdinalIgnoreCase) ? "AAC" : codec;
            case "opus": return "Opus";
            case "vorbis": return "Vorbis";
            case "mp3": return "MP3";
            case "": return "Unknown";
            default: return ShortText(codec, 36);
        }
    }

    private static void Download(Job job)
    {
        var error = "";
        var state = "failed";
        var missingHttp = false;
        var editing = job.Choice == "edit-prores";
        string staging = null;
        try
        {
            Directory.CreateDirectory(folder);
            var sources = job.Sources;
            job.Sources = null;
            if (job.Choice == "original")
            {
                var source = sources[0];
                var path = OriginalDownload.Save(source.Url, source.Cookies, source.Referrer, folder, job.Title,
                    job.Cancel.Token, percent => HandleProgress(job, "VD_PROGRESS " + percent + "|NA|NA"));
                lock (Gate) job.Path = path;
                state = "completed";
                return;
            }
            if (editing)
                staging = Directory.CreateDirectory(Path.Combine(folder, ".ds-" + job.Id.Substring(0, 12))).FullName;
            var args = BaseArguments(job.UseConfig);
            args.AddRange(new[] { "--no-simulate", "--progress", "--newline", "--progress-delta", "1",
                "--progress-template", "download:VD_PROGRESS %(progress._percent_str)s|%(progress._speed_str)s|%(progress._eta_str)s",
                "--progress-template", "postprocess:VD_PROCESSING",
                "--print", "after_move:VD_PATH %(filepath)j", "--paths", staging ?? folder,
                "--output", OutputTemplate(job), "--no-overwrites", "--windows-filenames", "--abort-on-unavailable-fragments" });
            if (job.Refresh)
                args.AddRange(new[] { "--check-formats", "--no-continue" });
            var selector = FormatSelector(job.Choice);
            if (selector != null)
                args.AddRange(new[] { "--format", selector });
            ApplyPresetOutput(job.Choice, args);
            var attempt = RunWithSourceFallback(args, sources, null, line => HandleProgress(job, line),
                Timeout.InfiniteTimeSpan, job.Cancel.Token, IsExactFormat(job.Choice), job.Generic);
            error = attempt.Error;
            missingHttp = attempt.MissingHttp;
            if (job.Cancel.IsCancellationRequested)
                state = "canceled";
            else if (attempt.Exit == 0 && job.Path != null && File.Exists(job.Path))
            {
                if (editing)
                {
                    var output = ConvertForEditing(job, staging);
                    lock (Gate) job.Path = output;
                }
                state = "completed";
            }
            else if (error.Length == 0)
                error = "yt-dlp did not report a completed file.";
        }
        catch (OperationCanceledException) { state = "canceled"; }
        catch (Exception ex)
        {
            if (job.Cancel.IsCancellationRequested)
                state = "canceled";
            else
                error = ex.Message;
        }
        finally
        {
            if (staging != null)
                CleanEditingFiles(staging);
            lock (Gate)
            {
                if (editing && state != "completed") job.Path = null;
                job.State = state;
                job.Error = state == "failed" ? Sanitize(MediaError(PresetError(job.Choice, error))) : null;
                if (state == "failed")
                    job.Failure = MediaFailure(error) ?? (job.Refresh && missingHttp &&
                        error.IndexOf("Requested format is not available", StringComparison.OrdinalIgnoreCase) >= 0
                            ? "source-unavailable" : null);
                downloading = false;
                Monitor.PulseAll(Gate);
                Publish();
                StartNext();
            }
        }
    }

    private static string ConvertForEditing(Job job, string staging)
    {
        string input = Path.GetFullPath(job.Path);
        if (!String.Equals(Path.GetDirectoryName(input), staging, StringComparison.OrdinalIgnoreCase) ||
                (File.GetAttributes(staging) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidOperationException("The editing source was saved outside its temporary folder.");

        string output = Path.Combine(folder, Path.GetFileNameWithoutExtension(input) + " [ProRes 422].mov");
        if (File.Exists(output)) return output;
        string converted = Path.Combine(staging, "converted.mov");
        var args = new List<string> { "-hide_banner", "-loglevel", "error", "-nostdin", "-n", "-i", input,
            "-map", "0:v:0", "-map", "0:a:0?", "-vf", "pad=ceil(iw/2)*2:ceil(ih/2)*2", "-c:v", "prores_ks",
            "-profile:v", "2", "-pix_fmt", "yuv422p10le", "-c:a", "pcm_s16le", converted };
        var error = "";
        HandleProgress(job, "VD_PROCESSING");
        int code = Run(args, line => {}, line => {
            if (error.Length == 0 && !String.IsNullOrWhiteSpace(line)) error = Sanitize(line);
        },
            Timeout.InfiniteTimeSpan, job.Cancel.Token, null, ffmpeg);
        if (code != 0 || !File.Exists(converted))
            throw new InvalidOperationException(error.Length > 0 ? error : "FFmpeg could not create the ProRes file.");
        try { File.Move(converted, output); }
        catch (IOException) { if (!File.Exists(output)) throw; }
        return output;
    }

    private static void CleanEditingFiles(string staging)
    {
        try
        {
            if ((File.GetAttributes(staging) & FileAttributes.ReparsePoint) != 0) return;
            foreach (string file in Directory.EnumerateFiles(staging)) File.Delete(file);
            Directory.Delete(staging);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static void HandleProgress(Job job, string line)
    {
        lock (Gate)
        {
            if (line.StartsWith("VD_PATH ", StringComparison.Ordinal))
            {
                try { job.Path = Json().Deserialize<string>(line.Substring(8)); }
                catch (ArgumentException) { }
                return;
            }
            if (line == "VD_PROCESSING")
            {
                job.Percent = "Finishing";
                job.Speed = job.Eta = null;
                Publish();
                return;
            }
            if (!line.StartsWith("VD_PROGRESS ", StringComparison.Ordinal) ||
                    DateTime.UtcNow - job.LastProgress < TimeSpan.FromMilliseconds(700))
                return;
            var parts = line.Substring(12).Split('|');
            if (parts.Length != 3)
                return;
            job.Percent = CleanProgress(parts[0]);
            job.Speed = CleanProgress(parts[1]);
            job.Eta = CleanProgress(parts[2]);
            job.LastProgress = DateTime.UtcNow;
            Publish();
        }
    }

    private static List<string> BaseArguments(bool useConfig)
    {
        var args = new List<string> { "--ignore-config" };
        if (useConfig)
            args.AddRange(new[] { "--config-locations", config });
        // Let generic extraction handle sites covered by refusal-only extractors.
        args.AddRange(new[] { "--no-playlist", "--playlist-items", "1", "--no-color", "--encoding", "utf-8",
            "--socket-timeout", "15", "--no-update", "--use-extractors", "default,-piracy,-liability" });
        if (File.Exists(ffmpeg))
            args.AddRange(new[] { "--ffmpeg-location", ffmpeg });
        if (File.Exists(deno))
            args.AddRange(new[] { "--no-js-runtimes", "--js-runtimes", "deno:" + deno });
        if (Path.IsPathRooted(cache))
            args.AddRange(new[] { "--cache-dir", Path.Combine(cache, "yt-dlp") });
        return args;
    }

    private static string MediaFailure(string error)
    {
        if (MissingFragment.IsMatch(error)) return "fragment-unavailable";
        if (MissingHttp.IsMatch(error)) return "source-unavailable";
        if (UndetectedMedia.IsMatch(error) && !Regex.IsMatch(error, @"\bDRM\b", RegexOptions.IgnoreCase))
            return "media-undetected";
        return null;
    }

    private static string MediaError(string error)
    {
        return MediaFailure(error) == "media-undetected"
            ? "DownStream couldn't find a downloadable video in the available sources." : error;
    }

    private static MediaAttempt RunWithSourceFallback(List<string> args, MediaSource[] sources, Action reset,
        Action<string> output, TimeSpan limit, CancellationToken token, bool exact = false, bool genericOnly = false)
    {
        var elapsed = Stopwatch.StartNew();
        MediaAttempt result = null;
        var extractorChoices = genericOnly ? new[] { true } : exact ? new[] { false } : new[] { false, true };
        foreach (var source in sources)
        {
            // Try the normal extractor first, then generic detection before changing sources.
            foreach (bool generic in extractorChoices)
            {
                var remaining = limit == Timeout.InfiniteTimeSpan ? limit : limit - elapsed.Elapsed;
                if (limit != Timeout.InfiniteTimeSpan && remaining <= TimeSpan.Zero)
                    throw new TimeoutException("The format check timed out.");
                if (reset != null) reset();
                var attempt = new MediaAttempt { Url = source.Url, Error = "", Generic = generic };
                var command = new List<string>(args);
                if (generic) command.AddRange(new[] { "--use-extractors", "generic" });
                if (source.Referrer != null) command.AddRange(new[] { "--referer", source.Referrer });
                command.AddRange(new[] { "--", source.Url });
                bool transferStarted = false;
                Action<string> progress = line => {
                    if (line.StartsWith("VD_", StringComparison.Ordinal)) transferStarted = true;
                    output(line);
                };
                attempt.Exit = Run(command, progress, line => {
                    if (line.StartsWith("VD_", StringComparison.Ordinal)) progress(line);
                    else
                    {
                        attempt.MissingHttp |= MissingHttp.IsMatch(line);
                        attempt.Error = LastError(attempt.Error, line);
                    }
                }, remaining, token, source.Cookies);
                result = attempt;
                if (attempt.Exit == 0 || transferStarted || MediaFailure(attempt.Error) != "media-undetected")
                    return attempt;
            }
        }
        return result;
    }

    private static string OutputTemplate(Job job)
    {
        var url = new Uri(job.Url);
        if (url.Scheme == "https" && url.Host == "v.redd.it")
        {
            var media = Regex.Match(url.AbsolutePath, @"\A/([a-zA-Z0-9]+)/(?:DASHPlaylist\.mpd|HLSPlaylist\.m3u8)\z", RegexOptions.IgnoreCase);
            if (media.Success)
            {
                var title = Regex.Replace(job.Title, @"[<>:""/\\|?*]+", " ").Trim(' ', '.');
                if (title.Length > 110)
                    title = title.Substring(0, 110).TrimEnd(' ', '.');
                if (title.Length == 0)
                    title = "Reddit video";
                return title.Replace("%", "%%") + " [" + media.Groups[1].Value + "] [%(format_id).30B].%(ext)s";
            }
        }
        return "%(title).135B [%(id).30B] [%(format_id).30B].%(ext)s";
    }

    private static int Run(List<string> args, Action<string> stdout, Action<string> stderr,
        TimeSpan limit, CancellationToken token, string cookies, string executable = null)
    {
        using (var jar = SiteCookies.Create(cookies))
        using (var process = new Process())
        using (var tree = ProcessJob.Create())
        {
            token.ThrowIfCancellationRequested();
            Shutdown.Token.ThrowIfCancellationRequested();
            if (jar.Path != null)
                args.InsertRange(0, new[] { "--cookies", jar.Path });
            process.StartInfo = new ProcessStartInfo(executable ?? downloader, string.Join(" ", args.Select(Quote))) {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
                WorkingDirectory = AppDomain.CurrentDomain.BaseDirectory
            };
            if (executable == null && Path.IsPathRooted(cache))
            {
                string denoCache = Path.Combine(cache, "deno");
                Directory.CreateDirectory(denoCache);
                process.StartInfo.EnvironmentVariables["DENO_DIR"] = denoCache;
            }
            process.OutputDataReceived += (sender, e) => { if (e.Data != null) stdout(e.Data); };
            process.ErrorDataReceived += (sender, e) => { if (e.Data != null) stderr(e.Data); };
            process.Start();
            try { tree.Attach(process); }
            catch
            {
                if (!process.HasExited) process.Kill();
                process.WaitForExit();
                throw;
            }

            process.StandardInput.Close();
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            var elapsed = Stopwatch.StartNew();
            while (!process.WaitForExit(150))
            {
                if (token.IsCancellationRequested || Shutdown.IsCancellationRequested ||
                        (limit != Timeout.InfiniteTimeSpan && elapsed.Elapsed > limit))
                {
                    tree.Dispose();
                    process.WaitForExit();
                    token.ThrowIfCancellationRequested();
                    Shutdown.Token.ThrowIfCancellationRequested();
                    throw new TimeoutException("The format check timed out.");
                }
            }
            process.WaitForExit();
            token.ThrowIfCancellationRequested();
            return process.ExitCode;
        }
    }

    private static string FormatSelector(string choice)
    {
        switch (choice)
        {
            case "best": return "bv*+ba/b";
            case "2160":
            case "1440":
            case "1080":
            case "720":
            case "480":
            case "360":
                var limit = "[height<=" + choice + "]";
                return "bv*" + limit + "+ba/b" + limit + "/bv*" + limit;
            case "edit-prores": return "bv*+ba/b/bv";
            case "mp4": return CodecSelector("avc[13]|h264", "[acodec~='^(aac([.]|$)|mp4a[.]40([.]|$))']");
            case "hevc": return CodecSelector("hevc|h265|hvc1|hev1");
            case "av1": return CodecSelector("av01|av1");
            case "vp9": return CodecSelector("vp09|vp9");
            case "audio":
            case "audio-wav":
            case "audio-mp3": return "ba/b";
            case "local": return null;
        }
        var parts = choice.Split(':');
        if (parts.Length == 2 && FormatId.IsMatch(parts[1]))
        {
            var filter = "[format_id='" + parts[1] + "']";
            if (parts[0] == "format") return "best*" + filter;
            if (parts[0] == "video")
            {
                var video = "bestvideo" + filter;
                return video + "+ba/" + video;
            }
        }
        throw new InvalidOperationException("Unsupported format selection.");
    }

    private static string CodecSelector(string videoCodecs, string audioFilter = "")
    {
        var videoFilter = "[vcodec~='^(" + videoCodecs + ")([.]|$)']";
        return "bv*" + videoFilter + "[acodec=none]+ba" + audioFilter + "/b" + videoFilter + audioFilter;
    }

    private static void ApplyPresetOutput(string choice, List<string> args)
    {
        switch (choice)
        {
            case "mp4":
                args.AddRange(new[] { "--merge-output-format", "mp4", "--remux-video", "mp4" });
                break;
            case "hevc":
            case "av1":
            case "vp9":
                args.AddRange(new[] { "--merge-output-format", "mkv", "--remux-video", "mkv" });
                break;
            case "edit-prores":
                args.AddRange(new[] { "--merge-output-format", "mkv" });
                break;
            case "audio":
                args.Add("--extract-audio");
                break;
            case "audio-wav":
                args.AddRange(new[] { "--extract-audio", "--audio-format", "wav" });
                break;
            case "audio-mp3":
                args.AddRange(new[] { "--extract-audio", "--audio-format", "mp3", "--audio-quality", "0" });
                break;
        }
    }

    private static string PresetError(string choice, string error)
    {
        if (error.IndexOf("Requested format is not available", StringComparison.OrdinalIgnoreCase) < 0)
            return error;
        switch (choice)
        {
            case "mp4": return "No H.264 video with AAC audio is listed for this source. Choose another preset or check formats.";
            case "hevc": return "No H.265 video with audio is listed for this source. Choose another preset or check formats.";
            case "av1": return "No AV1 video with audio is listed for this source. Choose another preset or check formats.";
            case "vp9": return "No VP9 video with audio is listed for this source. Choose another preset or check formats.";
            default: return error;
        }
    }

    private static string VideoUrl(Dictionary<string, object> request)
    {
        var url = Read(request, "url");
        Uri parsed;
        if (url.Length > 8192 || url.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)) ||
                !Uri.TryCreate(url, UriKind.Absolute, out parsed) ||
                (parsed.Scheme != "http" && parsed.Scheme != "https") ||
                parsed.Host.Length == 0 || parsed.UserInfo.Length != 0)
            throw new InvalidOperationException("Choose a valid HTTP or HTTPS video source.");
        return url;
    }

    private static string ReadCookies(Dictionary<string, object> request, string url)
    {
        object cookies;
        return request.TryGetValue("cookies", out cookies) ? SiteCookies.Serialize(cookies, url) : null;
    }

    private static bool IsExactFormat(string choice)
    {
        return choice.StartsWith("format:", StringComparison.Ordinal) || choice.StartsWith("video:", StringComparison.Ordinal);
    }

    private static MediaSource[] ReadSources(Dictionary<string, object> request, bool allowAlternate)
    {
        var url = VideoUrl(request);
        var primary = new MediaSource { Url = url, Cookies = ReadCookies(request, url), Referrer = ReadReferrer(request) };
        object value;
        var alternate = allowAlternate && request.TryGetValue("alternate", out value) ? value as Dictionary<string, object> : null;
        if (alternate == null) return new[] { primary };
        var alternateUrl = VideoUrl(alternate);
        if (String.Equals(url, alternateUrl, StringComparison.Ordinal)) return new[] { primary };
        return new[] { primary, new MediaSource { Url = alternateUrl, Cookies = ReadCookies(alternate, alternateUrl),
            Referrer = ReadReferrer(alternate) } };
    }

    private static string ReadReferrer(Dictionary<string, object> request)
    {
        var value = Read(request, "referrer");
        Uri uri;
        if (value.Length > 8192 || value.Any(char.IsControl) || !Uri.TryCreate(value, UriKind.Absolute, out uri) ||
                (uri.Scheme != "http" && uri.Scheme != "https") || uri.Host.Length == 0 || uri.UserInfo.Length > 0)
            return null;
        return uri.GetLeftPart(UriPartial.Path);
    }

    private static string Quote(string arg)
    {
        return "\"" + Regex.Replace(arg, "(\\\\\\\\*)(\"|$)", match =>
            new string('\\', match.Groups[1].Length * 2 + (match.Groups[2].Value == "\"" ? 1 : 0)) +
            match.Groups[2].Value) + "\"";
    }

    private static bool ReadExactly(Stream stream, byte[] buffer)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int received = stream.Read(buffer, offset, buffer.Length - offset);
            if (received == 0) return false;
            offset += received;
        }
        return true;
    }

    private static JavaScriptSerializer Json()
    {
        return new JavaScriptSerializer { MaxJsonLength = 16 * 1024 * 1024 };
    }

    private static Dictionary<string, object> Decode(string value)
    {
        return Json().Deserialize<Dictionary<string, object>>(value);
    }

    private static string Read(Dictionary<string, object> value, string key)
    {
        object field;
        return value != null && value.TryGetValue(key, out field) && field != null ?
            Convert.ToString(field, System.Globalization.CultureInfo.InvariantCulture) : "";
    }

    private static string ShortText(string value, int max)
    {
        return string.Concat(value.Where(c => !char.IsControl(c)).Take(max)).Trim();
    }

    private static string Sanitize(string value) { return ShortText(HttpText.Replace(value, "[URL]"), 350); }
    private static string CleanProgress(string value) { return value.Trim() == "NA" ? null : ShortText(value, 24); }
    private static string LastError(string current, string line)
    {
        return line.IndexOf("ERROR:", StringComparison.OrdinalIgnoreCase) >= 0 ? Sanitize(line) : current;
    }

    private static void Publish() { Send(new { type = "jobs", jobs = Jobs.Select(job => job.View()).ToArray() }); }
    private static void Reply(string id, object result) { Send(new { id, result }); }
    private static void Fail(string id, string error, string failure = null) { Send(new { id, error = Sanitize(error), failure }); }

    private static void Send(object message)
    {
        var bytes = Encoding.UTF8.GetBytes(Json().Serialize(message));
        lock (OutputGate)
        {
            try
            {
                var header = BitConverter.GetBytes(bytes.Length);
                Output.Write(header, 0, header.Length);
                Output.Write(bytes, 0, bytes.Length);
                Output.Flush();
            }
            catch (IOException) { }
        }
    }
}
