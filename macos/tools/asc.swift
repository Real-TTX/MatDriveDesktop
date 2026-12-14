// A tiny App Store Connect API client for scripts/release-macos.sh (no dependencies): signs the JWT with the team key and sends one request.
//
//   swift macos/tools/asc.swift GET  '/v1/certificates?filter[certificateType]=DEVELOPER_ID_APPLICATION'
//   swift macos/tools/asc.swift POST /v1/certificates body.json
//
// The key comes from ~/.appstoreconnect (matmobile.env: ASC_KEY_ID, ASC_ISSUER_ID; private_keys/AuthKey_<id>.p8) or the environment
// (ASC_KEY_ID, ASC_ISSUER_ID, ASC_KEY_PATH). Prints the response body; exit code 0 for 2xx, else 1. Never prints the key or the token.
import CryptoKit
import Foundation

func die(_ message: String) -> Never {
    FileHandle.standardError.write(Data("asc: \(message)\n".utf8))
    exit(1)
}

func base64url(_ data: Data) -> String {
    data.base64EncodedString().replacingOccurrences(of: "+", with: "-").replacingOccurrences(of: "/", with: "_").replacingOccurrences(of: "=", with: "")
}

let home = FileManager.default.homeDirectoryForCurrentUser.appendingPathComponent(".appstoreconnect")
var env = ProcessInfo.processInfo.environment
if let text = try? String(contentsOf: home.appendingPathComponent("matmobile.env"), encoding: .utf8) {
    for line in text.split(separator: "\n") where line.contains("=") && !line.hasPrefix("#") {
        let parts = line.split(separator: "=", maxSplits: 1).map { $0.trimmingCharacters(in: CharacterSet(charactersIn: " \"'")) }
        if env[parts[0]] == nil { env[parts[0]] = parts[1] }
    }
}
guard let keyId = env["ASC_KEY_ID"], let issuer = env["ASC_ISSUER_ID"] else { die("ASC_KEY_ID and ASC_ISSUER_ID are needed") }
let keyPath = env["ASC_KEY_PATH"] ?? home.appendingPathComponent("private_keys/AuthKey_\(keyId).p8").path
guard let pem = try? String(contentsOfFile: keyPath, encoding: .utf8), let key = try? P256.Signing.PrivateKey(pemRepresentation: pem) else {
    die("cannot read the key \(keyPath)")
}

let args = CommandLine.arguments.dropFirst().map { $0 }
guard args.count >= 2 else { die("usage: asc.swift GET|POST|DELETE <path> [body.json]") }

let now = Int(Date().timeIntervalSince1970)
let header = base64url(try! JSONSerialization.data(withJSONObject: ["alg": "ES256", "kid": keyId, "typ": "JWT"]))
let claims = base64url(try! JSONSerialization.data(withJSONObject: ["iss": issuer, "iat": now, "exp": now + 600, "aud": "appstoreconnect-v1"]))
let signature = try! key.signature(for: Data("\(header).\(claims)".utf8))
let token = "\(header).\(claims).\(base64url(signature.rawRepresentation))"

var request = URLRequest(url: URL(string: "https://api.appstoreconnect.apple.com" + args[1])!)
request.httpMethod = args[0]
request.setValue("Bearer \(token)", forHTTPHeaderField: "Authorization")
if args.count > 2 {
    request.setValue("application/json", forHTTPHeaderField: "Content-Type")
    guard let body = FileManager.default.contents(atPath: args[2]) else { die("cannot read \(args[2])") }
    request.httpBody = body
}

let done = DispatchSemaphore(value: 0)
var status = 0
URLSession.shared.dataTask(with: request) { data, response, error in
    if let error { FileHandle.standardError.write(Data("asc: \(error.localizedDescription)\n".utf8)) }
    status = (response as? HTTPURLResponse)?.statusCode ?? 0
    FileHandle.standardOutput.write(data ?? Data())
    done.signal()
}.resume()
done.wait()
FileHandle.standardError.write(Data("asc: HTTP \(status)\n".utf8))
exit((200..<300).contains(status) ? 0 : 1)
