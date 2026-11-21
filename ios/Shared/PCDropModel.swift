import Foundation

enum PCDropConfig {
    static let port = 8765
}

/// What GET /hello answers. Without a valid token the PC only says who it is.
struct HelloInfo: Decodable {
    let app: String?
    let id: String?
    let name: String
    let version: String?
    let paired: Bool?
    let hosts: [String]?
    /// Whether this iPhone gets notifications from this PC (only told to paired phones).
    let notify: Bool?
}

struct FoundPC: Equatable {
    let id: String
    let name: String
    let host: String
    let hosts: [String]
    /// Set only when the PC accepted our token.
    let token: String?
    /// The PC notifies this iPhone (through Bark) when it queues something for it.
    var notify = false

    var paired: Bool { token != nil }
    var baseURL: URL { URL(string: "http://\(host):\(PCDropConfig.port)")! }
    var route: String { host.hasPrefix("100.") ? "Tailscale" : "Wi‑Fi" }
}

/// What this iPhone remembers once the PC approved it. Lives only on the phone.
struct Pairing: Codable {
    var pcID: String
    var name: String
    var token: String
    var hosts: [String]
}

enum PairingStore {
    private static let key = "pcdrop.pairing.v1"

    static func load() -> Pairing? {
        guard let data = UserDefaults.standard.data(forKey: key) else { return nil }
        return try? JSONDecoder().decode(Pairing.self, from: data)
    }

    static func save(_ pairing: Pairing) {
        if let data = try? JSONEncoder().encode(pairing) {
            UserDefaults.standard.set(data, forKey: key)
        }
    }

    /// Keeps the address list fresh: the PC reports its current Tailscale + LAN addresses.
    static func refresh(from pc: FoundPC) {
        guard pc.paired, var pairing = load(), pairing.pcID == pc.id else { return }
        var hosts = pc.hosts
        if !hosts.contains(pc.host) { hosts.insert(pc.host, at: 0) }
        pairing.hosts = hosts
        pairing.name = pc.name
        save(pairing)
    }
}

/// Addresses typed by hand ("100.x.y.z" or a Tailscale name), for finding the PC when the phone
/// isn't on the same Wi‑Fi. Stored only on the phone.
enum ManualHosts {
    private static let key = "pcdrop.manualHosts.v1"

    static var all: [String] {
        UserDefaults.standard.stringArray(forKey: key) ?? []
    }

    /// Returns false if it doesn't look like an address.
    @discardableResult
    static func add(_ text: String) -> Bool {
        let host = text.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
        let allowed = CharacterSet(charactersIn: "abcdefghijklmnopqrstuvwxyz0123456789.-")
        guard !host.isEmpty, host.unicodeScalars.allSatisfy({ allowed.contains($0) }),
              URL(string: "http://\(host):\(PCDropConfig.port)/hello") != nil else { return false }
        var list = all.filter { $0 != host }
        list.insert(host, at: 0)
        UserDefaults.standard.set(Array(list.prefix(5)), forKey: key)
        return true
    }
}

/// What the PC queued for this iPhone: files, or text/a link copied on the PC.
struct OutboxItem: Decodable, Equatable {
    let id: String
    let name: String
    let size: Int64
    let kind: String // photo | video | file | text | link
    /// Set for text and links: they go to the iPhone's clipboard, nothing is downloaded.
    let text: String?
}

struct OutboxBatch: Decodable {
    let batch: String?
    let from: String?
    let items: [OutboxItem]
}

struct SharedFile {
    enum Kind { case photo, video, other }

    let url: URL
    let name: String
    let kind: Kind

    var size: Int64 {
        Int64((try? url.resourceValues(forKeys: [.fileSizeKey]))?.fileSize ?? 0)
    }
}

enum SharePayload {
    case file(SharedFile)
    case link(URL)
    case text(String)
}

enum PCDropError: LocalizedError {
    case http(Int, String)

    var errorDescription: String? {
        switch self {
        case let .http(code, message):
            return message.isEmpty ? "El PC respondió con un error (\(code))" : message
        }
    }
}
