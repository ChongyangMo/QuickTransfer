#if os(iOS)
import AVFoundation
import Foundation
import Photos
import UniformTypeIdentifiers

enum MediaAssetExporter {
    nonisolated static func exportOriginal(_ asset: PHAsset, root: URL) async throws -> URL {
        if asset.mediaType == .video {
            return try await exportVideo(asset, root: root)
        }
        return try await exportImage(asset, root: root)
    }

    private nonisolated static func exportImage(_ asset: PHAsset, root: URL) async throws -> URL {
        let resources = PHAssetResource.assetResources(for: asset)
        if let resource = preferredImageResource(from: resources) {
            do {
                return try await writeResource(resource, isVideo: false, root: root)
            } catch {
                // 极端情况下（刚按快门资源尚未就绪）回退到 PHImageManager 原始数据流
                return try await exportImageViaImageManager(
                    asset,
                    preferredName: resourceFilename(resource, isVideo: false),
                    root: root
                )
            }
        }
        return try await exportImageViaImageManager(asset, preferredName: nil, root: root)
    }

    private nonisolated static func exportVideo(_ asset: PHAsset, root: URL) async throws -> URL {
        let resources = PHAssetResource.assetResources(for: asset)
        if let resource = preferredVideoResource(from: resources) {
            do {
                return try await writeResource(resource, isVideo: true, root: root)
            } catch {
                // 慢动作或刚录制的视频在部分系统状态下需回退到 PHImageManager 导出
                return try await exportVideoViaImageManager(
                    asset,
                    preferredName: resourceFilename(resource, isVideo: true),
                    root: root
                )
            }
        }
        return try await exportVideoViaImageManager(asset, preferredName: nil, root: root)
    }

    private nonisolated static func preferredImageResource(from resources: [PHAssetResource]) -> PHAssetResource? {
        let order: [PHAssetResourceType] = [.fullSizePhoto, .photo, .alternatePhoto, .photoProxy]
        for type in order {
            if let matched = resources.first(where: { $0.type == type }) {
                return matched
            }
        }
        return resources.first
    }

    private nonisolated static func preferredVideoResource(from resources: [PHAssetResource]) -> PHAssetResource? {
        let order: [PHAssetResourceType] = [.fullSizeVideo, .video]
        for type in order {
            if let matched = resources.first(where: { $0.type == type }) {
                return matched
            }
        }
        return resources.first { $0.type != .photo && $0.type != .fullSizePhoto && $0.type != .adjustmentData }
    }

    private nonisolated static func writeResource(_ resource: PHAssetResource, isVideo: Bool, root: URL) async throws -> URL {
        let dir = root.appendingPathComponent("outbox").appendingPathComponent(UUID().uuidString)
        try FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
        let destination = dir.appendingPathComponent(resourceFilename(resource, isVideo: isVideo))
        try? FileManager.default.removeItem(at: destination)
        let options = PHAssetResourceRequestOptions()
        options.isNetworkAccessAllowed = true
        return try await withCheckedThrowingContinuation { continuation in
            PHAssetResourceManager.default().writeData(for: resource, toFile: destination, options: options) { error in
                if let error {
                    try? FileManager.default.removeItem(at: dir)
                    continuation.resume(throwing: error)
                } else {
                    continuation.resume(returning: destination)
                }
            }
        }
    }

    private nonisolated static func exportImageViaImageManager(_ asset: PHAsset, preferredName: String?, root: URL) async throws -> URL {
        let options = PHImageRequestOptions()
        options.version = .current
        options.deliveryMode = .highQualityFormat
        options.isNetworkAccessAllowed = true
        let (data, dataUTI): (Data, String?) = try await withCheckedThrowingContinuation { continuation in
            let lock = NSLock()
            var resumed = false
            PHImageManager.default().requestImageDataAndOrientation(for: asset, options: options) { data, uti, _, info in
                lock.lock()
                if resumed {
                    lock.unlock()
                    return
                }
                resumed = true
                lock.unlock()
                if let error = info?[PHImageErrorKey] as? Error {
                    continuation.resume(throwing: error)
                    return
                }
                guard let data, !data.isEmpty else {
                    continuation.resume(throwing: CocoaError(.fileReadUnknown))
                    return
                }
                continuation.resume(returning: (data, uti))
            }
        }
        let dir = root.appendingPathComponent("outbox").appendingPathComponent(UUID().uuidString)
        try FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
        let name: String
        if let preferredName, !preferredName.isEmpty {
            name = preferredName
        } else {
            let ext = dataUTI.flatMap { UTType($0)?.preferredFilenameExtension } ?? "heic"
            name = "IMG_\(UUID().uuidString.prefix(8)).\(ext)"
        }
        let destination = dir.appendingPathComponent(name)
        do {
            try data.write(to: destination, options: .atomic)
            return destination
        } catch {
            try? FileManager.default.removeItem(at: dir)
            throw error
        }
    }

