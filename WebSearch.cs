using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;

/// <summary>
/// Web search for Ari, through SearXNG. By default the plugin installs SearXNG natively (its own Python environment) and runs it on
/// 127.0.0.1:8085 while the plugin is on; "Run SearXNG in Docker" runs it in a container ("ari-searxng") instead, and with
/// "Use my own SearXNG" it sends searches to an address you give. Settings live in this plugin's folder.
/// Reading pages is not part of it: fetch_page and the browser are built into ARI.
/// </summary>
[Plugin("Web Search", "Lets Ari search the web through SearXNG. Installs and runs SearXNG for you, or uses one you already have.")]
public class WebSearchPlugin : ScriptPlugin
{
    internal const string Container = "ari-searxng";
    internal const string Image     = "searxng/searxng";
    internal const int    Port      = 8085;

    /// <summary>Where searches go while the plugin runs; null while it is stopped or still starting.</summary>
    internal string? Endpoint { get; private set; }

    public override IReadOnlyList<PluginSetting> Settings { get; } =
    [
        new("own", "Use my own SearXNG", PluginSettingType.Toggle, "Off: the plugin installs and runs SearXNG for you. On: it uses the address below."),
        new("docker", "Run SearXNG in Docker", PluginSettingType.Toggle, "Off (default): SearXNG is installed natively in its own Python environment, nothing else needed. On: it runs in a Docker container instead (Docker must be installed). Ignored with your own SearXNG."),
        new("url", "My SearXNG address", PluginSettingType.Text, "Only with \"Use my own SearXNG\" on, e.g. http://192.168.1.50:8080. Its JSON output must be switched on (search: formats: json).", "http://localhost:8080"),
        new("engines", "Search engines, in order", PluginSettingType.Text, "Tried one at a time: the first that finds relevant results answers, and the next is only asked if it fails or is blocked. Comma separated, using SearXNG's engine names. Empty uses the default order; \"all\" asks every engine at once. With your own SearXNG, these engines must be switched on there.", DefaultEngines),
    ];

    internal const string DefaultEngines = "google cse, startpage, mojeek";

