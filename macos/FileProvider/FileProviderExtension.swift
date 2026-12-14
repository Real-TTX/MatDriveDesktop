import FileProvider
import UniformTypeIdentifiers
import os

/// MatDrive's File Provider (docs/DESIGN.md, "macOS: File Provider"): one domain = the person's My Drive, the items are the drive's items by id, and
/// every operation is a call of `/api/v1/drive`. The extension keeps no database: the system keeps the replica, the server keeps the truth.
final class FileProviderExtension: NSObject, NSFileProviderReplicatedExtension {
    private let domain: NSFileProviderDomain
    private let client: DriveClient
    private let log = Logger(subsystem: "info.schmoldt.matdrive.desktop.fileprovider", category: "extension")

    /// Names that are never uploaded (as on Windows): Finder's and Office's own files.
    private static func isIgnored(_ name: String) -> Bool {
        let lower = name.lowercased()
        return lower == ".ds_store" || lower == "thumbs.db" || lower == "desktop.ini" || name.hasPrefix("~$") || name.hasPrefix(".~lock.")
            || lower.hasSuffix(".tmp") || lower.hasSuffix(".matdrive-part")
    }

    required convenience init(domain: NSFileProviderDomain) {
        self.init(domain: domain, client: DriveClient())
    }

    /// Tests pass a client with their own account.
    init(domain: NSFileProviderDomain, client: DriveClient) {
        self.domain = domain
        self.client = client
        super.init()
        log.info("started for domain \(domain.identifier.rawValue, privacy: .public)")
    }

    func invalidate() {}

    // MARK: - Items and contents

    func item(for identifier: NSFileProviderItemIdentifier, request: NSFileProviderRequest,
              completionHandler: @escaping (NSFileProviderItem?, Error?) -> Void) -> Progress {
        if identifier == .rootContainer {
            completionHandler(RootItem(displayName: domain.displayName), nil)
            return Progress()
        }
        if identifier == .trashContainer {
            completionHandler(TrashItem(), nil)
            return Progress()
        }
        return run(Progress(totalUnitCount: 1), fail: { completionHandler(nil, $0) }) { [client] in
            guard let id = try identifier.driveId() else { throw NSFileProviderError(.noSuchItem) }
            completionHandler(FileProviderItem(try await client.item(id)), nil)
        }
    }

    func fetchContents(for itemIdentifier: NSFileProviderItemIdentifier, version requestedVersion: NSFileProviderItemVersion?,
                       request: NSFileProviderRequest, completionHandler: @escaping (URL?, NSFileProviderItem?, Error?) -> Void) -> Progress {
        let progress = Progress(totalUnitCount: 100)
        return run(progress, fail: { completionHandler(nil, nil, $0) }) { [client, domain] in
            guard let id = try itemIdentifier.driveId() else { throw NSFileProviderError(.noSuchItem) }
            // into the domain's temporary folder (same volume: the system moves the file instead of copying it)
            let folder = (try? NSFileProviderManager(for: domain)?.temporaryDirectoryURL()) ?? FileManager.default.temporaryDirectory
            let target = folder.appendingPathComponent(UUID().uuidString)
            // the bytes and the item must be the same version: when somebody saved in between, once more
            for attempt in 1...3 {
                let etag = try await client.download(id, to: target, progress: progress)
                let item = try await client.item(id)
                if etag == nil || item.etag == nil || etag == item.etag || attempt == 3 {
                    return completionHandler(target, FileProviderItem(item), nil)
                }
            }
        }
    }

    // MARK: - Changes made on this Mac

    func createItem(basedOn itemTemplate: NSFileProviderItem, fields: NSFileProviderItemFields, contents url: URL?,
                    options: NSFileProviderCreateItemOptions = [], request: NSFileProviderRequest,
                    completionHandler: @escaping (NSFileProviderItem?, NSFileProviderItemFields, Bool, Error?) -> Void) -> Progress {
        let name = itemTemplate.filename
        let type = (itemTemplate.contentType ?? nil) ?? .data
        if Self.isIgnored(name) {
            completionHandler(nil, [], false, NSFileProviderError(.excludedFromSync))
            return Progress()
        }
        if type.conforms(to: .symbolicLink) || type.conforms(to: .aliasFile) {
            completionHandler(nil, [], false, NSError(domain: NSCocoaErrorDomain, code: NSFeatureUnsupportedError,
                                                      userInfo: [NSLocalizedDescriptionKey: "MatDrive speichert keine Verknüpfungen."]))
            return Progress()
        }
        let progress = Progress(totalUnitCount: 100)
        return run(progress, fail: { completionHandler(nil, [], false, $0) }) { [client] in
            let parentId = try itemTemplate.parentItemIdentifier.driveId()
            // a re-import after a reset: an item of that name may be there already (a folder, or a file of the same size) – take it
            if options.contains(.mayAlreadyExist), let existing = try await Self.find(name, in: parentId, client: client),
               existing.isFolder == type.conforms(to: .directory),
               existing.isFolder || existing.size == (itemTemplate.documentSize??.int64Value ?? -1) {
                return completionHandler(FileProviderItem(existing), [], false, nil)
            }
            let created: DriveItem
            if type.conforms(to: .directory) {
                created = try await client.createFolder(parentId: parentId, name: name)
            } else {
                guard let url else { throw NSFileProviderError(.noSuchItem) }
                created = try await client.createFile(parentId: parentId, name: name, contents: url, progress: progress)
            }
            // dates, tags etc. are the server's: nothing is left over for later
            completionHandler(FileProviderItem(created), [], false, nil)
        }
    }

