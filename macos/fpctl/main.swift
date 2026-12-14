// matdrive-fpctl – the helper MatDrive's .NET app calls to manage its File Provider domain (docs/DESIGN.md, "macOS: File Provider").
// It lives in MatDrive.app/Contents/MacOS next to the app, so the system finds the File Provider extension of that bundle.
//
//   matdrive-fpctl add-domain <id> <displayName>      add (or update) the domain; Finder shows it under "Orte"
//   matdrive-fpctl remove-domain <id> [--all]          remove it; by default changes not yet uploaded are kept ("preservedUrl")
//   matdrive-fpctl signal <id>                         the server changed: the system asks the extension for the working set's changes
//   matdrive-fpctl url <id>                            the folder the person sees (~/Library/CloudStorage/MatDrive-…)
//   matdrive-fpctl list                                all domains of MatDrive
//   matdrive-fpctl info                                the app group and where account.json goes
//   matdrive-fpctl set-account < account.json          writes account.json (mode 0600) after checking it
//   matdrive-fpctl clear-account                       removes account.json
//
// Every command prints one JSON object on stdout: {"ok":true,…} or {"ok":false,"error":"…"}.
// Exit codes: 0 done, 1 failed, 2 bad usage, 3 no such domain.
import FileProvider
import Foundation

enum ExitCode: Int32 {
    case ok = 0, failed = 1, usage = 2, notFound = 3
}

func emit(_ fields: [String: Any], _ code: ExitCode = .ok) -> Never {
    var object = fields
    object["ok"] = code == .ok
    let data = (try? JSONSerialization.data(withJSONObject: object, options: [.sortedKeys, .withoutEscapingSlashes])) ?? Data("{}".utf8)
    FileHandle.standardOutput.write(data + Data("\n".utf8))
    if code != .ok, let message = fields["error"] as? String {
        FileHandle.standardError.write(Data("matdrive-fpctl: \(message)\n".utf8))
    }
    exit(code.rawValue)
}

func fail(_ message: String, _ code: ExitCode = .failed) -> Never {
    emit(["error": message], code)
}

func describe(_ error: Error) -> String {
    let ns = error as NSError
    return "\(ns.localizedDescription) (\(ns.domain) \(ns.code))"
}

func domain(_ id: String) async -> NSFileProviderDomain {
    do {
        if let found = try await NSFileProviderManager.domains().first(where: { $0.identifier.rawValue == id }) { return found }
    } catch {
        fail("cannot read the domains: \(describe(error))")
    }
    fail("no domain \(id)", .notFound)
}

func manager(_ domain: NSFileProviderDomain) -> NSFileProviderManager {
    guard let manager = NSFileProviderManager(for: domain) else { fail("no manager for domain \(domain.identifier.rawValue)") }
    return manager
}

/// The folder of the domain; right after adding it the system may need a moment.
func userVisibleURL(_ domain: NSFileProviderDomain, attempts: Int) async -> URL? {
    for attempt in 1...attempts {
        if let url = try? await manager(domain).getUserVisibleURL(for: .rootContainer) { return url }
        if attempt < attempts { try? await Task.sleep(nanoseconds: 500_000_000) }
    }
    return nil
}

func describe(_ domain: NSFileProviderDomain) -> [String: Any] {
    var fields: [String: Any] = ["id": domain.identifier.rawValue, "displayName": domain.displayName]
    if #available(macOS 13.0, *) {
        fields["userEnabled"] = domain.userEnabled
    }
    fields["disconnected"] = domain.isDisconnected
    return fields
}

let args = Array(CommandLine.arguments.dropFirst())
let usage = "usage: matdrive-fpctl add-domain <id> <displayName> | remove-domain <id> [--all] | signal <id> | url <id> | list | info | set-account | clear-account"

