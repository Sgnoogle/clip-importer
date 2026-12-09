using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ClipImporter;

/// <summary>
/// ClipImporter.exe --selftest &lt;cartella&gt;
/// Prova senza finestre usata da GitHub Actions: crea una finta scheda Sony, la legge, importa,
/// sposta con verifica, controlla MEDIAPRO.XML e le traduzioni. Codice di uscita 0 = tutto ok.
/// </summary>
public static class SelfTest
{
    static int failures;
    static void Check(bool ok, string what)
    {
        Console.WriteLine((ok ? "PASS  " : "FAIL  ") + what);
        if (!ok) failures++;
    }

    public static int Run(string baseDir)
    {
        Environment.SetEnvironmentVariable("CLIPIMPORTER_DATA", System.IO.Path.Combine(baseDir, "clipimporter-selftest-data"));
        var root = System.IO.Path.Combine(baseDir, "clipimporter-selftest-" + Guid.NewGuid().ToString("N")[..8]);
        Console.WriteLine($"Clip Importer self-test in {root}");
        try
        {
            TestScanAndMove(root);
            TestCopyAndSkip(root);
            TestPhotoFormat(root);
            TestBigFileProgress();
            TestStrings();
            TestPlurals();
        }
        catch (Exception e)
        {
            Check(false, "unexpected exception: " + e);
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }
        Console.WriteLine(failures == 0 ? "ALL TESTS PASSED" : $"{failures} TEST(S) FAILED");
        return failures == 0 ? 0 : 1;
    }

    // MARK: finta scheda

