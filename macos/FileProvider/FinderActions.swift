import AppKit
import FileProvider
import Foundation
import os

/// MatDrive's entries in Finder's context menu (`NSExtensionFileProviderActions` of the extension's Info.plist: Freigeben …, Link kopieren, Versionen …,
/// Im Browser öffnen). The work is the .NET app's (its dialogs, the clipboard, the browser), so an action only hands the request over – in two ways, because
/// the sandbox of the extension may refuse the first:
///  1. a request file `requests/<id>.json` in the app group container (`{ "id", "action", "itemId", "createdAt" }`, written atomically) – the running app
///     looks there every second (`FinderRequests` of the .NET app) and removes it;
///  2. `matdrive://<action>?id=<item>&request=<id>` opened with NSWorkspace – starts MatDrive or brings it forward, which then handles it at once and drops
///     the file of the same request.
/// Whichever arrives first wins; the request id keeps the other from acting twice (macos/README.md "Actions").
enum FinderAction: String, CaseIterable {
    case share = "share"
    case copyLink = "copy-link"
    case versions = "versions"
    case openWeb = "open-web"

    static let prefix = "info.schmoldt.matdrive.desktop.action."
    static let scheme = "matdrive"
    static let requestsFolder = "requests"

    init?(identifier: NSFileProviderExtensionActionIdentifier) {
        guard identifier.rawValue.hasPrefix(FinderAction.prefix) else { return nil }
        self.init(rawValue: String(identifier.rawValue.dropFirst(FinderAction.prefix.count)))
    }

    /// The identifier in Info.plist (`info.schmoldt.matdrive.desktop.action.share`).
    var identifier: NSFileProviderExtensionActionIdentifier { NSFileProviderExtensionActionIdentifier(FinderAction.prefix + rawValue) }

    /// `matdrive://share?id=12&request=…`
    func url(itemId: Int64, requestId: String) -> URL {
        var components = URLComponents()
        components.scheme = FinderAction.scheme
        components.host = rawValue
        components.queryItems = [URLQueryItem(name: "id", value: String(itemId)), URLQueryItem(name: "request", value: requestId)]
        return components.url!
    }

    /// The request file's JSON.
    func request(itemId: Int64, requestId: String, at date: Date) throws -> Data {
        let formatter = ISO8601DateFormatter()
        formatter.formatOptions = [.withInternetDateTime]
        let body: [String: String] = ["id": requestId, "action": rawValue, "itemId": String(itemId), "createdAt": formatter.string(from: date)]
        return try JSONSerialization.data(withJSONObject: body, options: [.sortedKeys])
    }

    /// Hands the action for `itemId` to the app: the request file into `container/requests/` (when there is a container), then `open` with the address.
    /// Answers the request id. Throws only when neither way could be tried.
    @discardableResult
    static func perform(_ action: FinderAction, itemId: Int64, container: URL?, now: Date = Date(), open: (URL) -> Bool) throws -> String {
        let requestId = UUID().uuidString.lowercased()
        var wrote = false
        if let container {
            let folder = container.appendingPathComponent(requestsFolder, isDirectory: true)
            try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
            try action.request(itemId: itemId, requestId: requestId, at: now).write(to: folder.appendingPathComponent("\(requestId).json"), options: [.atomic])
            wrote = true
        }

        let opened = open(action.url(itemId: itemId, requestId: requestId))
        if !wrote && !opened {
            throw NSError(domain: NSCocoaErrorDomain, code: NSFeatureUnsupportedError,
                          userInfo: [NSLocalizedDescriptionKey: "MatDrive ließ sich nicht erreichen – bitte MatDrive öffnen."])
        }
        return requestId
    }
}

extension FileProviderExtension: NSFileProviderCustomAction {
    func performAction(identifier actionIdentifier: NSFileProviderExtensionActionIdentifier,
                       onItemsWithIdentifiers itemIdentifiers: [NSFileProviderItemIdentifier],
                       completionHandler: @escaping (Error?) -> Void) -> Progress {
        let progress = Progress(totalUnitCount: 1)
        let log = Logger(subsystem: "info.schmoldt.matdrive.desktop.fileprovider", category: "actions")
        guard let action = FinderAction(identifier: actionIdentifier),
              let first = itemIdentifiers.first,
              let itemId = (try? first.driveId()) ?? nil
        else {
            completionHandler(NSError(domain: NSCocoaErrorDomain, code: NSFeatureUnsupportedError))
            return progress
        }

        do {
            let request = try FinderAction.perform(action, itemId: itemId, container: AppGroup.containerURL) { url in
                let opened = NSWorkspace.shared.open(url)
                log.info("action \(action.rawValue, privacy: .public) for \(itemId): address opened \(opened)")
                return opened
            }
            log.info("action \(action.rawValue, privacy: .public) for \(itemId): request \(request, privacy: .public)")
            completionHandler(nil)
        } catch {
            log.error("action \(action.rawValue, privacy: .public) failed: \(String(describing: error), privacy: .public)")
            completionHandler(error)
        }

        progress.completedUnitCount = 1
        return progress
    }
}
