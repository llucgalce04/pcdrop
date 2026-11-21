import Foundation

/// Talks to the PC Drop receiver on the PC.
final class PCClient {
    static let shared = PCClient()

    private let probeSession: URLSession
    private let transferSession: URLSession

    private init() {
        let quick = URLSessionConfiguration.ephemeral
        quick.timeoutIntervalForRequest = 1.5
        quick.timeoutIntervalForResource = 3
        quick.waitsForConnectivity = false
        probeSession = URLSession(configuration: quick)

        let transfer = URLSessionConfiguration.ephemeral
        transfer.timeoutIntervalForRequest = 60
        transfer.timeoutIntervalForResource = 6 * 60 * 60
        transferSession = URLSession(configuration: transfer)
    }

    // MARK: - Discovery

    /// Finds the PC: first at the addresses learned when pairing (Tailscale works away from home),
    /// otherwise by asking around the Wi‑Fi.
    func discover() async -> FoundPC? {
        let pairing = PairingStore.load()
        let manual = ManualHosts.all
        if let pairing, let pc = await firstAnswer(pairing.hosts + manual.filter { !pairing.hosts.contains($0) },
                                                   token: pairing.token) {
            PairingStore.refresh(from: pc)
            return pc
        }
        // Not paired yet but the user typed the PC's address (e.g. its Tailscale IP when away from home).
        if pairing == nil, let pc = await firstAnswer(manual, token: nil) {
            return pc
        }
        let nearby = await scanWiFi()
        if let pairing, let known = nearby.first(where: { $0.id == pairing.pcID }),
           let pc = await hello(known.host, token: pairing.token) {
            PairingStore.refresh(from: pc)
            return pc
        }
        return nearby.first
    }

    private func firstAnswer(_ hosts: [String], token: String?) async -> FoundPC? {
        guard !hosts.isEmpty else { return nil }
        return await withTaskGroup(of: FoundPC?.self, returning: FoundPC?.self) { group in
            for host in hosts {
                group.addTask { await self.hello(host, token: token) }
            }
            for await result in group {
                if let result {
                    group.cancelAll()
                    return result
                }
            }
            return nil
        }
    }

    /// Asks every address of the phone's Wi‑Fi subnet whether it runs PC Drop (takes about a second).
    private func scanWiFi() async -> [FoundPC] {
        let hosts = LocalNetwork.wifiSubnetHosts()
        guard !hosts.isEmpty else { return [] }
        return await withTaskGroup(of: FoundPC?.self, returning: [FoundPC].self) { group in
            for host in hosts {
                group.addTask { await self.hello(host, token: nil) }
            }
            var found: [FoundPC] = []
            for await result in group {
                if let result { found.append(result) }
            }
            return found
        }
    }

    private func hello(_ host: String, token: String?) async -> FoundPC? {
        guard let url = URL(string: "http://\(host):\(PCDropConfig.port)/hello") else { return nil }
        var request = URLRequest(url: url)
        if let token {
            request.setValue("Bearer \(token)", forHTTPHeaderField: "Authorization")
        }
        do {
            let (data, response) = try await probeSession.data(for: request)
            guard (response as? HTTPURLResponse)?.statusCode == 200 else { return nil }
            let info = try JSONDecoder().decode(HelloInfo.self, from: data)
            guard info.app == "pcdrop", let id = info.id else { return nil }
            return FoundPC(id: id, name: info.name, host: host, hosts: info.hosts ?? [],
                           token: info.paired == true ? token : nil, notify: info.notify ?? false)
        } catch {
            return nil
        }
    }

    // MARK: - Pairing

    struct PairTicket: Decodable {
        let id: String
        let code: String
    }

    enum PairResult {
        case approved(Pairing)
        case denied
        case expired
    }

    private struct PairStatus: Decodable {
        struct PC: Decodable {
            let id: String
            let name: String
        }
        let status: String
        let token: String?
        let pc: PC?
        let hosts: [String]?
    }

    /// Asks the PC to pair. It shows a notification with the same code and Allow / Deny.
    func requestPairing(with pc: FoundPC) async throws -> PairTicket {
        var request = URLRequest(url: pc.baseURL.appendingPathComponent("pair/request"))
        request.httpMethod = "POST"
        request.setValue("application/json", forHTTPHeaderField: "Content-Type")
        request.httpBody = try JSONSerialization.data(withJSONObject: ["device": "iPhone"])
        let (data, response) = try await transferSession.data(for: request)
        try check(response, data)
        return try JSONDecoder().decode(PairTicket.self, from: data)
    }