    static byte[] MakeJpeg(int w, int h, byte shade)
    {
        int stride = w * 4;
        var px = new byte[stride * h];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int i = y * stride + x * 4;
                px[i] = (byte)(x * 255 / w); px[i + 1] = shade; px[i + 2] = (byte)(y * 255 / h); px[i + 3] = 255;
            }
        var bmp = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgr32, null, px, stride);
        var enc = new JpegBitmapEncoder { QualityLevel = 85 };
        enc.Frames.Add(BitmapFrame.Create(bmp));
        using var ms = new MemoryStream();
        enc.Save(ms);
        return ms.ToArray();
    }

    const string SonyXml = """
        <?xml version="1.0" encoding="UTF-8"?>
        <NonRealTimeMeta xmlns="urn:schemas-professionalDisc:nonRealTimeMeta:ver.2.00" lastUpdate="2026-04-17T16:22:04+02:00">
        	<Duration value="250"/>
        	<CreationDate value="2026-04-17T16:22:04+02:00"/>
        	<VideoFormat>
        		<VideoFrame videoCodec="AVC_3840_2160_HP@L51" captureFps="25p" formatFps="25p"/>
        		<VideoLayout pixel="3840" numOfVerticalLine="2160" aspectRatio="16:9"/>
        	</VideoFormat>
        </NonRealTimeMeta>
        """;

    const string MediaPro = "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\r\n<MediaProfile xmlns=\"http://xmlns.sony.net/pro/metadata/mediaprofile\" version=\"2.10\">\r\n\t<Contents>\r\n" +
        "\t\t<Material uri=\"./CLIP/C0001.MP4\" type=\"MP4\" fps=\"25p\" dur=\"250\">\r\n\t\t\t<RelevantInfo uri=\"./CLIP/C0001M01.XML\" type=\"XML\"/>\r\n\t\t\t<RelevantInfo uri=\"./THMBNL/C0001T01.JPG\" type=\"JPG\"/>\r\n\t\t</Material>\r\n" +
        "\t\t<Material uri=\"./CLIP/C0002.MP4\" type=\"MP4\" fps=\"25p\" dur=\"100\">\r\n\t\t\t<RelevantInfo uri=\"./CLIP/C0002M01.XML\" type=\"XML\"/>\r\n\t\t</Material>\r\n" +
        "\t</Contents>\r\n</MediaProfile>\r\n";

    static string MakeCard(string dir)
    {
        var card = System.IO.Path.Combine(dir, "card");
        var clipDir = System.IO.Path.Combine(card, "PRIVATE", "M4ROOT", "CLIP");
        var thumbDir = System.IO.Path.Combine(card, "PRIVATE", "M4ROOT", "THMBNL");
        var dcim = System.IO.Path.Combine(card, "DCIM", "100MSDCF");
        Directory.CreateDirectory(clipDir); Directory.CreateDirectory(thumbDir); Directory.CreateDirectory(dcim);
        var rnd = new Random(42);
        var video = new byte[3 * 1024 * 1024 + 123];
        rnd.NextBytes(video);
        File.WriteAllBytes(System.IO.Path.Combine(clipDir, "C0001.MP4"), video);
        File.WriteAllText(System.IO.Path.Combine(clipDir, "C0001M01.XML"), SonyXml);
        File.WriteAllBytes(System.IO.Path.Combine(thumbDir, "C0001T01.JPG"), MakeJpeg(320, 180, 40));
        File.WriteAllText(System.IO.Path.Combine(card, "PRIVATE", "M4ROOT", "MEDIAPRO.XML"), MediaPro);
        var jpg = MakeJpeg(600, 400, 160);
        File.WriteAllBytes(System.IO.Path.Combine(dcim, "DSC00001.JPG"), jpg);
        var raw = new byte[1024 * 1024];
        rnd.NextBytes(raw);
        File.WriteAllBytes(System.IO.Path.Combine(dcim, "DSC00001.ARW"), raw);
        return card;
    }

    static string Sha(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

    // MARK: prove

    static void TestScanAndMove(string root)
    {
        var card = MakeCard(System.IO.Path.Combine(root, "move"));
        Check(CardScanner.IsCameraCard(card), "camera card detected");
        var clips = CardScanner.Scan(card, deep: false);
        Check(clips.Count == 2, $"scan finds 2 items (found {clips.Count})");
        var video = clips.FirstOrDefault(c => !c.IsPhoto);
        var photo = clips.FirstOrDefault(c => c.IsPhoto);
        Check(video != null && Math.Abs((video.Duration ?? 0) - 10) < 0.01, $"video duration from Sony XML = 10 s ({video?.Duration})");
        Check(video?.Resolution == "3840×2160" && video.Fps == "25p", $"video resolution/fps ({video?.Resolution} {video?.Fps})");
        Check(video?.ThumbnailPath != null, "video THMBNL thumbnail found");
        Check(video?.Date == new DateTimeOffset(2026, 4, 17, 16, 22, 4, TimeSpan.FromHours(2)).LocalDateTime, $"video date from XML ({video?.Date:o})");
        Check(photo != null && photo.Companions.Count == 1 && photo.Badge == "RAW + JPEG", $"RAW+JPEG paired ({photo?.Badge}, {photo?.Companions.Count})");
        Check(photo?.Resolution == "600×400", $"photo resolution from header ({photo?.Resolution})");
        Check(Thumbnails.LoadFile(video?.ThumbnailPath ?? "", 200) != null, "thumbnail decodes");
        // Aggiornamenti: confronto versioni e lettura della risposta di GitHub (senza rete)
        Check(Updater.IsNewer("1.10", "1.9") && Updater.IsNewer("1.8.1", "1.8") && !Updater.IsNewer("1.8.0.0", "1.8") && !Updater.IsNewer("1.7.1", "1.8"),
              "update: version comparison");
        var rel = Updater.Parse("{\"tag_name\":\"v2.0\",\"html_url\":\"https://x/r\",\"body\":\"## What's new\\n- **A** thing\\n\\n## Download\\nzip\",\"assets\":[" +
                                "{\"name\":\"ClipImporter.zip\",\"browser_download_url\":\"https://x/mac\"}," +
                                "{\"name\":\"ClipImporter-Windows-x64.zip\",\"browser_download_url\":\"https://x/x64\"}," +
                                "{\"name\":\"ClipImporter-Windows-arm64.zip\",\"browser_download_url\":\"https://x/arm\"}]}", arm64: false);
        Check(rel.Version == "2.0" && rel.Zip == "https://x/x64" && Updater.PlainNotes(rel.Notes) == "• A thing",
              $"update: GitHub release parsed ({rel.Version}, {rel.Zip}, {Updater.PlainNotes(rel.Notes)})");
        Check(Updater.Parse("{\"tag_name\":\"v2.0\",\"assets\":[{\"name\":\"ClipImporter-Windows-arm64.zip\",\"browser_download_url\":\"https://x/arm\"}]}", arm64: true).Zip == "https://x/arm",
              "update: ARM zip chosen on ARM");
        Check(Updater.IsNewer(Updater.Current, "0"), $"update: current version readable ({Updater.Current})");
        // Sostituzione dell'exe in uso: il vecchio diventa .old, il nuovo prende il suo posto
        var exeDir = Path.Combine(Path.GetTempPath(), "ci-update-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(exeDir);
        var fakeExe = Path.Combine(exeDir, "ClipImporter.exe"); File.WriteAllText(fakeExe, "old");
        var newExe = Path.Combine(exeDir, "new.exe"); File.WriteAllText(newExe, "new");
        using (var running = new FileStream(fakeExe, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
            Updater.Replace(fakeExe, newExe);
        Check(File.ReadAllText(fakeExe) == "new" && File.ReadAllText(fakeExe + ".old") == "old", "update: exe replaced, old one kept as .old");

        // Rotazione a mano: una miniatura orizzontale girata di 90° diventa verticale, di 180° resta orizzontale
        var thumbImg = Thumbnails.LoadFile(video?.ThumbnailPath ?? "", 200);
        var turned = Thumbnails.Rotate(thumbImg, 90);
        Check(thumbImg != null && turned != null && thumbImg.Width > thumbImg.Height && turned.Height > turned.Width,
              $"rotate 90° makes the thumbnail vertical ({thumbImg?.Width}x{thumbImg?.Height} -> {turned?.Width}x{turned?.Height})");
        var flipped = Thumbnails.Rotate(thumbImg, -180);
        Check(flipped != null && flipped.Width > flipped.Height, "rotate 180° keeps it horizontal");

        var hashes = new Dictionary<string, string>
        {
            ["C0001.MP4"] = Sha(video!.Path),
            ["DSC00001.JPG"] = Sha(photo!.Path),
            ["DSC00001.ARW"] = Sha(photo.Companions[0]),
        };
        var dest = System.IO.Path.Combine(root, "move-dest");
        var o = new ImportOptions { DestRoot = dest, FolderMode = FolderMode.Flat, DeleteOriginals = DeleteMode.Permanent };
        int reports = 0;
        var r = Importer.Run(clips, o, CancellationToken.None, _ => reports++);
        Check(r.Imported.Count == 2 && r.Failed.Count == 0, $"move: imported 2, failed 0 ({r.Imported.Count}, {string.Join("; ", r.Failed.Select(f => f.Message))})");
        Check(r.Deleted.Count == 2 && r.DeleteFailures.Count == 0, $"move: originals deleted ({r.Deleted.Count}, {string.Join("; ", r.DeleteFailures.Select(f => f.Message))})");
        Check(reports > 0, "progress reported");
        foreach (var (name, hash) in hashes)
        {
            var p = System.IO.Path.Combine(dest, name);
            Check(File.Exists(p) && Sha(p) == hash, $"destination {name} identical to original");
        }
        Check(!File.Exists(video.Path) && !File.Exists(video.SidecarPath!) && !File.Exists(video.ThumbnailPath!), "video, XML and thumbnail removed from card");
        Check(!File.Exists(photo.Path) && !File.Exists(photo.Companions[0]), "JPEG and RAW removed from card");
        var mediapro = File.ReadAllText(System.IO.Path.Combine(card, "PRIVATE", "M4ROOT", "MEDIAPRO.XML"));
        Check(!mediapro.Contains("C0001") && mediapro.Contains("./CLIP/C0002.MP4") && mediapro.Contains("</MediaProfile>"),
              "MEDIAPRO.XML: only the moved clip's <Material> removed");
        Check(!Directory.EnumerateFiles(dest, "*.part", SearchOption.AllDirectories).Any(), "no temporary .part files left");

        // Mai cancellare se sorgente e destinazione coincidono
        var same = CardScanner.Scan(dest, deep: true);
        var r2 = Importer.Run(same, new ImportOptions { DestRoot = dest, FolderMode = FolderMode.Flat, DeleteOriginals = DeleteMode.Permanent },
                              CancellationToken.None, _ => { });
        Check(r2.Deleted.Count == 0 && hashes.Keys.All(n => File.Exists(System.IO.Path.Combine(dest, n))), "same-folder move deletes nothing");
    }

    static void TestCopyAndSkip(string root)
    {
        var card = MakeCard(System.IO.Path.Combine(root, "copy"));
        var clips = CardScanner.Scan(card, deep: false);
        var dest = System.IO.Path.Combine(root, "copy-dest");
        var o = new ImportOptions { DestRoot = dest, FolderMode = FolderMode.ByShootDay, CopySidecar = true, RenameWithDate = false };
        var r = Importer.Run(clips, o, CancellationToken.None, _ => { });
        Check(r.Imported.Count == 2 && r.Deleted.Count == 0, "copy: 2 imported, nothing deleted");
        Check(clips.All(c => File.Exists(c.Path)), "copy: originals still on card");
        var day = System.IO.Path.Combine(dest, "2026-04-17");
        Check(File.Exists(System.IO.Path.Combine(day, "C0001.MP4")) && File.Exists(System.IO.Path.Combine(day, "C0001M01.XML")),
              "copy: shooting-day folder with clip and XML sidecar");
        var again = Importer.Run(clips, o, CancellationToken.None, _ => { });
        Check(again.Skipped.Count == 2 && again.Imported.Count == 0, "re-import skips identical files");

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var cancelled = Importer.Run(clips, new ImportOptions { DestRoot = System.IO.Path.Combine(root, "cancel-dest") }, cts.Token, _ => { });
        Check(cancelled.Cancelled && cancelled.Imported.Count == 0, "cancel stops the import");
    }

    /// <summary>Foto RAW + JPEG importando solo uno dei due: l'altro non si tocca mai.</summary>
    static void TestPhotoFormat(string root)
    {
        foreach (var format in new[] { PhotoFormat.Processed, PhotoFormat.Raw })
        {
            var card = MakeCard(System.IO.Path.Combine(root, "format-" + format));
            var photo = CardScanner.Scan(card, deep: false).First(c => c.IsPhoto);
            Check(photo.IsRawPair && photo.ProcessedLabel == "JPEG", $"[{format}] RAW + JPEG pair recognised");
            string jpg = photo.Path, raw = photo.Companions[0];
            string wanted = format == PhotoFormat.Raw ? raw : jpg, other = format == PhotoFormat.Raw ? jpg : raw;
            string wantedSha = Sha(wanted), otherSha = Sha(other);
            var job = photo.Restricted(format);
            Check(job.Path == wanted && job.Companions.Count == 0 && job.ImportSize == new FileInfo(wanted).Length, $"[{format}] only the chosen file");

            var dest = System.IO.Path.Combine(root, "format-dest-" + format);
            var r = Importer.Run(new List<Clip> { job }, new ImportOptions { DestRoot = dest, FolderMode = FolderMode.Flat, DeleteOriginals = DeleteMode.Permanent },
                                 CancellationToken.None, _ => { });
            Check(r.Imported.Count == 1 && r.Deleted.Count == 1, $"[{format}] moved");
            Check(Directory.GetFiles(dest).Length == 1 && Sha(System.IO.Path.Combine(dest, System.IO.Path.GetFileName(wanted))) == wantedSha, $"[{format}] only the chosen file in the destination, identical");
            Check(!File.Exists(wanted) && File.Exists(other) && Sha(other) == otherSha, $"[{format}] the other file untouched on the card");

            var keys = new HashSet<string>();
            ImportedStore.Record(photo, format, true, keys);
            var left = CardScanner.Scan(card, deep: false).First(c => c.IsPhoto);
            Check(!ImportedStore.IsImported(left, PhotoFormat.Both, keys), $"[{format}] the other file doesn't count as imported");
            Check(!ImportedStore.IsNew(left, format, keys), $"[{format}] the other file isn't offered again");
            Check(ImportedStore.IsNew(left, PhotoFormat.Both, keys), $"[{format}] offered again when the choice changes");

            var copied = new HashSet<string>();
            ImportedStore.Record(photo, format, false, copied);
            Check(ImportedStore.IsImported(photo, format, copied) && !ImportedStore.IsImported(photo, PhotoFormat.Both, copied), $"[{format}] copied: imported only for that choice");
        }
        var plain = new Clip { Path = "C0001.MP4", Size = 1, Date = DateTime.Now };
        var k = new HashSet<string>();
        ImportedStore.Record(plain, PhotoFormat.Raw, false, k);
        Check(ReferenceEquals(plain.Restricted(PhotoFormat.Raw), plain) && ImportedStore.IsImported(plain, PhotoFormat.Raw, k), "videos ignore the RAW/JPEG choice");
    }

    static readonly Regex Placeholder = new(@"\{\d+\}");
    static HashSet<string> Placeholders(string s) => new(Placeholder.Matches(s).Select(m => m.Value));

    /// <summary>File oltre i 3 GB: byte × byte non sta in un long (sul Mac chiudeva l'app, 1.5-1.7).</summary>
    static void TestBigFileProgress()
    {
        const long size = 12_314_757_949, gb200 = 200_000_000_000;
        long copy = ImportProgress.ShownBytes(822_083_584, size, size);
        Check(Math.Abs(copy - 822_083_584) <= 1, $"12 GB clip, copying: shown bytes are right ({copy})");
        long move = ImportProgress.ShownBytes(size, size * 2, size);
        Check(Math.Abs(move - size / 2) <= 1, $"12 GB clip, moving: half of the work = half of the file ({move})");
        Check(ImportProgress.ShownBytes(gb200 * 2, gb200 * 2, gb200) == gb200 && ImportProgress.ShownBytes(gb200 * 3, gb200 * 2, gb200) == gb200,
            "200 GB clip: ends exactly at its size, never beyond");
        Check(ImportProgress.ShownBytes(0, 0, 0) == 0, "empty clip: no division by zero");
    }

    static void TestStrings()
    {
        var all = Lang.LoadAll();
        Check(all.Count > 0, $"translations loaded ({string.Join(", ", all.Keys.OrderBy(k => k))})");
        int bad = 0;
        foreach (var (lang, table) in all)
        {
            Check(Lang.Supported.Contains(lang), $"language '{lang}' is supported");
            foreach (var (key, value) in table)
            {
                var baseKey = key.Contains('#') ? key[..key.IndexOf('#')] : key;
                if (!Placeholders(baseKey).SetEquals(Placeholders(value)))
                {
                    bad++;
                    Console.WriteLine($"      [{lang}] placeholder mismatch: \"{key}\" → \"{value}\"");
                }
            }
        }
        Check(bad == 0, "every translation keeps its {0}/{1} placeholders");

        foreach (var lang in Lang.Supported)
        {
            Lang.Use(lang);
            var s = L("Import {0} new · {1}", 3, "1 GB");
            Check(s.Contains('3') && s.Contains("1 GB") && !s.Contains("{0}"), $"[{lang}] L() formats: {s}");
        }
        Lang.Use("en");
    }

    static void TestPlurals()
    {
        Check(PluralCategory(1, "ru") == "one" && PluralCategory(2, "ru") == "few" && PluralCategory(5, "ru") == "many"
              && PluralCategory(21, "ru") == "one" && PluralCategory(11, "ru") == "many" && PluralCategory(13, "ru") == "many",
              "Russian plural rules");
        Check(PluralCategory(0, "fr") == "one" && PluralCategory(2, "fr") == "other" && PluralCategory(0, "en") == "other"
              && PluralCategory(7, "ja") == "other", "other plural rules");
    }
}