    func modifyItem(_ item: NSFileProviderItem, baseVersion version: NSFileProviderItemVersion, changedFields: NSFileProviderItemFields,
                    contents newContents: URL?, options: NSFileProviderModifyItemOptions = [], request: NSFileProviderRequest,
                    completionHandler: @escaping (NSFileProviderItem?, NSFileProviderItemFields, Bool, Error?) -> Void) -> Progress {
        let progress = Progress(totalUnitCount: 100)
        return run(progress, fail: { completionHandler(nil, [], false, $0) }) { [client, log] in
            guard let id = try item.itemIdentifier.driveId() else { throw NSFileProviderError(.noSuchItem) }
            var current = try await client.item(id)

            if changedFields.contains(.parentItemIdentifier) {
                if item.parentItemIdentifier == .trashContainer {
                    // moved to the trash (Finder: "Move to Trash") = the server's trash
                    if !current.isTrashed { current = try await client.trash(id) }
                    return completionHandler(FileProviderItem(current), [], false, nil)
                }
                let parentId = try item.parentItemIdentifier.driveId()
                if current.isTrashed { current = try await client.restore(id) } // "Put Back"
                if current.parentId != parentId { current = try await client.move(id, to: parentId) }
            }
            if changedFields.contains(.filename), current.name != item.filename {
                current = try await client.rename(id, to: item.filename)
            }
            if changedFields.contains(.contents), let newContents, !current.isFolder {
                let base = (String(data: version.contentVersion, encoding: .utf8) ?? "").split(separator: "|", omittingEmptySubsequences: false)
                let baseSha = base.count > 1 ? String(base[1]) : ""
                do {
                    // the same ETag with other bytes: the server merged a save into the version this edit was based on – a conflict as well
                    if !baseSha.isEmpty, let sha = current.sha256, sha != baseSha, current.etag == base.first.map(String.init) {
                        throw DriveError.http(status: 412, body: DriveErrorBody(message: nil, field: nil, current: current))
                    }
                    current = try await client.saveVersion(id, ifMatch: FileProviderItem.etag(of: version), contents: newContents, progress: progress)
                } catch let error as DriveError where error.status == 412 {
                    // somebody saved in between: keep both – this Mac's version as a conflict copy next to it, the server's keeps the name
                    let copy = Self.conflictName(current.name, device: client.deviceName)
                    log.notice("conflict on \(id): uploading this Mac's version as \(copy, privacy: .public)")
                    _ = try await client.createFile(parentId: current.parentId, name: copy, contents: newContents, progress: progress)
                    var server = error.current
                    if server == nil { server = try await client.item(id) }
                    return completionHandler(FileProviderItem(server!), [], true, nil)
                }
            }
            completionHandler(FileProviderItem(current), [], false, nil)
        }
    }

    func deleteItem(identifier: NSFileProviderItemIdentifier, baseVersion version: NSFileProviderItemVersion,
                    options: NSFileProviderDeleteItemOptions = [], request: NSFileProviderRequest,
                    completionHandler: @escaping (Error?) -> Void) -> Progress {
        run(Progress(totalUnitCount: 1), fail: completionHandler) { [client] in
            guard let id = try identifier.driveId() else { throw NSFileProviderError(.noSuchItem) }
            do {
                // deleted on the Mac = into the server's trash; emptying the trash of the domain deletes for good
                if try await client.item(id).isTrashed {
                    try await client.deleteForever(id)
                } else {
                    _ = try await client.trash(id)
                }
            } catch let error as DriveError where error.status == 404 {
                // gone already
            }
            completionHandler(nil)
        }
    }

    // MARK: - Enumeration

    func enumerator(for containerItemIdentifier: NSFileProviderItemIdentifier, request: NSFileProviderRequest) throws -> NSFileProviderEnumerator {
        switch containerItemIdentifier {
        case .workingSet: return WorkingSetEnumerator(client: client, domain: domain.identifier)
        case .trashContainer: return EmptyEnumerator()
        default: return FolderEnumerator(parentId: try containerItemIdentifier.driveId(), client: client)
        }
    }

    // MARK: - Helpers

    /// Runs `work` as a task that `progress` can cancel; a thrown error goes to `fail` as a File Provider error.
    private func run(_ progress: Progress, fail: @escaping (Error) -> Void, _ work: @escaping () async throws -> Void) -> Progress {
        let task = Task {
            do {
                try await work()
            } catch {
                log.error("operation failed: \(String(describing: error), privacy: .public)")
                fail(fileProviderError(error))
            }
        }
        progress.cancellationHandler = { task.cancel() }
        return progress
    }

    /// An item of that name in the folder (paging through it), or nil.
    private static func find(_ name: String, in parentId: Int64?, client: DriveClient) async throws -> DriveItem? {
        var offset = 0
        while true {
            let page = try await client.list(parentId: parentId, offset: offset, limit: 500)
            if let hit = page.items.first(where: { $0.name.compare(name, options: [.caseInsensitive]) == .orderedSame }) { return hit }
            offset += page.items.count
            if page.items.isEmpty || offset >= page.total { return nil }
        }
    }

    /// "Offer.docx" → "Offer (Konflikt von Matthias’ Mac 2026-12-14 2015).docx" (as the Windows client names it).
    static func conflictName(_ name: String, device: String, date: Date = Date()) -> String {
        let formatter = DateFormatter()
        formatter.locale = Locale(identifier: "en_US_POSIX")
        formatter.dateFormat = "yyyy-MM-dd HHmm"
        let ext = (name as NSString).pathExtension
        let stem = ext.isEmpty || name.hasPrefix(".") && !name.dropFirst().contains(".") ? name : (name as NSString).deletingPathExtension
        let suffix = stem == name ? "" : "." + ext
        return "\(stem) (Konflikt von \(device) \(formatter.string(from: date)))\(suffix)"
    }
}
