using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;

namespace Juice;

/// <summary>Die neueste veröffentlichte Version mit den Adressen von Programm und Prüfsumme.</summary>
sealed record Release(Version Version, Uri Program, Uri Checksum);

/// <summary>
/// Sieht bei GitHub nach einer neuen Version und tauscht das Programm auf Wunsch aus. Installiert wird nie von
/// selbst. Die neue Datei muss zur Prüfsumme passen und mit --version zeigen, dass sie startet, bevor sie die
/// alte ersetzt. An GitHub geht nur die Anfrage selbst.
/// </summary>
static class Updater
{
    const string Repository = "alhasan-ramadan/juice";
    const string ProgramName = "Juice.exe";
    const long MaxBytes = 50 * 1024 * 1024;

    /// <summary>So oft wird höchstens nachgesehen.</summary>
    public static readonly TimeSpan CheckInterval = TimeSpan.FromHours(24);

    /// <summary>Nur für Tests: ersetzt das Netz.</summary>
    internal static HttpMessageHandler? Handler { get; set; }

    public static Version Current { get; } = Short(Assembly.GetExecutingAssembly().GetName().Version!);

    public static bool IsNewer(string? version) => Version.TryParse(version, out var parsed) && Short(parsed) > Current;

    public static async Task<Release> LatestAsync()
    {
        using var http = Client();
        return Parse(await http.GetStringAsync($"https://api.github.com/repos/{Repository}/releases/latest"));
    }

    internal static Release Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        string tag = root.GetProperty("tag_name").GetString() ?? "";
        if (!Version.TryParse(tag.TrimStart('v'), out var version))
            throw new InvalidDataException($"Unbekannte Version „{tag}“");
        // Nur Dateien aus dem eigenen Release annehmen.
        string expected = $"https://github.com/{Repository}/releases/download/{tag}/";
        Uri Asset(string name)
        {
            foreach (var asset in root.GetProperty("assets").EnumerateArray())
                if (asset.GetProperty("name").GetString() == name
                    && asset.GetProperty("browser_download_url").GetString() is { } url && url == expected + name)
                    return new Uri(url);
            throw new InvalidDataException($"{name} fehlt im Release {tag}");
        }
        return new Release(Short(version), Asset(ProgramName), Asset(ProgramName + ".sha256"));
    }

    /// <summary>Lädt, prüft und tauscht das Programm aus. Bei jedem Fehler bleibt das alte stehen.</summary>
    public static Task InstallAsync(Release release) => InstallAsync(release, Environment.ProcessPath!, VersionOf);

    internal static async Task InstallAsync(Release release, string program, Func<string, string> versionOf)
    {
        string candidate = Path.ChangeExtension(program, ".neu.exe"), previous = Path.ChangeExtension(program, ".alt.exe");
        try
        {
            using (var http = Client())
            {
                string checksum = (await http.GetStringAsync(release.Checksum)).Split(' ', 2)[0].Trim();
                byte[] content = await http.GetByteArrayAsync(release.Program);
                if (!checksum.Equals(Convert.ToHexString(SHA256.HashData(content)), StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Die Prüfsumme stimmt nicht.");
                await File.WriteAllBytesAsync(candidate, content);
            }
            string started = await Task.Run(() => versionOf(candidate));
            if (started != release.Version.ToString())
                throw new InvalidDataException("Die neue Version startet nicht richtig.");

            // Ein laufendes Programm lässt sich umbenennen, aber nicht überschreiben.
            File.Delete(previous);
            File.Move(program, previous);
            try
            {
                File.Move(candidate, program);
            }
            catch
            {
                File.Move(previous, program);
                throw;
            }
        }
        finally
        {
            TryDelete(candidate);
        }
    }

    /// <summary>Startet das ausgetauschte Programm; es wartet, bis dieses hier beendet ist.</summary>
    public static void StartNew() =>
        Process.Start(new ProcessStartInfo(Environment.ProcessPath!, ["--updated", Environment.ProcessId.ToString()]))?.Dispose();

    /// <summary>Nach einem Update auf das Ende der alten Version warten.</summary>
    public static void WaitForPrevious(string processId)
    {
        try
        {
            using var process = Process.GetProcessById(int.Parse(processId));
            process.WaitForExit(TimeSpan.FromSeconds(15));
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or OverflowException or InvalidOperationException)
        {
            // Schon beendet.
        }
    }

    /// <summary>Räumt die alte Version nach einem Update weg.</summary>
    public static void CleanUp()
    {
        TryDelete(Path.ChangeExtension(Environment.ProcessPath!, ".alt.exe"));
        TryDelete(Path.ChangeExtension(Environment.ProcessPath!, ".neu.exe"));
    }

    /// <summary>Für die Kommandozeile: sofort nachsehen und installieren.</summary>
    public static int RunCommand(TextWriter output)
    {
        try
        {
            var release = LatestAsync().GetAwaiter().GetResult();
            if (release.Version <= Current)
            {
                output.WriteLine($"{Current} ist aktuell.");
                return 0;
            }
            InstallAsync(release).GetAwaiter().GetResult();
            output.WriteLine($"{release.Version} installiert, gilt ab dem nächsten Start.");
            return 0;
        }
        catch (Exception ex)
        {
            output.WriteLine($"Update fehlgeschlagen: {ex.Message}");
            return 1;
        }
    }

    static string VersionOf(string program)
    {
        var start = new ProcessStartInfo(program, ["--version"]) { RedirectStandardOutput = true, CreateNoWindow = true };
        // Fehlt die passende .NET-Laufzeit, soll kein Fenster aufgehen.
        start.Environment["DOTNET_DISABLE_GUI_ERRORS"] = "1";
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        if (!process.WaitForExit(TimeSpan.FromSeconds(20)))
        {
            process.Kill();
            return "";
        }
        return process.ExitCode == 0 ? output.GetAwaiter().GetResult().Trim() : "";
    }

    static HttpClient Client()
    {
        var http = Handler is null ? new HttpClient() : new HttpClient(Handler, disposeHandler: false);
        http.Timeout = TimeSpan.FromSeconds(60);
        http.MaxResponseContentBufferSize = MaxBytes;
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Juice");   // GitHub verlangt eine Kennung.
        return http;
    }

    static Version Short(Version version) => new(version.Major, version.Minor, Math.Max(version.Build, 0));

    static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Wird beim nächsten Start noch einmal versucht.
        }
    }
}