switch args.first {
case "add-domain":
    guard args.count == 3, !args[1].isEmpty, !args[2].isEmpty else { fail(usage, .usage) }
    let added = NSFileProviderDomain(identifier: NSFileProviderDomainIdentifier(args[1]), displayName: args[2])
    do {
        try await NSFileProviderManager.add(added)
    } catch {
        fail("cannot add the domain: \(describe(error))")
    }
    var fields = describe(added)
    if let url = await userVisibleURL(added, attempts: 10) { fields["url"] = url.path }
    emit(fields)

case "remove-domain":
    guard args.count == 2 || (args.count == 3 && args[2] == "--all") else { fail(usage, .usage) }
    let found = await domain(args[1])
    do {
        let preserved = try await NSFileProviderManager.remove(found, mode: args.count == 3 ? .removeAll : .preserveDirtyUserData)
        var fields: [String: Any] = ["id": args[1]]
        if let preserved { fields["preservedUrl"] = preserved.path }
        emit(fields)
    } catch {
        fail("cannot remove the domain: \(describe(error))")
    }

case "signal":
    guard args.count == 2 else { fail(usage, .usage) }
    let found = await domain(args[1])
    do {
        try await manager(found).signalEnumerator(for: .workingSet)
        emit(["id": args[1]])
    } catch {
        fail("cannot signal: \(describe(error))")
    }

case "url":
    guard args.count == 2 else { fail(usage, .usage) }
    let found = await domain(args[1])
    do {
        let url = try await manager(found).getUserVisibleURL(for: .rootContainer)
        emit(["id": args[1], "url": url.path])
    } catch {
        fail("cannot get the folder: \(describe(error))")
    }

case "list":
    guard args.count == 1 else { fail(usage, .usage) }
    do {
        var domains: [[String: Any]] = []
        for found in try await NSFileProviderManager.domains() {
            var fields = describe(found)
            if let url = await userVisibleURL(found, attempts: 1) { fields["url"] = url.path }
            domains.append(fields)
        }
        emit(["domains": domains])
    } catch {
        fail("cannot read the domains: \(describe(error))")
    }

case "info":
    guard let group = AppGroup.identifier, let container = AppGroup.containerURL, let account = AppGroup.accountURL else {
        fail("this binary is signed without the app group entitlement")
    }
    emit(["appGroup": group, "container": container.path, "accountFile": account.path,
          "signedIn": FileManager.default.fileExists(atPath: account.path)])

case "set-account":
    guard args.count == 1 else { fail(usage, .usage) }
    let input = FileHandle.standardInput.readDataToEndOfFile()
    guard let account = try? JSONDecoder().decode(Account.self, from: input) else { fail("stdin is not an account (server, kind, …)", .usage) }
    if let problem = account.problem { fail(problem, .usage) }
    guard let container = AppGroup.containerURL, let target = AppGroup.accountURL else { fail("this binary is signed without the app group entitlement") }
    do {
        try FileManager.default.createDirectory(at: container, withIntermediateDirectories: true)
        let encoder = JSONEncoder()
        encoder.outputFormatting = [.prettyPrinted, .sortedKeys]
        // written next to it with 0600 first, then moved over: the file is never readable by others, not even for a moment
        let temp = container.appendingPathComponent(".account.json.\(getpid())")
        FileManager.default.createFile(atPath: temp.path, contents: try encoder.encode(account), attributes: [.posixPermissions: 0o600])
        _ = try FileManager.default.replaceItemAt(target, withItemAt: temp)
        try FileManager.default.setAttributes([.posixPermissions: 0o600], ofItemAtPath: target.path)
        emit(["accountFile": target.path])
    } catch {
        fail("cannot write account.json: \(describe(error))")
    }

case "clear-account":
    guard let target = AppGroup.accountURL else { fail("this binary is signed without the app group entitlement") }
    try? FileManager.default.removeItem(at: target)
    emit(["accountFile": target.path])

case "--version", "version":
    emit(["version": (Bundle.main.object(forInfoDictionaryKey: "CFBundleShortVersionString") as? String) ?? "?"])

default:
    fail(usage, .usage)
}
