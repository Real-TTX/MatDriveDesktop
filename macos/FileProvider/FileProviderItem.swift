import FileProvider
import UniformTypeIdentifiers

extension NSFileProviderItemIdentifier {
    /// Drive ids are the identifiers ("4711"); the top of My Drive (parentId null) is the root container.
    init(driveId: Int64?) {
        self = driveId.map { NSFileProviderItemIdentifier(String($0)) } ?? .rootContainer
    }

    /// The drive id, nil for the root; throws `.noSuchItem` for the other system containers (trash, working set).
    func driveId() throws -> Int64? {
        if self == .rootContainer { return nil }
        guard let id = Int64(rawValue) else { throw NSFileProviderError(.noSuchItem) }
        return id
    }
}

/// An item of the drive as the system sees it.
final class FileProviderItem: NSObject, NSFileProviderItem {
    let drive: DriveItem

    init(_ drive: DriveItem) {
        self.drive = drive
    }

    var itemIdentifier: NSFileProviderItemIdentifier { NSFileProviderItemIdentifier(String(drive.id)) }

    var parentItemIdentifier: NSFileProviderItemIdentifier {
        drive.isTrashed ? .trashContainer : NSFileProviderItemIdentifier(driveId: drive.parentId)
    }

    var filename: String { drive.name }

    var contentType: UTType {
        let ext = (drive.name as NSString).pathExtension
        if drive.isFolder {
            // a bundle stored as a folder ("Report.pages", "Tool.app") shows as the package it is
            if !ext.isEmpty, let type = UTType(filenameExtension: ext), type.conforms(to: .package) { return type }
            return .folder
        }
        return UTType(filenameExtension: ext) ?? .data
    }

    var documentSize: NSNumber? { drive.isFolder ? nil : NSNumber(value: drive.size) }

    var creationDate: Date? { drive.createdAt }

    var contentModificationDate: Date? { drive.modifiedAt }

    /// Content = `<ETag>|<sha256>`: saves the server merges into one version (WebDAV, editors within minutes) keep the ETag but change the bytes, so the
    /// checksum is part of it; the part before "|" is the ETag for `If-Match` (`FileProviderItem.etag(of:)`).
    /// Metadata = content + name + parent + trash state, so a rename or move is a new metadata version.
    var itemVersion: NSFileProviderItemVersion {
        let content = drive.isFolder ? "folder" : "\(drive.etag ?? "")|\(drive.sha256 ?? "")|\(drive.size)"
        let metadata = "\(content)|\(drive.name)|\(drive.parentId.map(String.init) ?? "root")|\(drive.isTrashed)"
        return NSFileProviderItemVersion(contentVersion: Data(content.utf8), metadataVersion: Data(metadata.utf8))
    }

    /// The ETag inside a content version, for `If-Match`; `*` when there is none (overwrites – only for versions this extension did not make).
    static func etag(of version: NSFileProviderItemVersion) -> String {
        let text = String(data: version.contentVersion, encoding: .utf8) ?? ""
        let etag = String(text.prefix { $0 != "|" })
        return etag.hasPrefix("\"") ? etag : "*"
    }

    var capabilities: NSFileProviderItemCapabilities {
        if drive.isFolder {
            return [.allowsContentEnumerating, .allowsReading, .allowsAddingSubItems, .allowsRenaming, .allowsReparenting, .allowsTrashing, .allowsDeleting]
        }
        return [.allowsReading, .allowsWriting, .allowsRenaming, .allowsReparenting, .allowsTrashing, .allowsDeleting]
    }
}

/// The top of My Drive.
final class RootItem: NSObject, NSFileProviderItem {
    private let name: String

    init(displayName: String) {
        name = displayName
    }

    var itemIdentifier: NSFileProviderItemIdentifier { .rootContainer }
    var parentItemIdentifier: NSFileProviderItemIdentifier { .rootContainer }
    var filename: String { name }
    var contentType: UTType { .folder }
    var capabilities: NSFileProviderItemCapabilities { [.allowsContentEnumerating, .allowsReading, .allowsAddingSubItems] }
    var itemVersion: NSFileProviderItemVersion { NSFileProviderItemVersion(contentVersion: Data("root".utf8), metadataVersion: Data("root".utf8)) }
}

/// The trash of the domain: items moved there go to the server's trash (and come back with "Put Back").
final class TrashItem: NSObject, NSFileProviderItem {
    var itemIdentifier: NSFileProviderItemIdentifier { .trashContainer }
    var parentItemIdentifier: NSFileProviderItemIdentifier { .trashContainer }
    var filename: String { "Papierkorb" }
    var contentType: UTType { .folder }
    var capabilities: NSFileProviderItemCapabilities { [.allowsContentEnumerating, .allowsReading] }
    var itemVersion: NSFileProviderItemVersion { NSFileProviderItemVersion(contentVersion: Data("trash".utf8), metadataVersion: Data("trash".utf8)) }
}
