import Foundation

/// A file or folder of `/api/v1/drive` (MatDrive's `AppItem` = MatCloud's `DriveItem`). Decoding is lenient where the two hosts may differ:
/// `kind` as "Folder"/"folder"/1, the ETag as `eTag` (System.Text.Json's camelCase of "ETag") or `etag`.
struct DriveItem: Decodable {
    var id: Int64
    var parentId: Int64?
    var isFolder: Bool
    var name: String
    var size: Int64
    var etag: String?
    var sha256: String?
    var createdAt: Date?
    var modifiedAt: Date?
    var isTrashed: Bool

    private enum Keys: String, CodingKey {
        case id, parentId, kind, name, size, eTag, etag, ETag, sha256, createdAt, modifiedAt, isTrashed
    }

    init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: Keys.self)
        id = try c.decode(Int64.self, forKey: .id)
        parentId = try c.decodeIfPresent(Int64.self, forKey: .parentId)
        if let text = try? c.decode(String.self, forKey: .kind) {
            isFolder = text.lowercased() == "folder"
        } else {
            isFolder = (try? c.decode(Int.self, forKey: .kind)) == 1
        }
        name = try c.decode(String.self, forKey: .name)
        size = try c.decodeIfPresent(Int64.self, forKey: .size) ?? 0
        etag = try c.decodeIfPresent(String.self, forKey: .eTag)
            ?? c.decodeIfPresent(String.self, forKey: .etag)
            ?? c.decodeIfPresent(String.self, forKey: .ETag)
        sha256 = try c.decodeIfPresent(String.self, forKey: .sha256)
        createdAt = DriveDate.parse(try c.decodeIfPresent(String.self, forKey: .createdAt))
        modifiedAt = DriveDate.parse(try c.decodeIfPresent(String.self, forKey: .modifiedAt))
        isTrashed = try c.decodeIfPresent(Bool.self, forKey: .isTrashed) ?? false
    }
}

/// `GET /items` (a folder) and `GET /trash` (a page): only the items and the paging matter here.
struct DriveListing: Decodable {
    var items: [DriveItem]
    var total: Int
    var offset: Int
}

/// `GET /changes`: the feed of the person's drive (docs/DESIGN.md, "Change feed").
struct DriveChanges: Decodable {
    struct Change: Decodable {
        var id: Int64
        var removed: Bool
        var item: DriveItem?
    }

    var cursor: String
    var hasMore: Bool
    var reset: Bool
    var changes: [Change]

    private enum Keys: String, CodingKey { case cursor, hasMore, reset, changes }

    init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: Keys.self)
        // the cursor is a string; tolerate a number
        if let text = try? c.decode(String.self, forKey: .cursor) {
            cursor = text
        } else {
            cursor = String(try c.decode(Int64.self, forKey: .cursor))
        }
        hasMore = try c.decodeIfPresent(Bool.self, forKey: .hasMore) ?? false
        reset = try c.decodeIfPresent(Bool.self, forKey: .reset) ?? false
        changes = try c.decodeIfPresent([Change].self, forKey: .changes) ?? []
    }
}

/// `POST /uploads` and its pieces.
struct DriveUploadState: Decodable {
    var id: String
    var chunkBytes: Int?
}

/// The body of an error: `{ "message", "field", "current" }` (409 and 412 carry the item as it is now).
struct DriveErrorBody: Decodable {
    var message: String?
    var field: String?
    var current: DriveItem?
}

/// The server's dates: ISO 8601 with an offset and up to 7 fractional digits (.NET's DateTimeOffset), which ISO8601DateFormatter does not take.
enum DriveDate {
    private static let formatter: ISO8601DateFormatter = {
        let f = ISO8601DateFormatter()
        f.formatOptions = [.withInternetDateTime]
        return f
    }()

    static func parse(_ text: String?) -> Date? {
        guard var text else { return nil }
        var fraction = 0.0
        // cut the fraction off ("…:56.1234567+01:00" → "…:56+01:00") and add it back as seconds
        if let dot = text.firstIndex(of: "."), let end = text[dot...].firstIndex(where: { $0 == "Z" || $0 == "+" || $0 == "-" }) {
            fraction = Double("0" + text[dot..<end]) ?? 0
            text.removeSubrange(dot..<end)
        }
        return formatter.date(from: text).map { $0.addingTimeInterval(fraction) }
    }
}