    /// <summary>The engines to try in order, from the setting (the default when it is empty); \"all\" gives an empty list, meaning every engine at once.</summary>
    internal static List<string> EngineOrder(WebSearchPlugin? plugin)
    {
        string raw = plugin?.Text("engines").Trim() ?? "";
        if (raw.Length == 0) raw = DefaultEngines;
        if (raw.Equals("all", StringComparison.OrdinalIgnoreCase)) return [];
        return raw.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    public override string ToolsDescription => "search_web: search the web for current results.";

    protected override async Task OnStart()
    {
        string url;
        if (Flag("own"))
        {
            url = Text("url").Trim().TrimEnd('/');
            if (!(Uri.TryCreate(url, UriKind.Absolute, out Uri? u) && (u.Scheme == "http" || u.Scheme == "https")))
                throw new Exception("Set your SearXNG address first, starting with http:// or https://.");
        }
        else if (Flag("docker"))
        {
            StatusText = "Starting SearXNG in Docker…";
            await Docker.EnsureSearXng(PluginFolder);
            url = $"http://127.0.0.1:{Port}";
        }
        else
        {
            await Native.EnsureRunning(PluginFolder, text => StatusText = text);
            url = $"http://127.0.0.1:{Port}";
        }

        await WaitForJson(url);
        Endpoint = url;
        StatusText = "Searching through " + url;
    }

    protected override async Task OnStop()
    {
        Endpoint = null;
        if (Flag("own")) return;
        if (Flag("docker")) await Docker.Stop();
        else Native.Stop();
    }

    private static async Task WaitForJson(string url)
    {
        using HttpClient http = new() { Timeout = TimeSpan.FromSeconds(10) };
        DateTime giveUp = DateTime.UtcNow.AddSeconds(90);   // a fresh start takes a few seconds to answer
        string last = "";
        while (DateTime.UtcNow < giveUp)
        {
            try
            {
                string probe = await http.GetStringAsync(url + "/search?q=test&format=json");
                if (probe.TrimStart().StartsWith("{")) return;
                last = "it didn't answer with JSON. Switch on the json format in its settings (search: formats: json).";
                break;
            }
            catch (Exception e) { last = e.Message; }
            await Task.Delay(2000);
        }
        throw new Exception($"SearXNG at {url} isn't working: {last}");
    }
}

/// <summary>Runs SearXNG in Docker for the plugin: finds Docker (starting Docker Desktop on a Mac or Windows if it isn't running),
/// writes the settings once, and reuses an existing "ari-searxng" container (including one made by older versions of ARI).</summary>
internal static class Docker
{
    public static async Task EnsureSearXng(string pluginFolder)
    {
        string docker = await Find() ?? throw new Exception(
            "Docker isn't installed. Install Docker Desktop (https://www.docker.com/products/docker-desktop/), or switch on \"Use my own SearXNG\".");

        if (!await DaemonRunning(docker) && !await StartDaemon(docker))
            throw new Exception(OperatingSystem.IsLinux()
                ? "Docker isn't running. Start it (sudo systemctl start docker), then switch this plugin off and on."
                : "Docker Desktop didn't start within a minute. Start it, then switch this plugin off and on.");

        string settings = Path.Combine(pluginFolder, "searxng");
        Directory.CreateDirectory(settings);
        bool changed = WriteSettings(settings, native: false);

        (int exists, string state, _) = await Run(docker, $"inspect -f {{{{.State.Running}}}} {WebSearchPlugin.Container}");
        if (exists == 0)
        {
            // A container of that name reading its settings from somewhere else (the one older ARI versions ran) is replaced, so the
            // plugin's settings are the ones in use.
            (_, string mount, _) = await Run(docker, $"inspect -f \"{{{{range .Mounts}}}}{{{{if eq .Destination \\\"/etc/searxng\\\"}}}}{{{{.Source}}}}{{{{end}}}}{{{{end}}}}\" {WebSearchPlugin.Container}");
            if (Path.GetFullPath(mount.Trim().TrimEnd('/')) == Path.GetFullPath(settings))
            {
                if (state.Trim() != "true") await RunOrThrow(docker, $"start {WebSearchPlugin.Container}");
                else if (changed) await RunOrThrow(docker, $"restart {WebSearchPlugin.Container}");
                return;
            }
            await RunOrThrow(docker, $"rm -f {WebSearchPlugin.Container}");
        }

        await RunOrThrow(docker, $"pull {WebSearchPlugin.Image}");
        await RunOrThrow(docker,
            $"run -d --name {WebSearchPlugin.Container} -p 127.0.0.1:{WebSearchPlugin.Port}:8080 " +
            $"-v \"{settings}:/etc/searxng\" --restart unless-stopped {WebSearchPlugin.Image}");
    }

    public static async Task Stop()
    {
        if (await Find() is not { } docker) return;
        await Run(docker, $"stop {WebSearchPlugin.Container}");
    }

    private static async Task<string?> Find()
    {
        string[] candidates = OperatingSystem.IsWindows()
            ? ["docker", @"C:\Program Files\Docker\Docker\resources\bin\docker.exe"]
            : ["/usr/local/bin/docker", "/opt/homebrew/bin/docker", "/usr/bin/docker", "docker"];
        foreach (string candidate in candidates)
        {
            if (Path.IsPathRooted(candidate) && !File.Exists(candidate)) continue;
            try { if ((await Run(candidate, "--version")).Code == 0) return candidate; } catch { }
        }
        return null;
    }

    private static async Task<bool> DaemonRunning(string docker)
    {
        try { return (await Run(docker, "info")).Code == 0; } catch { return false; }
    }

    private static async Task<bool> StartDaemon(string docker)
    {
        try
        {
            if (OperatingSystem.IsMacOS()) Process.Start(new ProcessStartInfo("open", "-a Docker") { UseShellExecute = false });
            else if (OperatingSystem.IsWindows()) Process.Start(new ProcessStartInfo("cmd", "/c start \"\" \"C:\\Program Files\\Docker\\Docker\\Docker Desktop.exe\"") { UseShellExecute = false });
            else return false;   // Linux needs a password to start the daemon
        }
        catch { return false; }

        Stopwatch waited = Stopwatch.StartNew();
        while (waited.Elapsed < TimeSpan.FromSeconds(60))
        {
            await Task.Delay(2000);
            if (await DaemonRunning(docker)) return true;
        }
        return false;
    }

