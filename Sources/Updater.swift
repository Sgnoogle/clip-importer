import AppKit

/// Aggiornamenti automatici da GitHub (Sgnoogle/clip-importer).
/// Controlla l'ultima versione pubblicata all'avvio e poi una volta al giorno (se l'opzione è attiva).
/// Se ce n'è una più recente lo dice con un avviso: "Installa e riavvia" scarica ClipImporter.zip,
/// lo scompatta, sostituisce l'app e la riapre. Niente viene installato senza il clic dell'utente.
@MainActor
final class Updater {
    static let shared = Updater()

    nonisolated static let latestURL = URL(string: "https://api.github.com/repos/Sgnoogle/clip-importer/releases/latest")!
    nonisolated static let bundleID = "com.sgnoogle.clipimporter"
    nonisolated static let releasesPage = URL(string: "https://github.com/Sgnoogle/clip-importer/releases/latest")!

    struct Release {
        let version: String         // "1.9" (senza la "v")
        let notes: String
        let page: URL
        let zip: URL?               // ClipImporter.zip
    }

    private let defaults = UserDefaults.standard
    /// Versione nuova trovata (resta finché non si installa o si salta)
    private(set) var available: Release?
    private var shownThisSession: Set<String> = []
    private var timer: Timer?
    private(set) var installing = false

    /// Chiamato quando lo stato cambia (es. per aggiornare il menu)
    var onChange: (() -> Void)?
    /// Mostra la finestra principale, se serve
    var isWindowVisible: () -> Bool = { false }

    var current: String { Bundle.main.object(forInfoDictionaryKey: "CFBundleShortVersionString") as? String ?? "0" }

    var autoCheck: Bool {
        get { defaults.object(forKey: "autoCheckUpdates") as? Bool ?? true }
        set { defaults.set(newValue, forKey: "autoCheckUpdates"); schedule() }
    }

    // MARK: - Avvio

    func start() {
        // Dopo un aggiornamento: un saluto discreto nella nuova versione
        if let updated = defaults.string(forKey: "justUpdatedTo") {
            defaults.removeObject(forKey: "justUpdatedTo")
            if updated == current {
                DispatchQueue.main.asyncAfter(deadline: .now() + 1.5) {
                    AppState.shared.showBanner(L("Updated to version {0}", updated))
                }
            }
        }
        schedule()
    }

    private func schedule() {
        timer?.invalidate()
        timer = nil
        guard autoCheck else { return }
        // Primo controllo poco dopo l'avvio (senza rallentarlo), poi ogni giorno
        DispatchQueue.main.asyncAfter(deadline: .now() + 8) { [weak self] in
            guard let self, self.autoCheck else { return }
            Task { await self.check(manual: false) }
        }
        timer = Timer.scheduledTimer(withTimeInterval: 24 * 3600, repeats: true) { _ in
            Task { @MainActor in
                guard Updater.shared.autoCheck else { return }
                await Updater.shared.check(manual: false)
            }
        }
    }

    // MARK: - Controllo

    /// `manual`: dal menu "Controlla aggiornamenti…", risponde sempre (anche "sei aggiornato" o un errore).
    func check(manual: Bool) async {
        let release: Release
        do {
            release = try await Self.fetchLatest()
        } catch {
            if manual { AppState.shared.alert(L("Couldn't check for updates"), L("Check your internet connection and try again.")) }
            return
        }
        guard Self.isNewer(release.version, than: current) else {
            available = nil
            onChange?()
            if manual { AppState.shared.alert(L("You're up to date"), L("Clip Importer {0} is the latest version.", current)) }
            return
        }
        available = release
        onChange?()
        if manual {
            offer(release)
        } else if defaults.string(forKey: "skippedVersion") != release.version {
            offerWhenConvenient()
        }
    }

    /// In automatico l'avviso compare solo con la finestra aperta e senza importazioni in corso;
    /// altrimenti aspetta la prossima apertura della finestra (e intanto lo segnala il menu in alto).
    func offerWhenConvenient() {
        guard let release = available, !installing,
              defaults.string(forKey: "skippedVersion") != release.version,
              !shownThisSession.contains(release.version),
              isWindowVisible(), AppState.shared.progress == nil else { return }
        offer(release)
    }

