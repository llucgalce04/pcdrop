import SwiftUI
import UIKit

/// The main app: pairs itself with the PC and, while it is open, collects whatever the PC
/// queued with "Enviar a › iPhone (PC Drop)". (iOS doesn't let it receive in the background.)
@MainActor
final class AppModel: ObservableObject {
    enum Status: Equatable {
        case searching, notFound, unpaired, ready
        case pairing(String)
        case failed(String)
    }

    enum Inbox: Equatable {
        case idle
        case receiving(index: Int, total: Int, fraction: Double)
        /// `copied`: text or link from the PC that is now in this iPhone's clipboard.
        case saved(photos: Int, files: Int, copied: String?)
        case failed(String)
    }

    @Published var status: Status = .searching
    @Published var pc: FoundPC?
    @Published var inbox: Inbox = .idle
    /// Notifications through Bark ("tu PC quiere enviarte…"), as the PC reports them.
    @Published var notifyOn = false
    @Published var notifyBusy = false
    @Published var notifyMessage: String?

    private var poller: Task<Void, Never>?
    private var receiving = false

    func activate() {
        refresh()
        poller?.cancel()
        poller = Task { [weak self] in
            while !Task.isCancelled {
                await self?.checkOutbox()
                try? await Task.sleep(nanoseconds: 2_000_000_000)
            }
        }
    }

    func deactivate() {
        poller?.cancel()
        poller = nil
    }

    func refresh() {
        if case .pairing = status { return }
        if receiving { return }
        status = .searching
        Task {
            let found = await PCClient.shared.discover()
            withAnimation(.spring()) {
                pc = found
                if let found {
                    status = found.paired ? .ready : .unpaired
                    notifyOn = found.notify
                } else {
                    status = .notFound
                }
            }
        }
    }

    func pair() {
        guard let pc, !pc.paired else { return }
        Task {
            do {
                let ticket = try await PCClient.shared.requestPairing(with: pc)
                status = .pairing(ticket.code)
                switch try await PCClient.shared.waitForApproval(ticket, at: pc) {
                case .approved(let pairing):
                    UINotificationFeedbackGenerator().notificationOccurred(.success)
                    self.pc = FoundPC(id: pairing.pcID, name: pairing.name, host: pc.host,
                                      hosts: pairing.hosts, token: pairing.token)
                    status = .ready
                case .denied:
                    status = .failed("El PC ha rechazado el emparejamiento.")
                case .expired:
                    status = .failed("No se aceptó a tiempo. Vuelve a intentarlo.")
                }
            } catch {
                status = .failed("No se pudo emparejar: \(error.localizedDescription)")
            }
        }
    }

    // MARK: - Receiving

    private func checkOutbox() async {
        guard !receiving, status == .ready, let pc, pc.paired else { return }
        guard let batch = await PCClient.shared.outbox(at: pc), let id = batch.batch else { return }
        receiving = true
        await receive(batch.items, batch: id, from: pc)
        receiving = false
    }

    private func receive(_ items: [OutboxItem], batch: String, from pc: FoundPC) async {
        let total = items.count
        let totalBytes = max(Int64(1), items.reduce(Int64(0)) { $0 + $1.size })
        var doneBytes: Int64 = 0
        var photos = 0
        var files = 0
        var copied = 0
        var copiedText: String?
        let dir = FileManager.default.temporaryDirectory
            .appendingPathComponent("PCDrop-in-\(UUID().uuidString)", isDirectory: true)
        try? FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
        UIApplication.shared.isIdleTimerDisabled = true
        withAnimation { inbox = .receiving(index: 0, total: total, fraction: 0) }

        for (index, item) in items.enumerated() {
            if let text = item.text, item.kind == "text" || item.kind == "link" {
                // Copied on the PC: straight into this iPhone's clipboard, ready to paste.
                UIPasteboard.general.string = text
                copied += 1
                copiedText = text
                doneBytes += item.size
                continue
            }
            let sub = dir.appendingPathComponent(String(index), isDirectory: true)
            try? FileManager.default.createDirectory(at: sub, withIntermediateDirectories: true)
            let target = sub.appendingPathComponent(item.name)
            let before = doneBytes
            do {
                try await PCClient.shared.download(item, batch: batch, from: pc, to: target) { [weak self] written in
                    Task { @MainActor in
                        let fraction = min(1, Double(before + written) / Double(totalBytes))
                        self?.inbox = .receiving(index: index, total: total, fraction: fraction)
                    }
                }
            } catch {
                inbox = .failed("No se pudo recibir \(item.name)")
                break
            }
            doneBytes += item.size
            switch await Saver.save(target, name: item.name, kind: item.kind) {
            case .photos?: photos += 1
            case .files?: files += 1
            case nil: break
            }
        }

        try? FileManager.default.removeItem(at: dir)
        UIApplication.shared.isIdleTimerDisabled = false
        await PCClient.shared.acknowledge(batch: batch, photos: photos, files: files, copied: copied, at: pc)
        if case .failed = inbox { return }
        UINotificationFeedbackGenerator().notificationOccurred(.success)
        withAnimation(.spring()) { inbox = .saved(photos: photos, files: files, copied: copiedText) }
    }

