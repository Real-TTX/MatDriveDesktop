import FileProvider
import UniformTypeIdentifiers
import XCTest

/// The extension's code without fileproviderd: the pure parts always, the HTTP parts against a throwaway server when
/// MATDRIVE_TEST_SERVER, MATDRIVE_TEST_EMAIL and MATDRIVE_TEST_PASSWORD are set (xcodebuild: TEST_RUNNER_MATDRIVE_TEST_SERVER=… etc.).
/// Never point them at a production server: the tests create, change and delete files.
final class FileProviderTests: XCTestCase {
    func testConflictName() {
        let date = DateFormatter()
        date.locale = Locale(identifier: "en_US_POSIX")
        date.dateFormat = "yyyy-MM-dd HH:mm"
        let at = date.date(from: "2026-12-14 20:15")!
        XCTAssertEqual(FileProviderExtension.conflictName("Offer.docx", device: "Mac", date: at), "Offer (Konflikt von Mac 2026-12-14 2015).docx")
        XCTAssertEqual(FileProviderExtension.conflictName("README", device: "Mac", date: at), "README (Konflikt von Mac 2026-12-14 2015)")
        XCTAssertEqual(FileProviderExtension.conflictName(".env", device: "Mac", date: at), ".env (Konflikt von Mac 2026-12-14 2015)")
        XCTAssertEqual(FileProviderExtension.conflictName("a.tar.gz", device: "Mac", date: at), "a.tar (Konflikt von Mac 2026-12-14 2015).gz")
    }

    func testFinderActionsWriteARequestAndOpenTheAddress() throws {
        XCTAssertEqual(FinderAction(identifier: NSFileProviderExtensionActionIdentifier("info.schmoldt.matdrive.desktop.action.versions")), .versions)
        XCTAssertNil(FinderAction(identifier: NSFileProviderExtensionActionIdentifier("com.example.other.share")))
        for action in FinderAction.allCases {
            XCTAssertEqual(FinderAction(identifier: action.identifier), action)
        }

        let container = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString, isDirectory: true)
        defer { try? FileManager.default.removeItem(at: container) }
        var opened: URL?
        let at = ISO8601DateFormatter().date(from: "2026-12-15T10:00:00Z")!
        let request = try FinderAction.perform(.copyLink, itemId: 12, container: container, now: at) { opened = $0; return false }
        XCTAssertEqual(opened?.absoluteString, "matdrive://copy-link?id=12&request=\(request)")
        let file = container.appendingPathComponent("requests/\(request).json")
        let json = try JSONSerialization.jsonObject(with: Data(contentsOf: file)) as? [String: String]
        XCTAssertEqual(json, ["id": request, "action": "copy-link", "itemId": "12", "createdAt": "2026-12-15T10:00:00Z"])