    private static async Task RunOrThrow(string docker, string args)
    {
        (int code, _, string error) = await Run(docker, args);
        if (code != 0) throw new Exception($"docker {args.Split(' ')[0]} failed: {error.Trim()}");
    }

    private static async Task<(int Code, string Output, string Error)> Run(string exe, string args)
    {
        using Process p = Process.Start(new ProcessStartInfo(exe, args)
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
        })!;
        Task<string> output = p.StandardOutput.ReadToEndAsync();
        Task<string> error  = p.StandardError.ReadToEndAsync();
        await p.WaitForExitAsync();
        return (p.ExitCode, await output, await error);
    }

    /// <summary>Writes the SearXNG settings the plugin runs with. The file is the plugin's own, so it is rewritten on every start (keeping its
    /// secret key) and an update to the engine list reaches existing installs. Returns whether it changed. Google CSE answers reliably; Startpage and Mojeek are switched
    /// back on (SearXNG ships them off because they can ask for a proof-of-work CAPTCHA) as fallbacks; Bing, Brave and DuckDuckGo are off
    /// because self-hosted searches are blocked by them almost every time.</summary>
    internal static bool WriteSettings(string dir, bool native)
    {
        string path = Path.Combine(dir, "settings.yml");
        string before = File.Exists(path) ? File.ReadAllText(path) : "";
        string secret = File.Exists(path) && System.Text.RegularExpressions.Regex.Match(File.ReadAllText(path), "secret_key: \"([0-9a-f]+)\"") is { Success: true } m
            ? m.Groups[1].Value
            : Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        string text = $"""
            # Written by ARI's Web Search plugin on every start: edit the engine order on the plugin's page, not here.
            use_default_settings: true

            server:
              secret_key: "{secret}"{(native ? $"\n  port: {WebSearchPlugin.Port}\n  bind_address: \"127.0.0.1\"" : "")}
              limiter: false
              image_proxy: false

            search:
              formats:
                - html
                - json

            engines:
              - name: google cse
                disabled: false
              - name: startpage
                inactive: false
                disabled: false
              - name: mojeek
                inactive: false
                disabled: false
              - name: bing
                disabled: true
              - name: brave
                disabled: true
              - name: duckduckgo
                disabled: true
              - name: wikidata
                disabled: true
            """;
        if (text == before) return false;
        File.WriteAllText(path, text);
        return true;
    }
}

/// <summary>Runs SearXNG natively for the plugin: a Python 3.12 environment ARI downloads (~/ARI/venvs/searxng) with SearXNG's source at a
/// pinned commit, started as "python -m searx.webapp" on 127.0.0.1:8085 while the plugin is on and stopped when it is switched off. Its
/// output goes to searxng.log in the plugin's folder. A SearXNG already answering on the port (left from an earlier run) is used as it is.</summary>
internal static class Native
{
    // SearXNG has no releases; this is the commit the plugin was tested against. Changing it reinstalls on the next start.
    internal const string Commit = "d96f0ec9bbb8555bd379334a4adcbd1dc06575d5";
    private const string PythonVersion = "3.12";

    private static string Root   => Path.Combine(Paths.AppData, "venvs", "searxng");
    private static string Src    => Path.Combine(Root, "src");
    private static string Python => Path.Combine(Root, OperatingSystem.IsWindows() ? @"Scripts\python.exe" : "bin/python");
    private static string Marker => Path.Combine(Root, ".ari-searxng-" + Commit[..10]);

    private static Process? process;
    private static readonly SemaphoreSlim gate = new(1, 1);