    func offer(_ release: Release) {
        shownThisSession.insert(release.version)
        let a = NSAlert()
        a.messageText = L("Clip Importer {0} is available", release.version)
        var info = L("You have version {0}. Installing takes a few seconds, then Clip Importer restarts by itself.", current)
        let notes = Self.plainNotes(release.notes)
        if !notes.isEmpty { info += "\n\n" + notes }
        a.informativeText = info
        a.addButton(withTitle: L("Install and restart"))
        a.addButton(withTitle: L("Later"))
        a.addButton(withTitle: L("Skip this version"))
        switch a.runModal() {
        case .alertFirstButtonReturn: install(release)
        case .alertThirdButtonReturn: defaults.set(release.version, forKey: "skippedVersion")
        default: break
        }
    }

    // MARK: - Installazione

    func install(_ release: Release) {
        guard !installing else { return }
        if AppState.shared.progress != nil {
            AppState.shared.alert(L("An import is in progress"), L("Install the update when the import is finished."))
            return
        }
        guard let zip = release.zip else { failed(release); return }
        installing = true
        onChange?()
        AppState.shared.showBanner(L("Downloading Clip Importer {0}…", release.version))
        Task {
            do {
                let newApp = try await Self.download(zip, expecting: release.version)
                try relaunch(replacingWith: newApp, version: release.version)
            } catch {
                installing = false
                onChange?()
                failed(release)
            }
        }
    }

    private func failed(_ release: Release) {
        let a = NSAlert()
        a.messageText = L("Couldn't install the update")
        a.informativeText = L("Download it from the website and replace the app by hand.")
        a.addButton(withTitle: L("Open the download page"))
        a.addButton(withTitle: L("Cancel"))
        if a.runModal() == .alertFirstButtonReturn { NSWorkspace.shared.open(release.page) }
    }

    /// Scarica e scompatta lo zip; restituisce la nuova app, controllata (stesso identificativo, versione attesa).
    nonisolated static func download(_ url: URL, expecting version: String) async throws -> URL {
        var request = URLRequest(url: url)
        request.setValue("Clip-Importer-Updater", forHTTPHeaderField: "User-Agent")
        let (tmp, response) = try await URLSession.shared.download(for: request)
        guard (response as? HTTPURLResponse)?.statusCode == 200 else { throw UpdateError.download }
        let fm = FileManager.default
        let dir = fm.temporaryDirectory.appendingPathComponent("ClipImporterUpdate-\(UUID().uuidString)")
        try fm.createDirectory(at: dir, withIntermediateDirectories: true)
        let zipFile = dir.appendingPathComponent("ClipImporter.zip")
        try fm.moveItem(at: tmp, to: zipFile)
        let unzip = Process()
        unzip.executableURL = URL(fileURLWithPath: "/usr/bin/ditto")
        unzip.arguments = ["-x", "-k", zipFile.path, dir.appendingPathComponent("unzipped").path]
        try unzip.run()
        unzip.waitUntilExit()
        guard unzip.terminationStatus == 0 else { throw UpdateError.unzip }
        let root = dir.appendingPathComponent("unzipped")
        guard let e = fm.enumerator(at: root, includingPropertiesForKeys: nil),
              let app = e.compactMap({ $0 as? URL }).first(where: { $0.pathExtension == "app" }),
              let bundle = Bundle(url: app),
              bundle.bundleIdentifier == bundleID,
              bundle.object(forInfoDictionaryKey: "CFBundleShortVersionString") as? String == version
        else { throw UpdateError.invalid }
        return app
    }

    /// Sostituisce l'app dopo che questa si è chiusa (uno script che aspetta la sua uscita), poi la riapre.
    private func relaunch(replacingWith newApp: URL, version: String) throws {
        let target = Bundle.main.bundleURL
        let parent = target.deletingLastPathComponent()
        guard FileManager.default.isWritableFile(atPath: parent.path) else { throw UpdateError.notWritable }
        let script = Self.updateScript(pid: ProcessInfo.processInfo.processIdentifier, target: target, newApp: newApp)
        let scriptURL = newApp.deletingLastPathComponent().appendingPathComponent("update.sh")
        try script.write(to: scriptURL, atomically: true, encoding: .utf8)
        let p = Process()
        p.executableURL = URL(fileURLWithPath: "/bin/bash")
        p.arguments = [scriptURL.path]
        try p.run()
        defaults.set(version, forKey: "justUpdatedTo")
        NSApp.terminate(nil)
    }