        // no container and the address refused: the action says so
        XCTAssertThrowsError(try FinderAction.perform(.share, itemId: 1, container: nil) { _ in false })
        XCTAssertNoThrow(try FinderAction.perform(.share, itemId: 1, container: nil) { _ in true })
    }

    func testDatesWithSevenFractionDigits() {
        let date = DriveDate.parse("2026-12-14T19:29:00.1234567+00:00")!
        XCTAssertEqual(date.timeIntervalSince1970, DriveDate.parse("2026-12-14T19:29:00Z")!.timeIntervalSince1970 + 0.1234567, accuracy: 0.0001)
        XCTAssertNotNil(DriveDate.parse("2026-12-14T19:29:00+01:00"))
    }

    func testItemDecodingAndVersion() throws {
        let json = #"{"id":12,"parentId":null,"kind":"File","name":"a.txt","size":3,"eTag":"\"77\"","sha256":"abc","createdAt":"2026-12-14T19:29:00.1+00:00","modifiedAt":"2026-12-14T19:29:00+00:00"}"#
        let item = FileProviderItem(try JSONDecoder().decode(DriveItem.self, from: Data(json.utf8)))
        XCTAssertEqual(item.itemIdentifier.rawValue, "12")
        XCTAssertEqual(item.parentItemIdentifier, .rootContainer)
        XCTAssertEqual(item.contentType, .plainText)
        XCTAssertEqual(String(data: item.itemVersion.contentVersion, encoding: .utf8), "\"77\"|abc|3")
        XCTAssertEqual(FileProviderItem.etag(of: item.itemVersion), "\"77\"")
        XCTAssertEqual(FileProviderItem.etag(of: NSFileProviderItemVersion()), "*")
        XCTAssertTrue(item.capabilities.contains(.allowsWriting))
        let folder = try JSONDecoder().decode(DriveItem.self, from: Data(#"{"id":13,"parentId":12,"kind":1,"name":"Report.pages","isTrashed":true}"#.utf8))
        XCTAssertTrue(folder.isFolder)
        XCTAssertEqual(FileProviderItem(folder).parentItemIdentifier, .trashContainer)
    }

    // MARK: - Against a server

    private var account: Account!
    private var ext: FileProviderExtension!
    private var client: DriveClient!
    private let request = NSFileProviderRequest()

    private func live() throws {
        UserDefaults.standard.removeObject(forKey: "cursor.test")
        let env = ProcessInfo.processInfo.environment
        guard let server = env["MATDRIVE_TEST_SERVER"], let email = env["MATDRIVE_TEST_EMAIL"], let password = env["MATDRIVE_TEST_PASSWORD"] else {
            throw XCTSkip("MATDRIVE_TEST_SERVER/EMAIL/PASSWORD are not set")
        }
        let account = Account(server: server, kind: Account.matdrive, token: nil, email: email, appPassword: password, deviceName: "FP-TEST")
        self.account = account
        client = DriveClient(account: { account })
        ext = FileProviderExtension(domain: NSFileProviderDomain(identifier: NSFileProviderDomainIdentifier("test"), displayName: "Test"), client: client)
    }

    private func temp(_ text: String) throws -> URL {
        let url = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        try Data(text.utf8).write(to: url)
        return url
    }

    private func create(_ name: String, in parent: NSFileProviderItemIdentifier, contents: URL?, folder: Bool) async throws -> FileProviderItem {
        let template = Template(name: name, parent: parent, type: folder ? .folder : (UTType(filenameExtension: (name as NSString).pathExtension) ?? .data))
        return try await withCheckedThrowingContinuation { done in
            _ = ext.createItem(basedOn: template, fields: [.filename, .contents], contents: contents, request: request) { item, _, _, error in
                if let item = item as? FileProviderItem { done.resume(returning: item) } else { done.resume(throwing: error ?? URLError(.unknown)) }
            }
        }
    }

    private func modify(_ item: FileProviderItem, base: NSFileProviderItemVersion, fields: NSFileProviderItemFields,
                        contents: URL? = nil, name: String? = nil, parent: NSFileProviderItemIdentifier? = nil) async throws -> (FileProviderItem, Bool) {
        let changed = Template(name: name ?? item.filename, parent: parent ?? item.parentItemIdentifier, type: .data, id: item.itemIdentifier)
        return try await withCheckedThrowingContinuation { done in
            _ = ext.modifyItem(changed, baseVersion: base, changedFields: fields, contents: contents, request: request) { item, _, fetch, error in
                if let item = item as? FileProviderItem { done.resume(returning: (item, fetch)) } else { done.resume(throwing: error ?? URLError(.unknown)) }
            }
        }
    }

    private func fetch(_ id: NSFileProviderItemIdentifier) async throws -> (URL, FileProviderItem) {
        try await withCheckedThrowingContinuation { done in
            _ = ext.fetchContents(for: id, version: nil, request: request) { url, item, error in
                if let url, let item = item as? FileProviderItem { done.resume(returning: (url, item)) } else { done.resume(throwing: error ?? URLError(.unknown)) }
            }
        }
    }

    private func delete(_ id: NSFileProviderItemIdentifier) async throws {
        try await withCheckedThrowingContinuation { (done: CheckedContinuation<Void, Error>) in
            _ = ext.deleteItem(identifier: id, baseVersion: NSFileProviderItemVersion(), request: request) { error in
                if let error { done.resume(throwing: error) } else { done.resume() }
            }
        }
    }

    private func list(_ id: NSFileProviderItemIdentifier) async throws -> [NSFileProviderItem] {
        let observer = Observer()
        let enumerator = try ext.enumerator(for: id, request: request)
        var page = NSFileProviderPage.initialPageSortedByName as NSFileProviderPage
        while true {
            let next = try await observer.page(enumerator, page)
            guard let next else { return observer.items }
            page = next
        }
    }

    func testLiveRoundTrip() async throws {
        try live()
        let top = try await create("fp-test-\(UUID().uuidString.prefix(8))", in: .rootContainer, contents: nil, folder: true)

        // create (a "+" in the name must survive the query string) and list
        let file = try await create("a+b.txt", in: top.itemIdentifier, contents: try temp("one"), folder: false)
        XCTAssertEqual(file.filename, "a+b.txt")
        XCTAssertEqual(file.parentItemIdentifier, top.itemIdentifier)
        let listed = try await list(top.itemIdentifier).map(\.filename)
        XCTAssertEqual(listed, ["a+b.txt"])
        let rootNames = try await list(.rootContainer).map(\.filename)
        XCTAssertTrue(rootNames.contains(top.filename))

        // fetch
        let (url, fetched) = try await fetch(file.itemIdentifier)
        XCTAssertEqual(try String(contentsOf: url, encoding: .utf8), "one")
        XCTAssertEqual(fetched.itemVersion.contentVersion, file.itemVersion.contentVersion)

        // save a new version on the base it was read
        let (saved, refetch) = try await modify(file, base: file.itemVersion, fields: .contents, contents: try temp("two"))
        XCTAssertFalse(refetch)
        XCTAssertNotEqual(saved.itemVersion.contentVersion, file.itemVersion.contentVersion)

        // save again on the old base: 412 → a conflict copy with this Mac's bytes, the server's version keeps the name
        let (kept, mustFetch) = try await modify(file, base: file.itemVersion, fields: .contents, contents: try temp("three"))
        XCTAssertTrue(mustFetch)
        XCTAssertEqual(kept.itemVersion.contentVersion, saved.itemVersion.contentVersion)
        let names = try await list(top.itemIdentifier).map(\.filename).sorted()
        XCTAssertEqual(names.count, 2)
        XCTAssertTrue(names.contains { $0.hasPrefix("a+b (Konflikt von FP-TEST ") && $0.hasSuffix(").txt") }, "\(names)")

        // rename, then a subfolder and a move into it
        let (renamed, _) = try await modify(saved, base: saved.itemVersion, fields: .filename, name: "c.txt")
        XCTAssertEqual(renamed.filename, "c.txt")
        let sub = try await create("sub", in: top.itemIdentifier, contents: nil, folder: true)
        let (moved, _) = try await modify(renamed, base: renamed.itemVersion, fields: .parentItemIdentifier, parent: sub.itemIdentifier)
        XCTAssertEqual(moved.parentItemIdentifier, sub.itemIdentifier)

        // trash and put back, delete = trash, delete in the trash = gone
        let (trashed, _) = try await modify(moved, base: moved.itemVersion, fields: .parentItemIdentifier, parent: .trashContainer)
        XCTAssertEqual(trashed.parentItemIdentifier, .trashContainer)
        let (back, _) = try await modify(trashed, base: trashed.itemVersion, fields: .parentItemIdentifier, parent: sub.itemIdentifier)
        XCTAssertEqual(back.parentItemIdentifier, sub.itemIdentifier)
        try await delete(back.itemIdentifier)
        try await delete(back.itemIdentifier)
        let left = try await list(sub.itemIdentifier)
        XCTAssertEqual(left.count, 0)

        // the working set = the feed: everything created above is in its listing; changes after an anchor show what came later
        let hasFeed = (try? await client.changes(cursor: "0", limit: 1)) != nil
        let workingSet = try ext.enumerator(for: .workingSet, request: request)
        let observer = Observer()
        var page = NSFileProviderPage.initialPageSortedByName as NSFileProviderPage
        while let next = try await observer.page(workingSet, page) { page = next }
        let anchor = await withCheckedContinuation { done in workingSet.currentSyncAnchor?{ done.resume(returning: $0) } }!
        let later = try await create("later.txt", in: top.itemIdentifier, contents: try temp("x"), folder: false)
        try await delete(later.itemIdentifier)
        let changes = ChangeObserver()
        try await changes.run(workingSet, from: anchor)
        print("working set: feed \(hasFeed), \(observer.items.count) items, anchor \(String(data: anchor.rawValue, encoding: .utf8) ?? "?"), changes \(changes.updated.count) updated / \(changes.deleted.count) removed")
        if hasFeed {
            let listed = Set(observer.items.map(\.itemIdentifier))
            XCTAssertTrue(listed.contains(top.itemIdentifier) && listed.contains(sub.itemIdentifier))
            XCTAssertFalse(listed.contains(file.itemIdentifier), "a deleted item is not in the listing")
            XCTAssertTrue(changes.deleted.contains(later.itemIdentifier), "the trashed file comes as removed")
            // an unknown, too old cursor → the system has to list again
            let expired = ChangeObserver()
            do {
                try await expired.run(workingSet, from: NSFileProviderSyncAnchor(Data("1:1".utf8)))
            } catch {
                print("old anchor: \(error)")
            }
        } else {
            XCTAssertTrue(observer.items.isEmpty)
        }
        try await delete(top.itemIdentifier)
    }

    func testLiveLargeUploadInPieces() async throws {
        try live()
        let top = try await create("fp-big-\(UUID().uuidString.prefix(8))", in: .rootContainer, contents: nil, folder: true)
        let big = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        var data = Data(count: 65 * 1024 * 1024 + 123)
        data[0] = 1; data[data.count - 1] = 2
        try data.write(to: big)
        let file = try await create("big.bin", in: top.itemIdentifier, contents: big, folder: false)
        XCTAssertEqual(file.documentSize?.int64Value, Int64(data.count))
        let (saved, _) = try await modify(file, base: file.itemVersion, fields: .contents, contents: big)
        XCTAssertNotEqual(saved.itemVersion.contentVersion, file.itemVersion.contentVersion)
        let (url, _) = try await fetch(file.itemIdentifier)
        XCTAssertEqual(try Data(contentsOf: url), data)
        try await delete(top.itemIdentifier)
    }
}

/// An item as the system hands it to createItem/modifyItem.
private final class Template: NSObject, NSFileProviderItem {
    let itemIdentifier: NSFileProviderItemIdentifier
    let parentItemIdentifier: NSFileProviderItemIdentifier
    let filename: String
    let contentType: UTType

    init(name: String, parent: NSFileProviderItemIdentifier, type: UTType, id: NSFileProviderItemIdentifier = NSFileProviderItemIdentifier("new")) {
        filename = name
        parentItemIdentifier = parent
        contentType = type
        itemIdentifier = id
    }
}

private final class Observer: NSObject, NSFileProviderEnumerationObserver {
    var items: [NSFileProviderItem] = []
    private var done: CheckedContinuation<NSFileProviderPage?, Error>?

    func page(_ enumerator: NSFileProviderEnumerator, _ page: NSFileProviderPage) async throws -> NSFileProviderPage? {
        try await withCheckedThrowingContinuation { done = $0; enumerator.enumerateItems(for: self, startingAt: page) }
    }

    func didEnumerate(_ updatedItems: [NSFileProviderItemProtocol]) { items += updatedItems }
    func finishEnumerating(upTo nextPage: NSFileProviderPage?) { done?.resume(returning: nextPage) }
    func finishEnumeratingWithError(_ error: Error) { done?.resume(throwing: error) }
}

private final class ChangeObserver: NSObject, NSFileProviderChangeObserver {
    var updated: [NSFileProviderItem] = []
    var deleted: [NSFileProviderItemIdentifier] = []
    private var done: CheckedContinuation<(NSFileProviderSyncAnchor, Bool), Error>?

    func run(_ enumerator: NSFileProviderEnumerator, from anchor: NSFileProviderSyncAnchor) async throws {
        var anchor = anchor
        while true {
            let (next, more) = try await withCheckedThrowingContinuation { done = $0; enumerator.enumerateChanges?(for: self, from: anchor) }
            anchor = next
            if !more { return }
        }
    }

    func didUpdate(_ updatedItems: [NSFileProviderItemProtocol]) { updated += updatedItems }
    func didDeleteItems(withIdentifiers deletedItemIdentifiers: [NSFileProviderItemIdentifier]) { deleted += deletedItemIdentifiers }
    func finishEnumeratingChanges(upTo anchor: NSFileProviderSyncAnchor, moreComing: Bool) { done?.resume(returning: (anchor, moreComing)) }
    func finishEnumeratingWithError(_ error: Error) { done?.resume(throwing: error) }
}