    /// Waits for the answer on the PC and stores the pairing when approved.
    func waitForApproval(_ ticket: PairTicket, at pc: FoundPC) async throws -> PairResult {
        var components = URLComponents(url: pc.baseURL.appendingPathComponent("pair/status"),
                                       resolvingAgainstBaseURL: false)!
        components.queryItems = [URLQueryItem(name: "id", value: ticket.id)]
        let url = components.url!
        let deadline = Date().addingTimeInterval(130)

        while Date() < deadline {
            try Task.checkCancellation()
            if let result = try? await probeSession.data(from: url),
               let status = try? JSONDecoder().decode(PairStatus.self, from: result.0) {
                switch status.status {
                case "approved":
                    guard let token = status.token else { return .denied }
                    var hosts = status.hosts ?? []
                    if !hosts.contains(pc.host) { hosts.insert(pc.host, at: 0) }
                    let pairing = Pairing(pcID: status.pc?.id ?? pc.id, name: status.pc?.name ?? pc.name,
                                          token: token, hosts: hosts)
                    PairingStore.save(pairing)
                    return .approved(pairing)
                case "denied":
                    return .denied
                case "expired", "unknown":
                    return .expired
                default:
                    break
                }
            }
            try await Task.sleep(nanoseconds: 1_000_000_000)
        }
        return .expired
    }

    // MARK: - Receiving from the PC

    /// What the PC has queued for this iPhone ("Enviar a › iPhone (PC Drop)"), if anything.
    func outbox(at pc: FoundPC) async -> OutboxBatch? {
        guard let token = pc.token else { return nil }
        var request = URLRequest(url: pc.baseURL.appendingPathComponent("outbox"))
        request.setValue("Bearer \(token)", forHTTPHeaderField: "Authorization")
        guard let result = try? await probeSession.data(for: request),
              (result.1 as? HTTPURLResponse)?.statusCode == 200,
              let batch = try? JSONDecoder().decode(OutboxBatch.self, from: result.0),
              batch.batch != nil, !batch.items.isEmpty else { return nil }
        return batch
    }

    func download(_ item: OutboxItem, batch: String, from pc: FoundPC, to destination: URL,
                  progress: @escaping (Int64) -> Void) async throws {
        var components = URLComponents(url: pc.baseURL.appendingPathComponent("outbox/file"),
                                       resolvingAgainstBaseURL: false)!
        components.queryItems = [URLQueryItem(name: "batch", value: batch), URLQueryItem(name: "id", value: item.id)]
        var request = URLRequest(url: components.url!)
        if let token = pc.token {
            request.setValue("Bearer \(token)", forHTTPHeaderField: "Authorization")
        }
        try await FileDownload(destination: destination, onProgress: progress).run(request)
    }

    /// Tells the PC it can show "Enviado al iPhone" and forget the batch.
    func acknowledge(batch: String, photos: Int, files: Int, copied: Int, at pc: FoundPC) async {
        var request = makeRequest(pc, path: "outbox/ack")
        request.setValue("application/json", forHTTPHeaderField: "Content-Type")
        request.httpBody = try? JSONSerialization.data(withJSONObject: [
            "batch": batch, "photos": photos, "files": files, "copied": copied,
        ] as [String: Any])
        _ = try? await transferSession.data(for: request)
    }

    // MARK: - Notifications (through Bark)

    /// Gives the PC this iPhone's Bark address; the PC sends a test notification before saying yes.
    func enableNotifications(barkURL: String, at pc: FoundPC) async throws {
        try await postJSON(["url": barkURL], path: "notify/register", to: pc)
    }

    func disableNotifications(at pc: FoundPC) async throws {
        try await postJSON([:], path: "notify/off", to: pc)
    }

    // MARK: - Sending

    /// Sends everything, reporting overall progress (0...1) based on bytes.
    func send(_ items: [SharePayload], to pc: FoundPC, progress: @escaping (Double) -> Void) async throws {
        let files = items.compactMap { item -> SharedFile? in
            if case .file(let file) = item { return file }
            return nil
        }
        let totalBytes = max(Int64(1), files.reduce(Int64(0)) { $0 + $1.size })
        let batch = String(UUID().uuidString.prefix(8))
        var sentBytes: Int64 = 0

        for (index, file) in files.enumerated() {
            let before = sentBytes
            try await upload(file, to: pc, batch: batch, index: index, count: files.count) { sent in
                progress(min(1, Double(before + sent) / Double(totalBytes)))
            }
            sentBytes += file.size
        }

        for item in items {
            switch item {
            case .link(let url):
                try await postJSON(["url": url.absoluteString], path: "link", to: pc)
            case .text(let text):
                try await postJSON(["text": text], path: "text", to: pc)
            case .file:
                break
            }
        }
        progress(1)
    }

