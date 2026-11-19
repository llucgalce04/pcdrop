import Foundation

/// Talks to the PC Drop receiver on the PC.
final class PCClient {
    static let shared = PCClient()

    private let cacheKey = "pcdrop.lanHosts"
    private let probeSession: URLSession
    private let transferSession: URLSession

    private init() {
        let quick = URLSessionConfiguration.ephemeral
        quick.timeoutIntervalForRequest = 2.5
        quick.timeoutIntervalForResource = 4
        quick.waitsForConnectivity = false
        probeSession = URLSession(configuration: quick)

        let transfer = URLSessionConfiguration.ephemeral
        transfer.timeoutIntervalForRequest = 60
        transfer.timeoutIntervalForResource = 6 * 60 * 60
        transferSession = URLSession(configuration: transfer)
    }

    /// Tailscale + LAN addresses baked in at build time, plus LAN addresses the PC reported last time.
    var candidateHosts: [String] {
        var hosts = PCDropConfig.hosts
        for host in UserDefaults.standard.stringArray(forKey: cacheKey) ?? [] where !hosts.contains(host) {
            hosts.append(host)
        }
        return hosts
    }

    /// Tries every known address at once and returns the first PC that answers.
    func discover() async -> FoundPC? {
        let hosts = candidateHosts
        let found = await withTaskGroup(of: FoundPC?.self, returning: FoundPC?.self) { group in
            for host in hosts {
                group.addTask { await self.probe(host) }
            }
            for await result in group {
                if let result {
                    group.cancelAll()
                    return result
                }
            }
            return nil
        }
        if let lan = found?.info.lan, !lan.isEmpty {
            UserDefaults.standard.set(lan, forKey: cacheKey)
        }
        return found
    }

    private func probe(_ host: String) async -> FoundPC? {
        guard let url = URL(string: "http://\(host):\(PCDropConfig.port)/hello") else { return nil }
        var request = URLRequest(url: url)
        request.setValue("Bearer \(PCDropConfig.token)", forHTTPHeaderField: "Authorization")
        do {
            let (data, response) = try await probeSession.data(for: request)
            guard (response as? HTTPURLResponse)?.statusCode == 200 else { return nil }
            let info = try JSONDecoder().decode(PCInfo.self, from: data)
            return FoundPC(host: host, info: info)
        } catch {
            return nil
        }
    }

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
        request.setValue("Bearer \(PCDropConfig.token)", forHTTPHeaderField: "Authorization")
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
