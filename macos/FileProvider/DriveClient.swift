import Foundation
import FileProvider
import os

/// A failed call of the API: the HTTP status with the server's error body, or no account.
enum DriveError: Error {
    case http(status: Int, body: DriveErrorBody?)
    case notSignedIn(String)

    var status: Int? { if case let .http(status, _) = self { return status } else { return nil } }

    /// The item as it is now, sent with 409 and 412.
    var current: DriveItem? { if case let .http(_, body) = self { return body?.current } else { return nil } }
}

/// The HTTP calls of `/api/v1/drive` the extension needs (docs/DESIGN.md, "Servers"). The account is read again for every request, so a new token the
/// .NET app writes takes effect at once.
final class DriveClient {
    /// Up to this size a file goes in one request (`POST /files`, `PUT /content`); larger ones in pieces through `/uploads`.
    static let maxSimpleUpload: Int64 = 64 * 1024 * 1024
    static let chunkBytes = 8 * 1024 * 1024

    private let session: URLSession
    private let log = Logger(subsystem: "info.schmoldt.matdrive.desktop.fileprovider", category: "http")
    private let userAgent: String

    /// `account` is read for every request (tests pass their own).
    private let account: () -> Account?

    init(account: @escaping () -> Account? = Account.load) {
        self.account = account
        let config = URLSessionConfiguration.default
        config.timeoutIntervalForRequest = 60
        config.timeoutIntervalForResource = 24 * 60 * 60
        config.httpCookieAcceptPolicy = .never
        config.urlCache = nil
        session = URLSession(configuration: config)
        let version = Bundle.main.object(forInfoDictionaryKey: "CFBundleShortVersionString") as? String ?? "0"
        userAgent = "MatDrive/\(version) (macOS; FileProvider)"
    }

    /// The device name for conflict copies ("Name (Konflikt von <Mac> …)").
    var deviceName: String {
        if let name = self.account()?.deviceName, !name.isEmpty { return name }
        return Host.current().localizedName ?? ProcessInfo.processInfo.hostName
    }

    // MARK: - Reading

    func list(parentId: Int64?, offset: Int, limit: Int) async throws -> DriveListing {
        var query: [(String, String)] = [("offset", String(offset)), ("limit", String(limit))]
        if let parentId { query.append(("parentId", String(parentId))) }
        return try await json("GET", "/items", query: query)
    }

    func item(_ id: Int64) async throws -> DriveItem {
        try await json("GET", "/items/\(id)")
    }

    /// The feed from `cursor` (nil = from the start). Throws `DriveError.http(404)` on a server without the feed.
    func changes(cursor: String?, limit: Int = 500) async throws -> DriveChanges {
        var query = [("limit", String(limit))]
        if let cursor { query.append(("cursor", cursor)) }
        return try await json("GET", "/changes", query: query)
    }

    /// Downloads the current version to `destination`; answers the ETag of the bytes.
    func download(_ id: Int64, to destination: URL, progress: Progress) async throws -> String? {
        let request = try makeRequest("GET", "/items/\(id)/content")
        let response = try await send(request, body: .none, downloadTo: destination, progress: progress)
        return response.headers.value(forHTTPHeaderField: "ETag")
    }

    // MARK: - Writing

    func createFolder(parentId: Int64?, name: String) async throws -> DriveItem {
        try await json("POST", "/folders", body: ["parentId": parentId.map { $0 as Any } ?? NSNull(), "name": name])
    }

    /// A new file; a taken name gets a free one from the server ("Offer (2).docx").
    func createFile(parentId: Int64?, name: String, contents: URL, progress: Progress) async throws -> DriveItem {
        let size = try fileSize(contents)
        if size > Self.maxSimpleUpload {
            return try await chunkedUpload(contents, size: size, start: ["size": size, "parentId": parentId.map { $0 as Any } ?? NSNull(),
                                                                         "name": name, "onConflict": "Rename"], progress: progress)
        }
        var query = [("name", name), ("onConflict", "rename")]
        if let parentId { query.append(("parentId", String(parentId))) }
        var request = try makeRequest("POST", "/files", query: query)
        request.setValue("application/octet-stream", forHTTPHeaderField: "Content-Type")
        return try decode(try await send(request, body: .file(contents), progress: progress))
    }

    /// A new version of a file; `ifMatch` is the ETag it was based on (412 when somebody saved in between).
    func saveVersion(_ id: Int64, ifMatch: String, contents: URL, progress: Progress) async throws -> DriveItem {
        let size = try fileSize(contents)
        if size > Self.maxSimpleUpload {
            return try await chunkedUpload(contents, size: size, start: ["size": size, "itemId": id, "ifMatch": ifMatch], progress: progress)
        }
        var request = try makeRequest("PUT", "/items/\(id)/content")
        request.setValue(ifMatch, forHTTPHeaderField: "If-Match")
        request.setValue("application/octet-stream", forHTTPHeaderField: "Content-Type")
        return try decode(try await send(request, body: .file(contents), progress: progress))
    }