    private func upload(_ file: SharedFile, to pc: FoundPC, batch: String, index: Int, count: Int,
                        onSent: @escaping (Int64) -> Void) async throws {
        var request = makeRequest(pc, path: "upload")
        request.setValue(Self.headerSafe(file.name), forHTTPHeaderField: "X-Filename")
        request.setValue(batch, forHTTPHeaderField: "X-Batch")
        request.setValue(String(index), forHTTPHeaderField: "X-Index")
        request.setValue(String(count), forHTTPHeaderField: "X-Total")
        request.setValue("application/octet-stream", forHTTPHeaderField: "Content-Type")
        let (data, response) = try await transferSession.upload(for: request, fromFile: file.url,
                                                                delegate: UploadProgress(onSent))
        try check(response, data)
    }

    private func postJSON(_ body: [String: String], path: String, to pc: FoundPC) async throws {
        var request = makeRequest(pc, path: path)
        request.setValue("application/json", forHTTPHeaderField: "Content-Type")
        request.httpBody = try JSONSerialization.data(withJSONObject: body)
        let (data, response) = try await transferSession.data(for: request)
        try check(response, data)
    }

    private func makeRequest(_ pc: FoundPC, path: String) -> URLRequest {
        var request = URLRequest(url: pc.baseURL.appendingPathComponent(path))
        request.httpMethod = "POST"
        if let token = pc.token {
            request.setValue("Bearer \(token)", forHTTPHeaderField: "Authorization")
        }
        return request
    }

    private func check(_ response: URLResponse, _ data: Data) throws {
        let code = (response as? HTTPURLResponse)?.statusCode ?? 0
        guard (200..<300).contains(code) else {
            let object = (try? JSONSerialization.jsonObject(with: data)) as? [String: Any]
            throw PCDropError.http(code, object?["error"] as? String ?? "")
        }
    }

    /// HTTP headers must be ASCII: percent-encode everything else (the PC decodes it).
    private static func headerSafe(_ name: String) -> String {
        let allowed = CharacterSet(charactersIn: "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789-_.~")
        return name.addingPercentEncoding(withAllowedCharacters: allowed) ?? "archivo"
    }
}

/// One file download with progress, moved to `destination` when complete.
private final class FileDownload: NSObject, URLSessionDownloadDelegate, @unchecked Sendable {
    private let destination: URL
    private let onProgress: (Int64) -> Void
    private var continuation: CheckedContinuation<Void, Error>?
    private var failure: Error?

    init(destination: URL, onProgress: @escaping (Int64) -> Void) {
        self.destination = destination
        self.onProgress = onProgress
    }

    func run(_ request: URLRequest) async throws {
        let config = URLSessionConfiguration.ephemeral
        config.timeoutIntervalForRequest = 60
        config.timeoutIntervalForResource = 6 * 60 * 60
        let session = URLSession(configuration: config, delegate: self, delegateQueue: nil)
        defer { session.finishTasksAndInvalidate() }
        try await withCheckedThrowingContinuation { (continuation: CheckedContinuation<Void, Error>) in
            self.continuation = continuation
            session.downloadTask(with: request).resume()
        }
    }

    func urlSession(_ session: URLSession, downloadTask: URLSessionDownloadTask, didWriteData bytesWritten: Int64,
                    totalBytesWritten: Int64, totalBytesExpectedToWrite: Int64) {
        onProgress(totalBytesWritten)
    }

    func urlSession(_ session: URLSession, downloadTask: URLSessionDownloadTask, didFinishDownloadingTo location: URL) {
        let code = (downloadTask.response as? HTTPURLResponse)?.statusCode ?? 0
        guard code == 200 else {
            failure = PCDropError.http(code, "")
            return
        }
        do {
            try? FileManager.default.removeItem(at: destination)
            try FileManager.default.moveItem(at: location, to: destination)
        } catch {
            failure = error
        }
    }

    func urlSession(_ session: URLSession, task: URLSessionTask, didCompleteWithError error: Error?) {
        if let error = error ?? failure {
            continuation?.resume(throwing: error)
        } else {
            continuation?.resume()
        }
        continuation = nil
    }
}

private final class UploadProgress: NSObject, URLSessionTaskDelegate, @unchecked Sendable {
    private let onSent: (Int64) -> Void

    init(_ onSent: @escaping (Int64) -> Void) {
        self.onSent = onSent
    }

    func urlSession(_ session: URLSession, task: URLSessionTask, didSendBodyData bytesSent: Int64,
                    totalBytesSent: Int64, totalBytesExpectedToSend: Int64) {
        onSent(totalBytesSent)
    }
}
