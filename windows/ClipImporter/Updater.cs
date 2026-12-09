using System.Diagnostics;
using System.IO.Compression;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows.Threading;

namespace ClipImporter;

/// <summary>
/// Aggiornamenti automatici da GitHub (Sgnoogle/clip-importer).
/// Controlla l'ultima versione all'avvio e poi una volta al giorno (se l'opzione è attiva). Se ce n'è una più recente
/// lo dice con un avviso: "Installa e riavvia" scarica lo zip giusto (x64 o ARM), mette il nuovo ClipImporter.exe
/// al posto di quello in uso (che si può rinominare anche mentre gira) e riapre l'app. Niente si installa senza un clic.
/// </summary>
public static class Updater
{
    const string LatestUrl = "https://api.github.com/repos/Sgnoogle/clip-importer/releases/latest";
    public const string ReleasesPage = "https://github.com/Sgnoogle/clip-importer/releases/latest";

    public sealed record Release(string Version, string Notes, string Page, string? Zip);

    public static Release? Available { get; private set; }
    public static bool Installing { get; private set; }
    /// <summary>È stata trovata una versione nuova in automatico (per il fumetto nell'area di notifica).</summary>
    public static event Action<Release>? Found;
    public static Func<bool> IsWindowVisible = () => false;

    static readonly HashSet<string> shownThisSession = new();
    static DispatcherTimer? timer;
    static Settings S => AppState.Shared.RawSettings;

    public static string Current
    {
        get
        {
            var v = typeof(Updater).Assembly.GetName().Version;
            return v == null ? "0" : v.Revision > 0 ? v.ToString(4) : v.Build > 0 ? v.ToString(3) : v.ToString(2);
        }
    }

    public static bool AutoCheck
    {
        get => S.AutoCheckUpdates;
        set { S.AutoCheckUpdates = value; S.Save(); Schedule(); }
    }