    func rename(_ id: Int64, to name: String) async throws -> DriveItem {
        try await json("POST", "/items/\(id)/rename", body: ["name": name])
    }

    func move(_ id: Int64, to parentId: Int64?) async throws -> DriveItem {
        try await json("POST", "/items/\(id)/move", body: ["parentId": parentId.map { $0 as Any } ?? NSNull()])
    }

    func trash(_ id: Int64) async throws -> DriveItem {
        try await json("POST", "/items/\(id)/trash")
    }

    func restore(_ id: Int64) async throws -> DriveItem {
        try await json("POST", "/items/\(id)/restore")
    }

    /// Deletes an item of the trash for good (the server refuses items outside the trash with 409).
    func deleteForever(_ id: Int64) async throws {
        _ = try await send(try makeRequest("DELETE", "/items/\(id)"), body: .none)
    }

    /// `/uploads`: start, 8 MB pieces, finish; the upload is cancelled on the server when a piece fails.
    private func chunkedUpload(_ file: URL, size: Int64, start: [String: Any], progress: Progress) async throws -> DriveItem {
        let state: DriveUploadState = try await json("POST", "/uploads", body: start)
        let chunk = min(state.chunkBytes ?? Self.chunkBytes, 16 * 1024 * 1024)
        progress.totalUnitCount = max(size, 1)
        do {
            let handle = try FileHandle(forReadingFrom: file)
            defer { try? handle.close() }
            var offset: Int64 = 0
            while offset < size {
                try Task.checkCancellation()
                try handle.seek(toOffset: UInt64(offset))
                let piece = try handle.read(upToCount: chunk) ?? Data()
                if piece.isEmpty { break }
                var request = try makeRequest("PUT", "/uploads/\(state.id)/chunk", query: [("offset", String(offset))])
                request.setValue("application/octet-stream", forHTTPHeaderField: "Content-Type")
                let pieceProgress = Progress(totalUnitCount: Int64(piece.count))
                progress.addChild(pieceProgress, withPendingUnitCount: Int64(piece.count))
                _ = try await send(request, body: .data(piece), progress: pieceProgress)
                offset += Int64(piece.count)
            }
            return try await json("POST", "/uploads/\(state.id)/finish")
        } catch {
            _ = try? await send(try makeRequest("DELETE", "/uploads/\(state.id)"), body: .none)
            throw error
        }
    }

    // MARK: - Plumbing

    private enum Body {
        case none
        case data(Data)
        case file(URL)
    }

    private struct Response {
        var data: Data
        var headers: HTTPURLResponse
    }

    private func json<T: Decodable>(_ method: String, _ path: String, query: [(String, String)] = [], body: [String: Any]? = nil) async throws -> T {
        var request = try makeRequest(method, path, query: query)
        var payload = Body.none
        if let body {
            request.setValue("application/json", forHTTPHeaderField: "Content-Type")
            payload = .data(try JSONSerialization.data(withJSONObject: body))
        }
        return try decode(try await send(request, body: payload))
    }

    private func decode<T: Decodable>(_ response: Response) throws -> T {
        try JSONDecoder().decode(T.self, from: response.data)
    }

    /// A request to `<server>/api/v1/drive<path>` with the account's sign-in and the device headers.
    private func makeRequest(_ method: String, _ path: String, query: [(String, String)] = []) throws -> URLRequest {
        guard let account = self.account() else { throw DriveError.notSignedIn("no account.json in the app group container") }
        if let problem = account.problem { throw DriveError.notSignedIn(problem) }
        var text = account.server.trimmingCharacters(in: CharacterSet(charactersIn: "/")) + "/api/v1/drive" + path
        if !query.isEmpty {
            // encode everything but the unreserved characters ("+" in a name must not become a space)
            let allowed = CharacterSet(charactersIn: "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-._~")
            text += "?" + query.map { "\($0.0)=\($0.1.addingPercentEncoding(withAllowedCharacters: allowed) ?? "")" }.joined(separator: "&")
        }
        guard let url = URL(string: text) else { throw DriveError.notSignedIn("bad server address") }
        var request = URLRequest(url: url)
        request.httpMethod = method
        request.setValue(userAgent, forHTTPHeaderField: "User-Agent")
        request.setValue("matdrive", forHTTPHeaderField: "X-App")
        if let device = account.deviceName, !device.isEmpty { request.setValue(device, forHTTPHeaderField: "X-Device-Name") }
        if account.kind == Account.matcloud {
            request.setValue("Bearer \(account.token ?? "")", forHTTPHeaderField: "Authorization")
            request.setValue("1", forHTTPHeaderField: "X-MatCloud-Protocol")
        } else {
            let basic = Data("\(account.email ?? ""):\(account.appPassword ?? "")".utf8).base64EncodedString()
            request.setValue("Basic \(basic)", forHTTPHeaderField: "Authorization")
        }
        return request
    }

