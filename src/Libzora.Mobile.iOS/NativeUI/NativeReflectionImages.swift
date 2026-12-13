import CryptoKit
import ImageIO
import SwiftUI
import UIKit
import UniformTypeIdentifiers

/// Only user-picked local files and embedded Markdown are image sources. Never
/// resolve URLs or file paths from a synced reflection.
enum NativeReflectionImages {
    private static let maxBytes = 32 * 1024 * 1024
    private static let cache: NSCache<NSData, UIImage> = {
        let cache = NSCache<NSData, UIImage>()
        cache.totalCostLimit = 16 * 1024 * 1024
        cache.countLimit = 64
        return cache
    }()

    private static func thumbnail(_ source: CGImageSource, pixels: Int) -> CGImage? {
        guard let type = CGImageSourceGetType(source),
              UTType(type as String)?.conforms(to: .image) == true,
              let info = CGImageSourceCopyPropertiesAtIndex(source, 0, nil) as? [CFString: Any],
              let w = info[kCGImagePropertyPixelWidth] as? Int,
              let h = info[kCGImagePropertyPixelHeight] as? Int,
              (1...32_768).contains(w), (1...32_768).contains(h), w * h <= 100_000_000 else { return nil }
        return CGImageSourceCreateThumbnailAtIndex(source, 0, [
            kCGImageSourceCreateThumbnailFromImageAlways: true,
            kCGImageSourceCreateThumbnailWithTransform: true,
            kCGImageSourceShouldCacheImmediately: true,
            kCGImageSourceThumbnailMaxPixelSize: pixels
        ] as CFDictionary)
    }

    /// Re-encode the first frame only, with orientation applied and without
    /// copying EXIF or GPS metadata. The limit is in pixels, not Retina points.
    static func dataURL(from file: URL) -> String? {
        guard file.isFileURL,
              let info = try? file.resourceValues(forKeys: [.isRegularFileKey, .fileSizeKey]),
              info.isRegularFile == true, let size = info.fileSize, (1...maxBytes).contains(size),
              let source = CGImageSourceCreateWithURL(file as CFURL,
                  [kCGImageSourceShouldCache: false] as CFDictionary),
              let image = thumbnail(source, pixels: 1400) else { return nil }
        let alpha = image.alphaInfo
        let png = alpha == .first || alpha == .last || alpha == .premultipliedFirst || alpha == .premultipliedLast
        let type = png ? UTType.png : .jpeg
        let bytes = NSMutableData()
        guard let destination = CGImageDestinationCreateWithData(bytes, type.identifier as CFString, 1, nil) else {
            return nil
        }
        CGImageDestinationAddImage(destination, image, png ? nil :
            [kCGImageDestinationLossyCompressionQuality: 0.85] as CFDictionary)
        guard CGImageDestinationFinalize(destination), bytes.length <= maxBytes else { return nil }
        return "data:image/\(png ? "png" : "jpeg");base64,\(bytes.base64EncodedString())"
    }

    static func image(from url: String, pixels: Int) -> UIImage? {
        guard url.utf8.count <= (maxBytes + 2) / 3 * 4 + 128,
              let comma = url.prefix(128).firstIndex(of: ",") else { return nil }
        let header = url[..<comma].lowercased()
        guard header.hasPrefix("data:image/"), header.hasSuffix(";base64"),
              let data = Data(base64Encoded: String(url[url.index(after: comma)...])),
              data.count <= maxBytes else { return nil }
        var key = Data(SHA256.hash(data: data))
        key.append(contentsOf: withUnsafeBytes(of: pixels) { Array($0) })
        if let cached = cache.object(forKey: key as NSData) { return cached }
        guard let source = CGImageSourceCreateWithData(data as CFData,
                  [kCGImageSourceShouldCache: false] as CFDictionary),
              let thumbnail = thumbnail(source, pixels: pixels) else { return nil }
        let image = UIImage(cgImage: thumbnail)
        cache.setObject(image, forKey: key as NSData, cost: thumbnail.bytesPerRow * thumbnail.height)
        return image
    }
}

/// Serialize card decoding off the main actor when scrolling a large notebook.
private actor ReflectionThumbnailLoader {
    static let shared = ReflectionThumbnailLoader()

    func load(_ markdown: String) -> [UIImage?] {
        guard !Task.isCancelled else { return [] }
        let urls = NativeReflectionDocumentCodec.previewURLs(in: markdown)
        return urls.map { url in
            guard !Task.isCancelled else { return nil }
            return NativeReflectionImages.image(from: url, pixels: 240)
        }
    }
}

struct NativeReflectionImageStrip: View {
    let markdown: String
    @State private var previews: [UIImage?] = []

    var body: some View {
        HStack(spacing: 7) {
            ForEach(previews.indices, id: \.self) { index in
                Group {
                    if let image = previews[index] {
                        Image(uiImage: image).resizable().scaledToFill()
                    } else {
                        Image(systemName: "photo").foregroundStyle(NativeTheme.muted)
                    }
                }
                .frame(width: 62, height: 62)
                .background(NativeTheme.sunk)
                .clipShape(RoundedRectangle(cornerRadius: 8, style: .continuous))
                .accessibilityLabel(L("图片"))
                .accessibilityIdentifier("reflection.thumbnail.\(index)")
            }
        }
        .task(id: markdown) {
            previews = []
            let loaded = await ReflectionThumbnailLoader.shared.load(markdown)
            if !Task.isCancelled { previews = loaded }
        }
    }
}

struct NativeReflectionImageSelection: Identifiable {
    let id = UUID()
    let range: NSRange
    let token: String
    let url: String
}

struct NativeReflectionImageViewer: View {
    @Environment(\.dismiss) private var dismiss
    let selected: NativeReflectionImageSelection
    let onRemove: () -> Void
    @State private var image: UIImage?
    @State private var loading = true

    var body: some View {
        NavigationView {
            Group {
                if let image {
                    Image(uiImage: image).resizable().scaledToFit()
                        .accessibilityLabel(L("图片"))
                } else if loading {
                    ProgressView()
                } else {
                    Image(systemName: "photo").foregroundStyle(NativeTheme.muted)
                }
            }
            .frame(maxWidth: .infinity, maxHeight: .infinity)
            .navigationBarTitleDisplayMode(.inline)
            .toolbar {
                ToolbarItem(placement: .cancellationAction) { Button(L("关闭")) { dismiss() } }
                ToolbarItem(placement: .primaryAction) {
                    Button(L("删除"), role: .destructive, action: onRemove)
                        .accessibilityIdentifier("reflection.removeImage")
                }
            }
        }
        .navigationViewStyle(.stack)
        .task(id: selected.id) {
            let url = selected.url
            let preview = await Task.detached(priority: .userInitiated) {
                NativeReflectionImages.image(from: url, pixels: 1800)
            }.value
            if !Task.isCancelled {
                image = preview
                loading = false
            }
        }
    }
}