    public static async Task EnsureRunning(string pluginFolder, Action<string> status)
    {
        await gate.WaitAsync();
        try
        {
            if (process is { HasExited: false }) return;
            if (await Answers()) return;

            if (!File.Exists(Marker))
            {
                status("Installing SearXNG (the first start takes a few minutes)…");
                await Install();
            }

            string settings = Path.Combine(pluginFolder, "searxng");
            Directory.CreateDirectory(settings);
            Docker.WriteSettings(settings, native: true);

            status("Starting SearXNG…");
            // Output goes to searxng.log, not a pipe: if ARI stops without switching the plugin off, the SearXNG left running keeps
            // working (writing to a pipe nobody reads would break it) and the next start reuses it.
            string logFile = Path.Combine(pluginFolder, "searxng.log");
            File.WriteAllText(logFile, $"--- started by ARI {DateTime.Now:yyyy-MM-dd HH:mm:ss} ---\n");
            ProcessStartInfo psi;
            if (OperatingSystem.IsWindows())
            {
                psi = new(Python) { CreateNoWindow = true };
                psi.ArgumentList.Add("-m"); psi.ArgumentList.Add("searx.webapp");
            }
            else
            {
                psi = new("/bin/sh");
                foreach (string a in new[] { "-c", "exec \"$@\" >> \"$ARI_LOG\" 2>&1", "sh", Python, "-m", "searx.webapp" }) psi.ArgumentList.Add(a);
                psi.Environment["ARI_LOG"] = logFile;
            }
            psi.WorkingDirectory = Src;
            psi.UseShellExecute = false;
            psi.Environment["SEARXNG_SETTINGS_PATH"] = Path.Combine(settings, "settings.yml");
            psi.Environment["PYTHONPATH"] = Src;
            Process started = Process.Start(psi)!;
            process = started;

            await Task.Delay(1500);
            if (started.HasExited)
                throw new Exception($"SearXNG stopped as soon as it started (exit code {started.ExitCode}). See searxng.log in the plugin's folder.");
        }
        finally { gate.Release(); }
    }

    public static void Stop()
    {
        try { if (process is { HasExited: false }) process.Kill(entireProcessTree: true); } catch { }
        process = null;
    }

    private static async Task<bool> Answers()
    {
        try
        {
            using HttpClient http = new() { Timeout = TimeSpan.FromSeconds(3) };
            return (await http.GetStringAsync($"http://127.0.0.1:{WebSearchPlugin.Port}/search?q=test&format=json")).TrimStart().StartsWith("{");
        }
        catch { return false; }
    }

    private static async Task Install()
    {
        Directory.CreateDirectory(Root);
        if (!File.Exists(Python))
            await Exec(await PythonRuntime.Ensure(PythonVersion), ["-m", "venv", Root], null, 300);

        // The source at the pinned commit, replacing any older copy.
        string zip = Path.Combine(Root, "searxng.zip"), unpacked = Path.Combine(Root, "unpacked");
        using (HttpClient http = new() { Timeout = TimeSpan.FromMinutes(5) })
            await File.WriteAllBytesAsync(zip, await http.GetByteArrayAsync($"https://github.com/searxng/searxng/archive/{Commit}.zip"));
        if (Directory.Exists(unpacked)) Directory.Delete(unpacked, true);
        System.IO.Compression.ZipFile.ExtractToDirectory(zip, unpacked);
        if (Directory.Exists(Src)) Directory.Delete(Src, true);
        Directory.Move(Directory.GetDirectories(unpacked).Single(), Src);
        Directory.Delete(unpacked, true);
        File.Delete(zip);

        await Exec(Python, ["-m", "pip", "install", "-q", "--disable-pip-version-check", "-U", "pip", "setuptools", "wheel", "pyyaml", "msgspec", "typing_extensions"], null, 600);
        await Exec(Python, ["-m", "pip", "install", "-q", "--disable-pip-version-check", "-r", Path.Combine(Src, "requirements.txt")], null, 900);

        foreach (string old in Directory.GetFiles(Root, ".ari-searxng-*")) File.Delete(old);
        File.WriteAllText(Marker, Commit);
    }

    private static async Task Exec(string exe, string[] args, string? cwd, int timeoutSeconds)
    {
        ProcessStartInfo psi = new(exe) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        if (cwd is not null) psi.WorkingDirectory = cwd;
        foreach (string a in args) psi.ArgumentList.Add(a);
        using Process p = Process.Start(psi)!;
        Task<string> output = p.StandardOutput.ReadToEndAsync();
        Task<string> error  = p.StandardError.ReadToEndAsync();
        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(timeoutSeconds));
        try { await p.WaitForExitAsync(cts.Token); }
        catch (OperationCanceledException) { try { p.Kill(true); } catch { } throw new Exception($"{Path.GetFileName(exe)} {args.FirstOrDefault()} took too long."); }
        if (p.ExitCode != 0)
        {
            string err = (await error).Trim();
            throw new Exception($"Setting up SearXNG failed: {(err.Length > 400 ? err[^400..] : err)}");
        }
        await output;
    }
}
