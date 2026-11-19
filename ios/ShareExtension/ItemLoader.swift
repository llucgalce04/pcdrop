import Foundation
import ImageIO
import UIKit
import UniformTypeIdentifiers

/// Turns whatever the share sheet hands us into files, links or text.
enum ItemLoader {
    private static let livePhotoBundle = "com.apple.live-photo-bundle"

    static func load(from context: NSExtensionContext?, into dir: URL) async -> [SharePayload] {
        let items = (context?.inputItems as? [NSExtensionItem]) ?? []
        let providers = items.flatMap { $0.attachments ?? [] }
        var result: [SharePayload] = []
        for (index, provider) in providers.enumerated() {
            // One folder per item so two "IMG_0001" never collide.
            let sub = dir.appendingPathComponent(String(index), isDirectory: true)
            try? FileManager.default.createDirectory(at: sub, withIntermediateDirectories: true)
            if let payload = await load(provider, into: sub) {
                result.append(payload)
            }
        }
        // Safari sends the page title as text next to the link: keep only the link.
        let hasLink = result.contains { item in
            if case .link = item { return true }
            return false
        }
        if hasLink {
            result.removeAll { item in
                if case .text = item { return true }
                return false
            }
        }
        return result
    }

    private static func load(_ provider: NSItemProvider, into dir: URL) async -> SharePayload? {
        let types = provider.registeredTypeIdentifiers.compactMap { UTType($0) }
        let fileTypes = types.filter { type in
            (type.conforms(to: .data) || type.conforms(to: .package))
                && !type.conforms(to: .url)
                && type.identifier != livePhotoBundle
        }
        let nonTextTypes = fileTypes.filter { !$0.conforms(to: .text) }

        // A web link (Safari, YouTube, ...)
        if nonTextTypes.isEmpty, provider.hasItemConformingToTypeIdentifier(UTType.url.identifier),
           let url = await loadURL(provider), !url.isFileURL {
            return .link(url)
        }

        // Selected text (a lone web address becomes a link)
        if nonTextTypes.isEmpty, provider.suggestedName == nil,
           provider.hasItemConformingToTypeIdentifier(UTType.plainText.identifier),
           let text = await loadText(provider), !text.isEmpty {
            let trimmed = text.trimmingCharacters(in: .whitespacesAndNewlines)
            if !trimmed.contains(" "), let url = URL(string: trimmed),
               let scheme = url.scheme?.lowercased(), scheme == "http" || scheme == "https" {
                return .link(url)
            }
            return .text(text)
        }

        // Photos, videos and any other file
        let images = fileTypes.filter { $0.conforms(to: .image) }
        let movies = fileTypes.filter { $0.conforms(to: .movie) }
        var chosen = images.first ?? movies.first ?? fileTypes.first
        // Windows can't open HEIC out of the box: take the JPEG version when the sender offers one.
        if let current = chosen, current.conforms(to: .heic) || current.conforms(to: .heif),
           let jpeg = images.first(where: { $0.conforms(to: .jpeg) }) {
            chosen = jpeg
        }
        if let chosen, let file = await loadFile(provider, type: chosen, into: dir) {
            return .file(file)
        }

        // Last resort: the provider only hands out a file URL
        if let url = await loadURL(provider), url.isFileURL,
           let file = copy(url, suggestedName: provider.suggestedName, type: nil, into: dir) {
            return .file(file)
        }
        return nil
    }

    // MARK: - Loading

    private static func loadFile(_ provider: NSItemProvider, type: UTType, into dir: URL) async -> SharedFile? {
        let suggested = provider.suggestedName
        return await withCheckedContinuation { (continuation: CheckedContinuation<SharedFile?, Never>) in
            _ = provider.loadFileRepresentation(forTypeIdentifier: type.identifier) { url, _ in
                // The temporary file disappears when this closure returns: copy it now.
                guard let url else {
                    continuation.resume(returning: nil)
                    return
                }
                continuation.resume(returning: copy(url, suggestedName: suggested, type: type, into: dir))
            }
        }
    }

