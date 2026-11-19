import SwiftUI
import UIKit

@MainActor
final class ShareModel: ObservableObject {
    enum Phase: Equatable {
        case searching
        case ready              // paired PC found: tap to send
        case needsPairing       // PC found, this iPhone isn't paired yet: tap to pair
        case pairing(String)    // waiting for Allow on the PC (shows the code)
        case notFound
        case sending
        case done
        case failed(String)
    }

    @Published var phase: Phase = .searching
    @Published var pc: FoundPC?
    @Published var progress: Double = 0
    @Published var items: [SharePayload] = []
    @Published var itemsLoaded = false
    @Published var thumbnail: UIImage?

    var onFinish: (() -> Void)?
    var onCancel: (() -> Void)?

    private var work: Task<Void, Never>?
    private let workDir = FileManager.default.temporaryDirectory
        .appendingPathComponent("PCDrop-\(UUID().uuidString)", isDirectory: true)

    func start(context: NSExtensionContext?) {
        let dir = workDir
        Task {
            let loaded = await ItemLoader.load(from: context, into: dir)
            items = loaded
            itemsLoaded = true
            thumbnail = ItemLoader.thumbnail(for: loaded)
        }
        discover()
    }

    func discover() {
        work?.cancel()
        phase = .searching
        pc = nil
        work = Task {
            let found = await PCClient.shared.discover()
            if Task.isCancelled { return }
            withAnimation(.spring()) {
                pc = found
                if let found {
                    phase = found.paired ? .ready : .needsPairing
                } else {
                    phase = .notFound
                }
            }
        }
    }

    var canTap: Bool {
        guard pc != nil, itemsLoaded, !items.isEmpty else { return false }
        return phase == .ready || phase == .needsPairing
    }

    func tap() {
        guard canTap else { return }
        if phase == .ready {
            send()
        } else {
            pair()
        }
    }

    private func pair() {
        guard let pc else { return }
        work = Task {
            do {
                let ticket = try await PCClient.shared.requestPairing(with: pc)
                phase = .pairing(ticket.code)
                switch try await PCClient.shared.waitForApproval(ticket, at: pc) {
                case .approved(let pairing):
                    UINotificationFeedbackGenerator().notificationOccurred(.success)
                    self.pc = FoundPC(id: pairing.pcID, name: pairing.name, host: pc.host,
                                      hosts: pairing.hosts, token: pairing.token)
                    phase = .ready
                    send()
                case .denied:
                    fail("El PC ha rechazado el emparejamiento.")
                case .expired:
                    fail("No se aceptó a tiempo. Vuelve a intentarlo.")
                }
            } catch {
                if Task.isCancelled { return }
                fail("No se pudo emparejar: \(error.localizedDescription)")
            }
        }
    }

    private func send() {
        guard let pc, pc.paired else { return }
        phase = .sending
        progress = 0
        let items = self.items
        work = Task {
            do {
                try await PCClient.shared.send(items, to: pc) { [weak self] value in
                    Task { @MainActor in
                        guard let self, self.phase == .sending else { return }
                        self.progress = max(self.progress, value)
                    }
                }
                progress = 1
                phase = .done
                UINotificationFeedbackGenerator().notificationOccurred(.success)
                try? await Task.sleep(nanoseconds: 900_000_000)
                finish()
            } catch {
                if Task.isCancelled || (error as? URLError)?.code == .cancelled { return }
                fail("No se pudo enviar: \(error.localizedDescription)")
            }
        }
    }

    private func fail(_ message: String) {
        UINotificationFeedbackGenerator().notificationOccurred(.error)
        phase = .failed(message)
    }

    func retry() { discover() }

    func cancel() {
        work?.cancel()
        cleanup()
        onCancel?()
    }

    private func finish() {
        cleanup()
        onFinish?()
    }

    private func cleanup() {
        try? FileManager.default.removeItem(at: workDir)
    }

    // MARK: - Texts

    var isBusy: Bool {
        if case .pairing = phase { return true }
        return phase == .searching
    }

    var pairingCode: String? {
        if case .pairing(let code) = phase { return code }
        return nil
    }

    var isError: Bool {
        if case .failed = phase { return true }
        return phase == .notFound
    }

    var statusText: String {
        switch phase {
        case .searching:
            return "Buscando tu PC…"
        case .notFound:
            return "No encuentro tu PC. Conéctate a la misma Wi‑Fi que el PC (o activa Tailscale si ya lo emparejaste)."
        case .ready:
            if !itemsLoaded { return "Preparando…" }
            if items.isEmpty { return "No hay nada que se pueda enviar" }
            return "\(pc?.route ?? "") · Toca para enviar"
        case .needsPairing:
            return "Toca para emparejar este iPhone con el PC"
        case .pairing:
            return "Acepta en el PC si ves este mismo código"
        case .sending:
            return "Enviando… \(Int(progress * 100)) %"
        case .done:
            return "Enviado"
        case .failed(let message):
            return message
        }
    }

    var summary: String {
        guard itemsLoaded else { return "Preparando…" }
        var photos = 0, videos = 0, files = 0, links = 0, texts = 0
        for item in items {
            switch item {
            case .file(let file):
                switch file.kind {
                case .photo: photos += 1
                case .video: videos += 1
                case .other: files += 1
                }
            case .link: links += 1
            case .text: texts += 1
            }
        }
        var parts: [String] = []
        if photos > 0 { parts.append(photos == 1 ? "1 foto" : "\(photos) fotos") }
        if videos > 0 { parts.append(videos == 1 ? "1 vídeo" : "\(videos) vídeos") }
        if files > 0 { parts.append(files == 1 ? "1 archivo" : "\(files) archivos") }
        if links > 0 { parts.append(links == 1 ? "Enlace" : "\(links) enlaces") }
        if texts > 0 { parts.append("Texto") }
        return parts.isEmpty ? "Nada que enviar" : parts.joined(separator: ", ")
    }

    var symbol: String {
        guard let first = items.first else { return "square.and.arrow.up" }
        switch first {
        case .file(let file):
            switch file.kind {
            case .photo: return "photo"
            case .video: return "video"
            case .other: return "doc"
            }
        case .link: return "link"
        case .text: return "text.alignleft"
        }
    }
}
