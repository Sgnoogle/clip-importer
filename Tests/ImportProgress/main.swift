// swiftc Sources/{Models,Lang,Importer}.swift Tests/ImportProgress/main.swift -o /tmp/test-import && /tmp/test-import
import Foundation

final class Reports: @unchecked Sendable {
    var values: [ImportProgress] = []
}

let fm = FileManager.default
let root = fm.temporaryDirectory.appendingPathComponent(UUID().uuidString)
try fm.createDirectory(at: root, withIntermediateDirectories: true)
defer { try? fm.removeItem(at: root) }
let src = root.appendingPathComponent("clip.mov")
let dest = root.appendingPathComponent("out")
let dst = dest.appendingPathComponent("clip.mov")
let data = Data(repeating: 42, count: 32 * 1024 * 1024)
let size = Int64(data.count)
let clip = Clip(id: src, name: "clip.mov", size: size, date: Date(), duration: nil,
                thumbnailURL: nil, sidecarURL: nil, proxyURL: nil, proxySize: nil, fps: nil, resolution: nil)

func run(_ mode: DeleteMode, cancelOnVerify: Bool = false) throws -> (ImportResult, [ImportProgress]) {
    try data.write(to: src)
    let options = ImportOptions(destRoot: dest, folderMode: .flat, customName: "", copySidecar: false,
                                copyProxy: false, renameWithDate: false, deleteOriginals: mode)
    let reports = Reports()
    let flag = CancelFlag()
    let result = Importer.run([clip], options: options, cancel: flag) { p in
        reports.values.append(p)
        if cancelOnVerify && p.verificationStart != nil { flag.cancel() }
    }
    precondition(result.failed.isEmpty && result.deleteFailures.isEmpty)
    precondition(reports.values.allSatisfy { $0.bytesTotal == size && $0.bytesDone <= size })
    precondition(reports.values.last?.fraction == 1)
    return (result, reports.values)
}

let (copy, copyReports) = try run(.keep)
precondition(copy.imported.count == 1 && fm.fileExists(atPath: src.path))
precondition(copyReports.allSatisfy { $0.verificationStart == nil })
let (duplicate, duplicateReports) = try run(.permanent)
precondition(duplicate.skipped.count == 1 && duplicate.deleted.count == 1)
precondition(duplicateReports.last?.skippedBytes == size)
try fm.removeItem(at: dst)
let (move, moveReports) = try run(.permanent)
precondition(move.deleted.count == 1 && !fm.fileExists(atPath: src.path))
precondition(moveReports.contains { $0.verificationStart != nil && $0.bytesDone == size && $0.verified == 0 })
let contents = try Data(contentsOf: dst)
precondition(contents == data)
try fm.removeItem(at: dst)
let (cancel, _) = try run(.permanent, cancelOnVerify: true)
precondition(cancel.cancelled && fm.fileExists(atPath: src.path))
try Data(repeating: 0, count: data.count).write(to: dst)
let (collision, collisionReports) = try run(.permanent)
precondition(collision.imported.count == 1 && collision.files.first != dst)
precondition(collisionReports.last?.skippedBytes == 0)

Lang.code = "en"
Lang.table = [:]
let large = ImportProgress(fileIndex: 0, fileCount: 1, currentName: "large.mov",
                           bytesDone: 48_000_000_000, bytesTotal: 60_000_000_000,
                           startedAt: Date(timeIntervalSinceNow: -450))
precondition(large.fraction == 0.8 && large.detail.contains("about 2 min left"))
print("OK · copy, duplicate, verified move, cancellation, collision, 60 GB at 80% ·", large.detail)