    private static func loadURL(_ provider: NSItemProvider) async -> URL? {
        await withCheckedContinuation { (continuation: CheckedContinuation<URL?, Never>) in
            provider.loadItem(forTypeIdentifier: UTType.url.identifier, options: nil) { item, _ in
                if let url = item as? URL {
                    continuation.resume(returning: url)
                } else if let data = item as? Data {
                    continuation.resume(returning: URL(dataRepresentation: data, relativeTo: nil))
                } else if let string = item as? String {
                    continuation.resume(returning: URL(string: string))
                } else {
                    continuation.resume(returning: nil)
                }
            }
        }
    }

    private static func loadText(_ provider: NSItemProvider) async -> String? {
        await withCheckedContinuation { (continuation: CheckedContinuation<String?, Never>) in
            provider.loadItem(forTypeIdentifier: UTType.plainText.identifier, options: nil) { item, _ in
                if let string = item as? String {
                    continuation.resume(returning: string)
                } else if let attributed = item as? NSAttributedString {
                    continuation.resume(returning: attributed.string)
                } else if let data = item as? Data {
                    continuation.resume(returning: String(data: data, encoding: .utf8))
                } else if let url = item as? URL, let string = try? String(contentsOf: url, encoding: .utf8) {
                    continuation.resume(returning: string)
                } else {
                    continuation.resume(returning: nil)
                }
            }
        }
    }

    // MARK: - Files

    private static func copy(_ source: URL, suggestedName: String?, type: UTType?, into dir: URL) -> SharedFile? {
        let scoped = source.startAccessingSecurityScopedResource()
        defer { if scoped { source.stopAccessingSecurityScopedResource() } }

        let name = fileName(source: source, suggestedName: suggestedName, type: type)
        let destination = dir.appendingPathComponent(name)
        do {
            try? FileManager.default.removeItem(at: destination)
            try FileManager.default.copyItem(at: source, to: destination)
        } catch {
            return nil
        }
        let resolved = type ?? UTType(filenameExtension: destination.pathExtension)
        let kind: SharedFile.Kind
        if resolved?.conforms(to: .image) == true {
            kind = .photo
        } else if resolved?.conforms(to: .movie) == true {
            kind = .video
        } else {
            kind = .other
        }
        return SharedFile(url: destination, name: name, kind: kind)
    }

    private static func fileName(source: URL, suggestedName: String?, type: UTType?) -> String {
        var ext = source.pathExtension
        if ext.isEmpty { ext = type?.preferredFilenameExtension ?? "" }
        if ext.lowercased() == "jpeg" { ext = "jpg" }

        var base = suggestedName?.trimmingCharacters(in: .whitespacesAndNewlines) ?? ""
        if base.isEmpty { base = source.deletingPathExtension().lastPathComponent }
        // "IMG_1234.HEIC" sent as JPEG must not become "IMG_1234.HEIC.jpg"
        let oldExt = (base as NSString).pathExtension
        if !oldExt.isEmpty, let known = UTType(filenameExtension: oldExt), !known.isDynamic {
            base = (base as NSString).deletingPathExtension
        }
        base = base.replacingOccurrences(of: "/", with: "_").replacingOccurrences(of: ":", with: "_")
        if base.isEmpty { base = "archivo" }
        return ext.isEmpty ? base : "\(base).\(ext)"
    }

    /// Small preview of the first photo for the header.
    static func thumbnail(for items: [SharePayload]) -> UIImage? {
        for item in items {
            guard case .file(let file) = item, file.kind == .photo else { continue }
            let options: [CFString: Any] = [
                kCGImageSourceCreateThumbnailFromImageIfAbsent: true,
                kCGImageSourceCreateThumbnailWithTransform: true,
                kCGImageSourceThumbnailMaxPixelSize: 160,
            ]
            guard let source = CGImageSourceCreateWithURL(file.url as CFURL, nil),
                  let image = CGImageSourceCreateThumbnailAtIndex(source, 0, options as CFDictionary) else { continue }
            return UIImage(cgImage: image)
        }
        return nil
    }
}
