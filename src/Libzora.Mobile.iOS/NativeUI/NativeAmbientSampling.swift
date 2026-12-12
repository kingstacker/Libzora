import Foundation
import CoreGraphics
import ImageIO

struct NativeVisibleCover: Hashable {
    let path: String
    let version: String

    init(path: String, version: String) {
        self.path = path
        self.version = version
    }

    init?(_ book: LibraryBook) {
        guard let path = book.coverPath else { return nil }
        self.init(path: path, version: book.updatedAt)
    }
}

/// Only the visible row range is visited while scrolling. Nil slots preserve
/// positions, and a wide grid samples its full width rather than the first nine books.
struct NativeAmbientShelf: Equatable {
    let covers: [NativeVisibleCover?]
    let columns: Int
    let top: CGFloat
    let stride: CGFloat

    func fields(offset: CGFloat, height: CGFloat) -> [NativeVisibleCover] {
        guard columns > 0, stride > 1, height > 1, !covers.isEmpty else { return [] }
        let first = max(0, Int(floor((offset - top) / stride)))
        let end = min((covers.count + columns - 1) / columns, Int(ceil((offset + height - top) / stride)))
        guard first < end else { return [] }
        var scores = [CGFloat](repeating: 0, count: 9)
        var fields = [NativeVisibleCover?](repeating: nil, count: 9)
        for row in first..<end {
            let y = top + CGFloat(row) * stride - offset
            let start = max(0, y), bottom = min(height, y + stride)
            let visibility = (bottom - start) / stride
            guard visibility > 0 else { continue }
            let centerY = (start + bottom) * 1.5 / height
            for index in (row * columns)..<min(covers.count, (row + 1) * columns) {
                guard let cover = covers[index] else { continue }
                let centerX = (CGFloat(index % columns) + 0.5) * 3 / CGFloat(columns)
                for field in 0..<9 {
                    let dx = centerX - CGFloat(field % 3) - 0.5
                    let dy = centerY - CGFloat(field / 3) - 0.5
                    let score = visibility / (0.2 + dx * dx + dy * dy)
                    if score > scores[field] {
                        scores[field] = score
                        fields[field] = cover
                    }
                }
            }
        }
        return fields.compactMap { $0 }
    }
}

struct NativeAmbientColor: Equatable, Codable {
    let red: Double
    let green: Double
    let blue: Double
    var strength: Double = 1
}

/// Launch, fallback and the scrolling shelf share one serial worker. There is
/// no suspension between lookup and insertion, so concurrent requests for the
/// same cover cannot start duplicate ImageIO work. Never retain image buffers.
actor NativeAmbientSampler {
    private let decode: (String) -> NativeAmbientColor?
    private var cache: [NativeVisibleCover: NativeAmbientColor] = [:]
    private var order: [NativeVisibleCover] = []
    private var next = 0
    static let capacity = 256

    init(decode: @escaping (String) -> NativeAmbientColor? = NativeAmbientPalette.sample) {
        self.decode = decode
    }

    private func color(_ cover: NativeVisibleCover) -> NativeAmbientColor? {
        if let cached = cache[cover] { return cached }
        guard let sample = autoreleasepool(invoking: { decode(cover.path) }) else { return nil }
        if order.count < Self.capacity {
            order.append(cover)
        } else {
            cache.removeValue(forKey: order[next])
            order[next] = cover
            next = (next + 1) % Self.capacity
        }
        cache[cover] = sample
        return sample
    }

    func regional(_ fields: [NativeVisibleCover]) -> [NativeAmbientColor] {
        var samples: [NativeAmbientColor?] = []
        var failed = Set<NativeVisibleCover>()
        for cover in fields {
            guard !Task.isCancelled else { return [] }
            let sample = failed.contains(cover) ? nil : color(cover)
            if sample == nil { failed.insert(cover) }
            samples.append(sample)
        }
        guard let first = samples.compactMap({ $0 }).first else { return [] }
        return samples.map { $0 ?? first }
    }

    func fallback(_ covers: [NativeVisibleCover]) -> [NativeAmbientColor] {
        var vivid: [NativeAmbientColor] = [], neutral: [NativeAmbientColor] = []
        for cover in covers {
            guard !Task.isCancelled else { return [] }
            guard let sample = color(cover) else { continue }
            if sample.strength > 0.2 { vivid.append(sample) }
            else if neutral.count < 4 { neutral.append(sample) }
            if vivid.count == 4 { break }
        }
        return vivid.isEmpty ? neutral : vivid
    }
}