    /// Aspetta che l'app si chiuda, mette la nuova al posto della vecchia (se qualcosa va storto rimette la vecchia)
    /// e la riapre.
    nonisolated static func updateScript(pid: Int32, target: URL, newApp: URL) -> String {
        """
        #!/bin/bash
        while kill -0 \(pid) 2>/dev/null; do sleep 0.2; done
        T=\(quoted(target.path))
        N=\(quoted(newApp.path))
        rm -rf "$T.old"
        if mv "$T" "$T.old" && mv "$N" "$T"; then
            rm -rf "$T.old"
        else
            [ -e "$T" ] || mv "$T.old" "$T"
        fi
        xattr -dr com.apple.quarantine "$T" 2>/dev/null
        open "$T"
        """
    }

    nonisolated static func quoted(_ s: String) -> String { "'" + s.replacingOccurrences(of: "'", with: "'\\''") + "'" }

    enum UpdateError: Error { case download, unzip, invalid, notWritable, badResponse }

    // MARK: - GitHub

    nonisolated static func fetchLatest() async throws -> Release {
        var request = URLRequest(url: latestURL, timeoutInterval: 20)
        request.setValue("application/vnd.github+json", forHTTPHeaderField: "Accept")
        request.setValue("Clip-Importer-Updater", forHTTPHeaderField: "User-Agent")
        let (data, response) = try await URLSession.shared.data(for: request)
        guard (response as? HTTPURLResponse)?.statusCode == 200 else { throw UpdateError.badResponse }
        return try parse(data)
    }

    nonisolated static func parse(_ data: Data) throws -> Release {
        guard let json = try JSONSerialization.jsonObject(with: data) as? [String: Any],
              let tag = json["tag_name"] as? String else { throw UpdateError.badResponse }
        let assets = json["assets"] as? [[String: Any]] ?? []
        let zip = assets.first { $0["name"] as? String == "ClipImporter.zip" }
            .flatMap { $0["browser_download_url"] as? String }
            .flatMap(URL.init(string:))
        let page = (json["html_url"] as? String).flatMap(URL.init(string:)) ?? releasesPage
        let version = tag.hasPrefix("v") || tag.hasPrefix("V") ? String(tag.dropFirst()) : tag
        return Release(version: version, notes: json["body"] as? String ?? "", page: page, zip: zip)
    }

    /// "1.10" è più nuova di "1.9"; "1.8.1" di "1.8".
    nonisolated static func isNewer(_ a: String, than b: String) -> Bool {
        func parts(_ s: String) -> [Int] { s.split(separator: ".").map { Int($0.prefix(while: \.isNumber)) ?? 0 } }
        let x = parts(a), y = parts(b)
        for i in 0..<max(x.count, y.count) {
            let l = i < x.count ? x[i] : 0, r = i < y.count ? y[i] : 0
            if l != r { return l > r }
        }
        return false
    }

    /// Le note della versione in testo semplice: solo la parte "novità" (fino a "## Download"), senza simboli Markdown.
    nonisolated static func plainNotes(_ md: String) -> String {
        var lines: [String] = []
        for raw in md.components(separatedBy: .newlines) {
            let line = raw.trimmingCharacters(in: .whitespaces)
            if line.lowercased().hasPrefix("## download") { break }
            if line.hasPrefix("#") || line.isEmpty { continue }
            var t = line.replacingOccurrences(of: "**", with: "").replacingOccurrences(of: "`", with: "")
            if t.hasPrefix("- ") { t = "• " + t.dropFirst(2) }
            lines.append(t)
        }
        let text = lines.joined(separator: "\n")
        return text.count > 700 ? String(text.prefix(700)) + "…" : text
    }
}