    // MARK: - Notifications (Bark)

    static let barkAppStore = URL(string: "https://apps.apple.com/app/id1403753865")!
    private static let barkScheme = URL(string: "bark://")!

    var barkInstalled: Bool {
        UIApplication.shared.canOpenURL(Self.barkScheme)
    }

    func openBark() {
        UIApplication.shared.open(barkInstalled ? Self.barkScheme : Self.barkAppStore)
    }

    /// "Pegar": takes the Bark address the user copied in Bark and hands it to the PC.
    func pasteBarkAddress() {
        guard let pc, pc.paired else { return }
        var text = (UIPasteboard.general.string ?? "").trimmingCharacters(in: .whitespacesAndNewlines)
        if text.isEmpty {
            notifyMessage = "No hay nada copiado. En Bark, copia tu dirección (empieza por https://api.day.app/) y vuelve a tocar Pegar."
            return
        }
        // Just the key copied: assume Bark's own server.
        if !text.contains("://"), text.range(of: "^[A-Za-z0-9]{8,64}$", options: .regularExpression) != nil {
            text = "https://api.day.app/" + text
        }
        notifyBusy = true
        notifyMessage = nil
        Task {
            do {
                try await PCClient.shared.enableNotifications(barkURL: text, at: pc)
                UINotificationFeedbackGenerator().notificationOccurred(.success)
                withAnimation(.spring()) { notifyOn = true }
            } catch {
                notifyMessage = error.localizedDescription
            }
            notifyBusy = false
        }
    }

    func disableNotifications() {
        guard let pc, pc.paired else { return }
        notifyBusy = true
        Task {
            do {
                try await PCClient.shared.disableNotifications(at: pc)
                withAnimation(.spring()) { notifyOn = false }
                notifyMessage = nil
            } catch {
                notifyMessage = error.localizedDescription
            }
            notifyBusy = false
        }
    }

    /// The copied text, if it is a web address.
    func link(in text: String) -> URL? {
        let trimmed = text.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmed.contains(" "), !trimmed.contains("\n"),
              let url = URL(string: trimmed), let scheme = url.scheme?.lowercased(),
              scheme == "http" || scheme == "https" else { return nil }
        return url
    }

    func open(_ url: URL) {
        UIApplication.shared.open(url)
    }

    /// "Escribir dirección del PC": e.g. its Tailscale IP when the phone isn't on the home Wi‑Fi.
    func useAddress(_ text: String) {
        guard ManualHosts.add(text) else {
            status = .failed("Esa dirección no parece válida. Escribe algo como 100.x.y.z (la IP de Tailscale del PC).")
            return
        }
        status = .notFound // lets refresh() run even after a failure
        refresh()
    }

    func openPhotos() {
        if let url = URL(string: "photos-redirect://") { UIApplication.shared.open(url) }
    }

    func openFiles() {
        if let url = URL(string: "shareddocuments://" + Saver.filesFolder.path) { UIApplication.shared.open(url) }
    }

    // MARK: - Texts

    var isBusy: Bool {
        if case .pairing = status { return true }
        return status == .searching
    }

    var pairingCode: String? {
        if case .pairing(let code) = status { return code }
        return nil
    }

    var ringProgress: Double? {
        if case .receiving(_, _, let fraction) = inbox { return fraction }
        return nil
    }

    var title: String {
        switch status {
        case .searching: return "Buscando tu PC…"
        case .notFound: return "PC no encontrado"
        default: return pc?.name ?? "PC Drop"
        }
    }

    var subtitle: String {
        if case .receiving(let index, let total, let fraction) = inbox {
            let pct = Int(fraction * 100)
            return total > 1 ? "Recibiendo \(index + 1) de \(total) · \(pct) %" : "Recibiendo · \(pct) %"
        }
        switch status {
        case .searching:
            return " "
        case .notFound:
            if PairingStore.load() == nil {
                return "La primera vez la app busca el PC en la Wi‑Fi de casa. Si estás fuera, escribe su dirección de Tailscale (en el PC: 100.x.x.x)."
            }
            return "Conéctate a la Wi‑Fi de casa o activa Tailscale en el iPhone, y revisa Ajustes › PC Drop › Red local."
        case .unpaired:
            return "Empareja la app una vez para recibir lo que envíes desde el PC. Tendrás que aceptarlo en el PC."
        case .pairing:
            return "Acepta en el PC si ves este mismo código"
        case .ready:
            return "Conectado por \(pc?.route ?? "Wi‑Fi"). Lo que envíes desde el PC llegará aquí mientras la app esté abierta."
        case .failed(let message):
            return message
        }
    }
}