enum NativeAmbientPalette {
    private struct Bucket {
        var weight = 0, red = 0, green = 0, blue = 0

        mutating func add(_ r: Int, _ g: Int, _ b: Int, weight: Int) {
            self.weight += weight
            red += r * weight
            green += g * weight
            blue += b * weight
        }

        var wash: NativeAmbientColor {
            let high = Double(max(red, green, blue)), low = Double(min(red, green, blue))
            let saturation = (high - low) / high
            // Keep pastel covers pastel; lift shadows without forcing all artwork
            // to the same neon saturation. A linear RGB rescale preserves hue.
            let peak = min(1, 0.8 + 0.2 * high / Double(weight * 255))
            let chroma = min(0.86, saturation * 1.1)
            let scale = peak * chroma / (high - low)
            return NativeAmbientColor(red: peak - (high - Double(red)) * scale,
                                      green: peak - (high - Double(green)) * scale,
                                      blue: peak - (high - Double(blue)) * scale,
                                      strength: min(1, 0.65 + saturation))
        }
    }

    static func sample(path: String) -> NativeAmbientColor? {
        let size = 24
        guard let source = CGImageSourceCreateWithURL(URL(fileURLWithPath: path) as CFURL, nil),
              let image = CGImageSourceCreateThumbnailAtIndex(source, 0, [
                kCGImageSourceCreateThumbnailFromImageAlways: true,
                kCGImageSourceCreateThumbnailWithTransform: true,
                kCGImageSourceThumbnailMaxPixelSize: size,
                kCGImageSourceShouldCache: false
              ] as CFDictionary),
              let space = CGColorSpace(name: CGColorSpace.sRGB),
              let context = CGContext(data: nil, width: image.width, height: image.height,
                    bitsPerComponent: 8, bytesPerRow: image.width * 4, space: space,
                    bitmapInfo: CGImageAlphaInfo.premultipliedLast.rawValue | CGBitmapInfo.byteOrder32Big.rawValue),
              let data = context.data else { return nil }
        context.draw(image, in: CGRect(x: 0, y: 0, width: image.width, height: image.height))
        return dominant(pixels: UnsafeRawBufferPointer(start: data, count: image.width * image.height * 4),
                        width: image.width, height: image.height)
    }

    /// Circular 15° bins group shadows and adjacent shades across red's 0° seam.
    /// Quiet borders, type and tiny isolated accents should not dictate the wash.
    static func dominant(pixels: UnsafeRawBufferPointer, width: Int, height: Int) -> NativeAmbientColor? {
        guard width > 0, height > 0, width <= pixels.count / 4 / height else { return nil }
        var buckets = [Bucket](repeating: Bucket(), count: 24)
        var total = 0, gray = 0
        for y in 0..<height {
            for x in 0..<width {
                let i = (y * width + x) * 4
                guard pixels[i + 3] > 200 else { continue }
                let r = Int(pixels[i]), g = Int(pixels[i + 1]), b = Int(pixels[i + 2])
                let high = max(r, g, b), delta = high - min(r, g, b)
                let edge = x == 0 || y == 0 || x == width - 1 || y == height - 1
                let weight = edge ? 1 : 3
                total += weight
                gray += (r + g + b) * weight
                guard high >= 38, delta >= 18, delta * 6 >= high else { continue }
                let sector = high == r ? g - b : high == g ? b - r + 2 * delta : r - g + 4 * delta
                let bin = ((sector + 6 * delta) * 4 + delta / 2) / delta % 24
                buckets[bin].add(r, g, b, weight: weight)
            }
        }
        guard total > 0 else { return nil }
        var best = Bucket()
        for i in buckets.indices where buckets[i].weight > 0 {
            var group = buckets[i]
            for other in [buckets[(i + 23) % 24], buckets[(i + 1) % 24]] {
                group.weight += other.weight
                group.red += other.red
                group.green += other.green
                group.blue += other.blue
            }
            if group.weight > best.weight { best = group }
        }
        if best.weight * 100 >= total * 6 { return best.wash }
        let value = Double(gray) / Double(total * 3 * 255)
        return NativeAmbientColor(red: value, green: value, blue: value, strength: 0.12)
    }
}