    static string ExePath => Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "ClipImporter.exe");

    // MARK: Avvio

    public static void Start()
    {
        // Resto della versione precedente, rinominata durante l'aggiornamento
        try { if (File.Exists(ExePath + ".old")) File.Delete(ExePath + ".old"); } catch { }
        if (S.JustUpdatedTo is string updated)
        {
            S.JustUpdatedTo = null; S.Save();
            if (updated == Current)
            {
                var t = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.5) };
                t.Tick += (_, _) => { t.Stop(); AppState.Shared.ShowBanner(L("Updated to version {0}", updated)); };
                t.Start();
            }
        }
        Schedule();
    }

    static void Schedule()
    {
        timer?.Stop();
        timer = null;
        if (!AutoCheck) return;
        // Primo controllo poco dopo l'avvio (senza rallentarlo), poi ogni giorno
        var first = new DispatcherTimer { Interval = TimeSpan.FromSeconds(8) };
        first.Tick += async (_, _) => { first.Stop(); if (AutoCheck) await Check(manual: false); };
        first.Start();
        timer = new DispatcherTimer { Interval = TimeSpan.FromHours(24) };
        timer.Tick += async (_, _) => { if (AutoCheck) await Check(manual: false); };
        timer.Start();
    }

    // MARK: Controllo

    /// <summary><paramref name="manual"/>: dal menu "Controlla aggiornamenti…", risponde sempre.</summary>
    public static async Task Check(bool manual)
    {
        Release release;
        try { release = await FetchLatest(); }
        catch
        {
            if (manual) Dialogs.Alert(L("Couldn't check for updates"), L("Check your internet connection and try again."));
            return;
        }
        if (!IsNewer(release.Version, Current))
        {
            Available = null;
            if (manual) Dialogs.Alert(L("You're up to date"), L("Clip Importer {0} is the latest version.", Current), warning: false);
            return;
        }
        Available = release;
        if (manual) { Offer(release); return; }
        if (S.SkippedVersion == release.Version) return;
        if (IsWindowVisible()) OfferWhenConvenient();
        else Found?.Invoke(release);
    }

    /// <summary>In automatico l'avviso compare solo con la finestra aperta e senza importazioni in corso.</summary>
    public static void OfferWhenConvenient()
    {
        if (Available is not { } release || Installing || S.SkippedVersion == release.Version
            || shownThisSession.Contains(release.Version) || !IsWindowVisible() || AppState.Shared.Progress != null) return;
        Offer(release);
    }

    public static void Offer(Release release)
    {
        shownThisSession.Add(release.Version);
        var text = L("You have version {0}. Installing takes a few seconds, then Clip Importer restarts by itself.", Current);
        var notes = PlainNotes(release.Notes);
        if (notes.Length > 0) text += "\n\n" + notes;
        switch (Dialogs.Update(L("Clip Importer {0} is available", release.Version), text,
                               L("Install and restart"), L("Later"), L("Skip this version")))
        {
            case 0: Install(release); break;
            case 2: S.SkippedVersion = release.Version; S.Save(); break;
        }
    }

    // MARK: Installazione

    public static async void Install(Release release)
    {
        if (Installing) return;
        if (AppState.Shared.Progress != null)
        {
            Dialogs.Alert(L("An import is in progress"), L("Install the update when the import is finished."));
            return;
        }
        if (release.Zip == null) { Failed(release); return; }
        Installing = true;
        AppState.Shared.ShowBanner(L("Downloading Clip Importer {0}…", release.Version));
        try
        {
            var newExe = await Task.Run(() => Download(release.Zip, release.Version));
            Replace(ExePath, newExe);
            S.JustUpdatedTo = release.Version; S.Save();
            Process.Start(new ProcessStartInfo(ExePath, $"--after-update {Environment.ProcessId}") { UseShellExecute = false });
            ((App)System.Windows.Application.Current).QuitForUpdate();
        }
        catch
        {
            Installing = false;
            Failed(release);
        }
    }

    static void Failed(Release release)
    {
        if (Dialogs.Confirm(L("Couldn't install the update"), L("Download it from the website and replace the app by hand."),
                            L("Open the download page")).ok)
            ShellActions.Open(release.Page);
    }

    /// <summary>Scarica e scompatta lo zip; restituisce il nuovo ClipImporter.exe, controllato (versione attesa).</summary>
    public static async Task<string> Download(string url, string version)
    {
        var dir = Path.Combine(Path.GetTempPath(), "ClipImporterUpdate-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var zip = Path.Combine(dir, "update.zip");
        using (var http = NewClient())
        using (var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead))
        {
            response.EnsureSuccessStatusCode();
            await using var fs = File.Create(zip);
            await response.Content.CopyToAsync(fs);
        }
        var outDir = Path.Combine(dir, "unzipped");
        ZipFile.ExtractToDirectory(zip, outDir);
        var exe = Directory.EnumerateFiles(outDir, "ClipImporter.exe", SearchOption.AllDirectories).FirstOrDefault()
                  ?? throw new InvalidDataException("no exe in the zip");
        var info = FileVersionInfo.GetVersionInfo(exe);
        var got = info.FileVersion ?? "";
        if (info.ProductName != "Clip Importer" || IsNewer(got, version) || IsNewer(version, got))
            throw new InvalidDataException($"unexpected version {got}");
        return exe;
    }

    /// <summary>
    /// Windows non permette di sovrascrivere un .exe in uso, ma permette di rinominarlo: quello vecchio diventa
    /// ".old" (cancellato al prossimo avvio) e il nuovo prende il suo posto. Se qualcosa va storto, si rimette il vecchio.
    /// </summary>
    public static void Replace(string exe, string newExe)
    {
        var old = exe + ".old";
        if (File.Exists(old)) File.Delete(old);
        File.Move(exe, old);
        try { File.Move(newExe, exe); }
        catch
        {
            if (!File.Exists(exe)) File.Move(old, exe);
            throw;
        }
    }

    // MARK: GitHub

    static HttpClient NewClient()
    {
        var http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Clip-Importer-Updater");
        return http;
    }

    static async Task<Release> FetchLatest()
    {
        using var http = NewClient();
        http.Timeout = TimeSpan.FromSeconds(20);
        http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        var json = await http.GetStringAsync(LatestUrl);
        return Parse(json, RuntimeInformation.ProcessArchitecture == Architecture.Arm64);
    }

    public static Release Parse(string json, bool arm64)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var tag = root.GetProperty("tag_name").GetString() ?? throw new InvalidDataException("no tag");
        var wanted = arm64 ? "ClipImporter-Windows-arm64.zip" : "ClipImporter-Windows-x64.zip";
        string? zip = null;
        if (root.TryGetProperty("assets", out var assets))
            foreach (var a in assets.EnumerateArray())
                if (a.GetProperty("name").GetString() == wanted) zip = a.GetProperty("browser_download_url").GetString();
        var page = root.TryGetProperty("html_url", out var h) ? h.GetString() ?? ReleasesPage : ReleasesPage;
        var notes = root.TryGetProperty("body", out var b) ? b.GetString() ?? "" : "";
        var version = tag.StartsWith("v", StringComparison.OrdinalIgnoreCase) ? tag[1..] : tag;
        return new Release(version, notes, page, zip);
    }

    /// <summary>"1.10" è più nuova di "1.9"; "1.8.1" di "1.8"; "1.8.0.0" è uguale a "1.8".</summary>
    public static bool IsNewer(string a, string b)
    {
        static int[] Parts(string s) => s.Split('.').Select(p => int.TryParse(new string(p.TakeWhile(char.IsDigit).ToArray()), out var n) ? n : 0).ToArray();
        var x = Parts(a); var y = Parts(b);
        for (int i = 0; i < Math.Max(x.Length, y.Length); i++)
        {
            int l = i < x.Length ? x[i] : 0, r = i < y.Length ? y[i] : 0;
            if (l != r) return l > r;
        }
        return false;
    }

    /// <summary>Le note della versione in testo semplice: solo le novità (fino a "## Download"), senza simboli Markdown.</summary>
    public static string PlainNotes(string md)
    {
        var lines = new List<string>();
        foreach (var raw in md.Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith("## download", StringComparison.OrdinalIgnoreCase)) break;
            if (line.Length == 0 || line.StartsWith("#")) continue;
            var t = line.Replace("**", "").Replace("`", "");
            if (t.StartsWith("- ")) t = "• " + t[2..];
            lines.Add(t);
        }
        var text = string.Join("\n", lines);
        return text.Length > 700 ? text[..700] + "…" : text;
    }
}
