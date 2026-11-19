import Foundation
import Photos

/// Puts what arrives from the PC where it belongs: photos and videos in Photos (the original
/// file, untouched), everything else in Files › En mi iPhone › PC Drop.
enum Saver {
    enum Place { case photos, files }

    /// The app's Documents folder, visible in the Files app.
    static var filesFolder: URL {
        FileManager.default.urls(for: .documentDirectory, in: .userDomainMask)[0]
    }

    static func save(_ file: URL, name: String, kind: String) async -> Place? {
        if kind == "photo" || kind == "video", await canAddToPhotos() {
            do {
                try await PHPhotoLibrary.shared().performChanges {
                    let request = PHAssetCreationRequest.forAsset()
                    let options = PHAssetResourceCreationOptions()
                    options.originalFilename = name
                    options.shouldMoveFile = true
                    request.addResource(with: kind == "video" ? .video : .photo, fileURL: file, options: options)
                }
                return .photos
            } catch {
                // A format Photos doesn't take: keep it in Files instead.
            }
        }
        return moveToFiles(file, name: name) ? .files : nil
    }

    private static func canAddToPhotos() async -> Bool {
        let status = PHPhotoLibrary.authorizationStatus(for: .addOnly)
        if status == .notDetermined {
            let answer = await PHPhotoLibrary.requestAuthorization(for: .addOnly)
            return answer == .authorized || answer == .limited
        }
        return status == .authorized || status == .limited
    }

    private static func moveToFiles(_ file: URL, name: String) -> Bool {
        let fm = FileManager.default
        guard fm.fileExists(atPath: file.path) else { return false }
        let base = (name as NSString).deletingPathExtension
        let ext = (name as NSString).pathExtension
        var target = filesFolder.appendingPathComponent(name)
        var n = 1
        while fm.fileExists(atPath: target.path) {
            target = filesFolder.appendingPathComponent(ext.isEmpty ? "\(base) (\(n))" : "\(base) (\(n)).\(ext)")
            n += 1
        }
        do {
            try fm.moveItem(at: file, to: target)
            return true
        } catch {
            return false
        }
    }
}