    private nonisolated static func exportVideoViaImageManager(_ asset: PHAsset, preferredName: String?, root: URL) async throws -> URL {
        let options = PHVideoRequestOptions()
        options.version = .current
        options.deliveryMode = .highQualityFormat
        options.isNetworkAccessAllowed = true
        let avAsset: AVAsset = try await withCheckedThrowingContinuation { continuation in
            let lock = NSLock()
            var resumed = false
            PHImageManager.default().requestAVAsset(forVideo: asset, options: options) { avAsset, _, info in
                lock.lock()
                if resumed {
                    lock.unlock()
                    return
                }
                resumed = true
                lock.unlock()
                if let error = info?[PHImageErrorKey] as? Error {
                    continuation.resume(throwing: error)
                    return
                }
                guard let avAsset else {
                    continuation.resume(throwing: CocoaError(.fileReadUnknown))
                    return
                }
                continuation.resume(returning: avAsset)
            }
        }

        let dir = root.appendingPathComponent("outbox").appendingPathComponent(UUID().uuidString)
        try FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)

        if let urlAsset = avAsset as? AVURLAsset {
            let name: String
            if let preferredName, !preferredName.isEmpty {
                name = preferredName
            } else {
                let sourceName = urlAsset.url.lastPathComponent
                name = sourceName.isEmpty ? "VID_\(UUID().uuidString.prefix(8)).mov" : sourceName
            }
            let destination = dir.appendingPathComponent(name)
            do {
                try FileManager.default.copyItem(at: urlAsset.url, to: destination)
                return destination
            } catch {
                try? FileManager.default.removeItem(at: dir)
                throw error
            }
        }

        guard let exporter = AVAssetExportSession(asset: avAsset, presetName: AVAssetExportPresetPassthrough)
            ?? AVAssetExportSession(asset: avAsset, presetName: AVAssetExportPresetHighestQuality) else {
            try? FileManager.default.removeItem(at: dir)
            throw CocoaError(.fileWriteUnknown)
        }
        let outputType: AVFileType = exporter.supportedFileTypes.contains(.mov)
            ? .mov
            : (exporter.supportedFileTypes.contains(.mp4) ? .mp4 : (exporter.supportedFileTypes.first ?? .mov))
        let fallbackExt = outputType == .mp4 ? "mp4" : "mov"
        let baseName: String
        if let preferredName, !preferredName.isEmpty {
            let stem = URL(fileURLWithPath: preferredName).deletingPathExtension().lastPathComponent
            baseName = stem.isEmpty ? "VID_\(UUID().uuidString.prefix(8))" : stem
        } else {
            baseName = "VID_\(UUID().uuidString.prefix(8))"
        }
        let destination = dir.appendingPathComponent("\(baseName).\(fallbackExt)")
        if #available(iOS 18.0, *) {
            do {
                try await exporter.export(to: destination, as: outputType)
                return destination
            } catch {
                try? FileManager.default.removeItem(at: dir)
                throw error
            }
        }
        exporter.outputURL = destination
        exporter.outputFileType = outputType
        final class ExportSessionBox: @unchecked Sendable {
            let session: AVAssetExportSession
            init(_ session: AVAssetExportSession) { self.session = session }
        }
        let box = ExportSessionBox(exporter)
        return try await withCheckedThrowingContinuation { continuation in
            box.session.exportAsynchronously {
                switch box.session.status {
                case .completed:
                    continuation.resume(returning: destination)
                case .failed:
                    try? FileManager.default.removeItem(at: dir)
                    continuation.resume(throwing: box.session.error ?? CocoaError(.fileWriteUnknown))
                case .cancelled:
                    try? FileManager.default.removeItem(at: dir)
                    continuation.resume(throwing: CancellationError())
                default:
                    try? FileManager.default.removeItem(at: dir)
                    continuation.resume(throwing: CocoaError(.fileWriteUnknown))
                }
            }
        }
    }

    private nonisolated static func resourceContentType(_ resource: PHAssetResource) -> UTType? {
        if #available(iOS 26, *) {
            return resource.contentType
        }
        return UTType(resource.uniformTypeIdentifier)
    }

    private nonisolated static func resourceFilename(_ resource: PHAssetResource, isVideo: Bool) -> String {
        let raw: String
        if #available(iOS 27, *) {
            raw = resource.filename ?? ""
        } else {
            raw = resource.originalFilename
        }
        let cleaned = URL(fileURLWithPath: raw).lastPathComponent.trimmingCharacters(in: .whitespacesAndNewlines)
        if !cleaned.isEmpty, cleaned != ".", cleaned != "/" {
            return cleaned
        }
        let fallbackExt = isVideo ? "mov" : "heic"
        let prefix = isVideo ? "VID" : "IMG"
        let ext = resourceContentType(resource)?.preferredFilenameExtension ?? fallbackExt
        return "\(prefix)_\(UUID().uuidString.prefix(8)).\(ext)"
    }
}
#endif
