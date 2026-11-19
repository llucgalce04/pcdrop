import SwiftUI
import UIKit

@MainActor
final class ShareModel: ObservableObject {
    enum Phase: Equatable {
        case searching, ready, notFound, sending, done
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

    private var sendTask: Task<Void, Never>?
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
        phase = .searching
        pc = nil
        Task {
            if let found = await PCClient.shared.discover() {
                withAnimation(.spring()) {
                    pc = found
                    phase = .ready
                }
            } else {
                phase = .notFound
            }
        }
    }

    var canSend: Bool {
        pc != nil && itemsLoaded && !items.isEmpty && phase == .ready
    }

    func send() {
        guard canSend, let pc else { return }
        phase = .sending
        progress = 0
        let items = self.items
        sendTask = Task {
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
                UINotificationFeedbackGenerator().notificationOccurred(.error)
                phase = .failed(error.localizedDescription)
            }
        }
    }

    func retry() { discover() }

    func cancel() {
        sendTask?.cancel()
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

    var isError: Bool {
        if case .failed = phase { return true }
        return phase == .notFound
    }

    var statusText: String {
        switch phase {
        case .searching:
            return "Buscando tu PC…"
        case .notFound:
            return "No lo encuentro. Activa Tailscale o conéctate a la Wi‑Fi de casa."
        case .ready:
            if !itemsLoaded { return "Preparando…" }
            if items.isEmpty { return "No hay nada que se pueda enviar" }
            return "\(pc?.route ?? "") · Toca para enviar"
        case .sending:
            return "Enviando… \(Int(progress * 100)) %"
        case .done:
            return "Enviado"
        case .failed(let message):
            return "No se pudo enviar: \(message)"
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
