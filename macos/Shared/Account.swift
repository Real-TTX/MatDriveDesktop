import Foundation
import Security

/// The app group the extension, the helper and the .NET app share (`<TEAM_ID>.info.schmoldt.matdrive`), read from this process's own signature so
/// nothing hard-codes the team: whatever the binary was signed with is what the sandbox grants.
enum AppGroup {
    static let identifier: String? = {
        guard let task = SecTaskCreateFromSelf(nil),
              let value = SecTaskCopyValueForEntitlement(task, "com.apple.security.application-groups" as CFString, nil) as? [String]
        else { return nil }
        return value.first { $0.hasSuffix(".info.schmoldt.matdrive") } ?? value.first
    }()

    /// `~/Library/Group Containers/<group>/` (the system creates it on first use).
    static var containerURL: URL? {
        guard let identifier else { return nil }
        if let url = FileManager.default.containerURL(forSecurityApplicationGroupIdentifier: identifier) { return url }
        // unsandboxed fallback (the helper): the path is fixed by the system
        return FileManager.default.homeDirectoryForCurrentUser
            .appendingPathComponent("Library/Group Containers/\(identifier)", isDirectory: true)
    }

    static var accountURL: URL? { containerURL?.appendingPathComponent("account.json") }
}

/// The credentials the .NET app writes to `account.json` in the app group container (mode 0600). Exactly one of the two sign-ins is set:
/// `kind == "matcloud"` → `token` (a MatCloud device token, sent as `Authorization: Bearer`), `kind == "matdrive"` → `email` + `appPassword` (HTTP Basic).
struct Account: Codable, Equatable {
    var server: String
    var kind: String
    var token: String?
    var email: String?
    var appPassword: String?
    var deviceName: String?

    static let matcloud = "matcloud"
    static let matdrive = "matdrive"

    /// Nil when the file is missing or unreadable (= not signed in).
    static func load() -> Account? {
        guard let url = AppGroup.accountURL, let data = try? Data(contentsOf: url) else { return nil }
        return try? JSONDecoder().decode(Account.self, from: data)
    }

    /// Why this account cannot be used, or nil when it can.
    var problem: String? {
        guard let url = URL(string: server), let scheme = url.scheme?.lowercased(), scheme == "https" || scheme == "http", url.host != nil else {
            return "server must be an http(s) address"
        }
        switch kind {
        case Account.matcloud:
            return (token ?? "").isEmpty ? "kind matcloud needs token" : nil
        case Account.matdrive:
            return (email ?? "").isEmpty || (appPassword ?? "").isEmpty ? "kind matdrive needs email and appPassword" : nil
        default:
            return "kind must be matcloud or matdrive"
        }
    }
}