    /// Runs one request; its transfer is a child of `progress`. A status outside 2xx throws `DriveError.http` with the error body.
    private func send(_ request: URLRequest, body: Body, downloadTo destination: URL? = nil, progress: Progress? = nil) async throws -> Response {
        let started = Date()
        let holder = TaskHolder()
        let response: Response = try await withTaskCancellationHandler {
            try await withCheckedThrowingContinuation { (continuation: CheckedContinuation<Response, Error>) in
                @Sendable func finish(_ data: Data?, _ urlResponse: URLResponse?, _ error: Error?) {
                    if let error { return continuation.resume(throwing: error) }
                    guard let http = urlResponse as? HTTPURLResponse else { return continuation.resume(throwing: URLError(.badServerResponse)) }
                    continuation.resume(returning: Response(data: data ?? Data(), headers: http))
                }
                let task: URLSessionTask
                if let destination {
                    task = session.downloadTask(with: request) { location, urlResponse, error in
                        // the temporary file goes away when this returns: move it now (only a successful answer is content)
                        if let location, let http = urlResponse as? HTTPURLResponse {
                            if (200..<300).contains(http.statusCode) {
                                do {
                                    try? FileManager.default.removeItem(at: destination)
                                    try FileManager.default.moveItem(at: location, to: destination)
                                } catch { return finish(nil, urlResponse, error) }
                                return finish(nil, urlResponse, nil)
                            }
                            return finish(try? Data(contentsOf: location), urlResponse, nil)
                        }
                        finish(nil, urlResponse, error)
                    }
                } else {
                    switch body {
                    case .none: task = session.dataTask(with: request, completionHandler: finish)
                    case let .data(data): task = session.uploadTask(with: request, from: data, completionHandler: finish)
                    case let .file(url): task = session.uploadTask(with: request, fromFile: url, completionHandler: finish)
                    }
                }
                if let progress {
                    if progress.totalUnitCount <= 0 { progress.totalUnitCount = 100 }
                    progress.addChild(task.progress, withPendingUnitCount: progress.totalUnitCount - progress.completedUnitCount)
                }
                holder.set(task)
                task.resume()
            }
        } onCancel: {
            holder.cancel()
        }
        var status = response.headers.statusCode
        let isJSON = (response.headers.value(forHTTPHeaderField: "Content-Type") ?? "").contains("json")
        if [401, 403, 404, 405].contains(status), !isJSON {
            // not an answer of the API (that is always JSON) but the web app's page: a route this server does not have (an older one without /changes)
            status = 404
        }
        log.debug("\(request.httpMethod ?? "", privacy: .public) \(request.url?.path ?? "", privacy: .public) → \(status) in \(Date().timeIntervalSince(started), format: .fixed(precision: 2))s")
        guard (200..<300).contains(status) else {
            throw DriveError.http(status: status, body: try? JSONDecoder().decode(DriveErrorBody.self, from: response.data))
        }
        return response
    }

    private func fileSize(_ url: URL) throws -> Int64 {
        Int64(try url.resourceValues(forKeys: [.fileSizeKey]).fileSize ?? 0)
    }
}

/// The running URLSession task of a request, for cancelling it from another thread.
private final class TaskHolder: @unchecked Sendable {
    private let lock = NSLock()
    private var task: URLSessionTask?
    private var cancelled = false

    func set(_ task: URLSessionTask) {
        lock.lock(); defer { lock.unlock() }
        self.task = task
        if cancelled { task.cancel() }
    }

    func cancel() {
        lock.lock(); defer { lock.unlock() }
        cancelled = true
        task?.cancel()
    }
}

/// The File Provider error for a failed call (docs/DESIGN.md): the system retries the retryable ones and shows the others.
func fileProviderError(_ error: Error) -> Error {
    switch error {
    case let drive as DriveError:
        switch drive {
        case .notSignedIn: return NSFileProviderError(.notAuthenticated)
        case let .http(status, body):
            switch status {
            case 401, 403: return NSFileProviderError(.notAuthenticated)
            case 404: return NSFileProviderError(.noSuchItem)
            case 409: return NSFileProviderError(.filenameCollision)
            case 507: return NSFileProviderError(.insufficientQuota)
            case 400, 413:
                return NSError(domain: NSCocoaErrorDomain, code: NSFileWriteInvalidFileNameError,
                               userInfo: [NSLocalizedDescriptionKey: body?.message ?? "MatDrive hat die Änderung abgelehnt (\(status))."])
            default: return NSFileProviderError(.serverUnreachable) // 5xx, 429, 412 left over: try again later
            }
        }
    case is URLError:
        if (error as? URLError)?.code == .cancelled { return NSError(domain: NSCocoaErrorDomain, code: NSUserCancelledError) }
        return NSFileProviderError(.serverUnreachable)
    case is CancellationError:
        return NSError(domain: NSCocoaErrorDomain, code: NSUserCancelledError)
    default:
        return error
    }
}
