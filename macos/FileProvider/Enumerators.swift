import FileProvider
import os

private let log = Logger(subsystem: "info.schmoldt.matdrive.desktop.fileprovider", category: "enumerate")

/// The items of one folder: `GET /items?parentId=&offset=&limit=`, one page per call. A replicated extension learns about changes through the working set;
/// asked for changes of a folder anyway, it answers "anchor expired" and the system lists the folder again.
final class FolderEnumerator: NSObject, NSFileProviderEnumerator {
    private static let pageSize = 500
    private let parentId: Int64?
    private let client: DriveClient

    init(parentId: Int64?, client: DriveClient) {
        self.parentId = parentId
        self.client = client
    }

    func invalidate() {}

    func enumerateItems(for observer: NSFileProviderEnumerationObserver, startingAt page: NSFileProviderPage) {
        // our own pages are "o:<offset>"; the system's initial pages (sorted by name/date) start at 0
        let text = String(data: page.rawValue, encoding: .utf8) ?? ""
        let offset = text.hasPrefix("o:") ? Int(text.dropFirst(2)) ?? 0 : 0
        Task {
            do {
                let listing = try await client.list(parentId: parentId, offset: offset, limit: Self.pageSize)
                observer.didEnumerate(listing.items.map(FileProviderItem.init))
                let next = offset + listing.items.count
                observer.finishEnumerating(upTo: listing.items.isEmpty || next >= listing.total ? nil : NSFileProviderPage(Data("o:\(next)".utf8)))
            } catch {
                log.error("listing \(self.parentId.map(String.init) ?? "root", privacy: .public) failed: \(String(describing: error), privacy: .public)")
                observer.finishEnumeratingWithError(fileProviderError(error))
            }
        }
    }

    func enumerateChanges(for observer: NSFileProviderChangeObserver, from anchor: NSFileProviderSyncAnchor) {
        observer.finishEnumeratingWithError(NSFileProviderError(.syncAnchorExpired))
    }

    func currentSyncAnchor(completionHandler: @escaping (NSFileProviderSyncAnchor?) -> Void) {
        completionHandler(NSFileProviderSyncAnchor(Data("folder".utf8)))
    }
}

/// The working set = the whole of My Drive through the change feed (docs/DESIGN.md, "Change feed"): the sync anchor is the feed's cursor.
/// Listing it walks the feed from 0 (a full listing of the live tree); changes walk it from the anchor. A server without the feed (404) has an
/// empty working set without changes; folders are then listed again when the system asks.
final class WorkingSetEnumerator: NSObject, NSFileProviderEnumerator {
    private static let noFeed = "nofeed"
    private let client: DriveClient
    private let domain: NSFileProviderDomainIdentifier

    init(client: DriveClient, domain: NSFileProviderDomainIdentifier) {
        self.client = client
        self.domain = domain
    }

    func invalidate() {}

    /// The last cursor the extension read up to (per domain, in the extension's own defaults).
    private var storedCursor: String? {
        get { UserDefaults.standard.string(forKey: "cursor.\(domain.rawValue)") }
        set { UserDefaults.standard.set(newValue, forKey: "cursor.\(domain.rawValue)") }
    }

    func enumerateItems(for observer: NSFileProviderEnumerationObserver, startingAt page: NSFileProviderPage) {
        let text = String(data: page.rawValue, encoding: .utf8) ?? ""
        let cursor = text.hasPrefix("c:") ? String(text.dropFirst(2)) : "0"
        Task {
            do {
                let feed = try await client.changes(cursor: cursor)
                observer.didEnumerate(feed.changes.compactMap { $0.removed ? nil : $0.item.map(FileProviderItem.init) })
                if feed.hasMore {
                    observer.finishEnumerating(upTo: NSFileProviderPage(Data("c:\(feed.cursor)".utf8)))
                } else {
                    storedCursor = feed.cursor
                    observer.finishEnumerating(upTo: nil)
                }
            } catch DriveError.http(status: 404, _) {
                observer.finishEnumerating(upTo: nil)
            } catch {
                log.error("working set listing failed: \(String(describing: error), privacy: .public)")
                observer.finishEnumeratingWithError(fileProviderError(error))
            }
        }
    }

    func enumerateChanges(for observer: NSFileProviderChangeObserver, from anchor: NSFileProviderSyncAnchor) {
        let cursor = String(data: anchor.rawValue, encoding: .utf8) ?? "0"
        if cursor == Self.noFeed {
            return observer.finishEnumeratingChanges(upTo: anchor, moreComing: false)
        }
        Task {
            do {
                let feed = try await client.changes(cursor: cursor)
                if feed.reset {
                    // older than the tombstones: the system lists everything again and removes what it no longer sees
                    storedCursor = nil
                    return observer.finishEnumeratingWithError(NSFileProviderError(.syncAnchorExpired))
                }
                let updated = feed.changes.compactMap { $0.removed ? nil : $0.item.map(FileProviderItem.init) }
                let deleted = feed.changes.filter(\.removed).map { NSFileProviderItemIdentifier(String($0.id)) }
                if !updated.isEmpty { observer.didUpdate(updated) }
                if !deleted.isEmpty { observer.didDeleteItems(withIdentifiers: deleted) }
                storedCursor = feed.cursor
                log.info("changes from \(cursor, privacy: .public) to \(feed.cursor, privacy: .public): \(updated.count) updated, \(deleted.count) removed")
                observer.finishEnumeratingChanges(upTo: NSFileProviderSyncAnchor(Data(feed.cursor.utf8)), moreComing: feed.hasMore)
            } catch DriveError.http(status: 404, _) {
                observer.finishEnumeratingChanges(upTo: NSFileProviderSyncAnchor(Data(Self.noFeed.utf8)), moreComing: false)
            } catch {
                log.error("changes from \(cursor, privacy: .public) failed: \(String(describing: error), privacy: .public)")
                observer.finishEnumeratingWithError(fileProviderError(error))
            }
        }
    }

    /// The cursor last read up to; never newer than what the system has seen, so at worst changes come twice (they are applied idempotently).
    func currentSyncAnchor(completionHandler: @escaping (NSFileProviderSyncAnchor?) -> Void) {
        completionHandler(NSFileProviderSyncAnchor(Data((storedCursor ?? "0").utf8)))
    }
}

/// The trash container: empty. Items moved to the trash go to the server's trash; the feed reports them as removed afterwards.
final class EmptyEnumerator: NSObject, NSFileProviderEnumerator {
    func invalidate() {}

    func enumerateItems(for observer: NSFileProviderEnumerationObserver, startingAt page: NSFileProviderPage) {
        observer.finishEnumerating(upTo: nil)
    }

    func enumerateChanges(for observer: NSFileProviderChangeObserver, from anchor: NSFileProviderSyncAnchor) {
        observer.finishEnumeratingChanges(upTo: anchor, moreComing: false)
    }

    func currentSyncAnchor(completionHandler: @escaping (NSFileProviderSyncAnchor?) -> Void) {
        completionHandler(NSFileProviderSyncAnchor(Data("empty".utf8)))
    }
}
