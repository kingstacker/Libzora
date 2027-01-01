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

    static func recentCovers(in library: [LibraryBook]) -> [NativeVisibleCover] {
        // Keep only the 18 newest candidates, not a sorted copy of the library.
        var recent: [Int] = []
        recent.reserveCapacity(18)
        for index in library.indices where library[index].coverPath != nil {
            let book = library[index]
            func precedes(_ other: Int) -> Bool {
                let date = library[other].updatedAt
                return book.updatedAt == date ? book.id < library[other].id : book.updatedAt > date
            }
            if recent.count == 18 {
                guard precedes(recent[17]) else { continue }
                recent.removeLast()
            }
            var lower = 0, upper = recent.count
            while lower < upper {
                let mid = (lower + upper) / 2
                if precedes(recent[mid]) { upper = mid } else { lower = mid + 1 }
            }
            recent.insert(index, at: lower)
        }
        return recent.compactMap { NativeVisibleCover(library[$0]) }
    }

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
                for col in 0..<3 {
                    let dx = centerX - CGFloat(col) - 0.5
                    let horizontal = 0.2 + dx * dx
                    for band in 0..<3 {
                        let field = band * 3 + col
                        let dy = centerY - CGFloat(band) - 0.5
                        let score = visibility / (horizontal + dy * dy)
                        if score > scores[field] {
                            scores[field] = score
                            fields[field] = cover
                        }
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

struct NativeCoverPalette: Equatable {
    let primary: NativeAmbientColor
    var accent: NativeAmbientColor? = nil
}

/// Launch, fallback, book details and the scrolling shelf share one serial worker. There is
/// no suspension between lookup and insertion, so concurrent requests for the
/// same cover cannot start duplicate ImageIO work. Never retain image buffers.
actor NativeAmbientSampler {
    private let decode: (String) -> NativeCoverPalette?
    private var cache: [NativeVisibleCover: NativeCoverPalette] = [:]
    private var order: [NativeVisibleCover] = []
    private var next = 0
    static let capacity = 256

    init(decode: @escaping (String) -> NativeCoverPalette? = NativeAmbientPalette.sample) {
        self.decode = decode
    }

    func palette(_ cover: NativeVisibleCover) -> NativeCoverPalette? {
        guard !Task.isCancelled else { return nil }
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
        samples.reserveCapacity(fields.count)
        for (index, cover) in fields.enumerated() {
            guard !Task.isCancelled else { return [] }
            // List rows and partial shelves often project one cover into several cells.
            if let previous = fields[..<index].firstIndex(of: cover) {
                samples.append(samples[previous])
            } else {
                samples.append(palette(cover)?.primary)
            }
        }
        guard let first = samples.lazy.compactMap({ $0 }).first else { return [] }
        if samples.allSatisfy({ ($0?.strength ?? 0) > 0.2 }) { return samples.compactMap { $0 } }
        let artwork = samples.indices.filter { (samples[$0]?.strength ?? 0) > 0.2 }
        return samples.indices.map { index in
            if let own = samples[index], own.strength > 0.2 { return own }
            // Borrow only from actual artwork, never from another borrowed cell.
            // A monochrome shelf stays neutral rather than using an unrelated book.
            var nearest: Int?, distance = Int.max
            for other in artwork {
                let dx = index % 3 - other % 3, dy = index / 3 - other / 3
                let d = dx * dx + dy * dy
                if d < distance { nearest = other; distance = d }
            }
            guard let nearest, var tint = samples[nearest] else { return samples[index] ?? first }
            tint.strength *= distance == 1 ? 0.55 : 0.35
            return tint
        }
    }

    func fallback(_ covers: [NativeVisibleCover]) -> [NativeAmbientColor] {
        var vivid: [NativeAmbientColor] = [], neutral: [NativeAmbientColor] = []
        for cover in covers {
            guard !Task.isCancelled else { return [] }
            guard let sample = palette(cover)?.primary else { continue }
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

        mutating func merge(_ other: Bucket) {
            weight += other.weight
            red += other.red
            green += other.green
            blue += other.blue
        }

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
            let peak = 0.88 + 0.12 * high / Double(weight * 255)
            let chroma = min(0.98, saturation * (1.6 - 0.4 * saturation))
            let scale = peak * chroma / (high - low)
            return NativeAmbientColor(red: peak - (high - Double(red)) * scale,
                                      green: peak - (high - Double(green)) * scale,
                                      blue: peak - (high - Double(blue)) * scale,
                                      strength: min(1, 0.78 + saturation))
        }
    }

    private static let sRGB = CGColorSpace(name: CGColorSpace.sRGB)

    static func sample(path: String) -> NativeCoverPalette? {
        let size = 64
        guard let source = CGImageSourceCreateWithURL(URL(fileURLWithPath: path) as CFURL, nil),
              let image = CGImageSourceCreateThumbnailAtIndex(source, 0, [
                kCGImageSourceCreateThumbnailFromImageAlways: true,
                kCGImageSourceCreateThumbnailWithTransform: true,
                kCGImageSourceThumbnailMaxPixelSize: size,
                kCGImageSourceShouldCache: false
              ] as CFDictionary),
              let space = sRGB,
              let context = CGContext(data: nil, width: image.width, height: image.height,
                    bitsPerComponent: 8, bytesPerRow: image.width * 4, space: space,
                    bitmapInfo: CGImageAlphaInfo.premultipliedLast.rawValue | CGBitmapInfo.byteOrder32Big.rawValue),
              let data = context.data else { return nil }
        context.draw(image, in: CGRect(x: 0, y: 0, width: image.width, height: image.height))
        return artwork(pixels: UnsafeRawBufferPointer(start: data, count: image.width * image.height * 4),
                        width: image.width, height: image.height)
    }

    /// Circular 15° bins group shadows and adjacent shades across red's 0° seam.
    /// Quiet borders, type and tiny isolated accents should not dictate the wash.
    static func artwork(pixels: UnsafeRawBufferPointer, width: Int, height: Int) -> NativeCoverPalette? {
        guard width > 0, height > 0, width <= pixels.count / 4 / height else { return nil }
        var buckets = [Bucket](repeating: Bucket(), count: 24)
        var total = 0, gray = 0
        for y in 0..<height {
            for x in 0..<width {
                let i = (y * width + x) * 4
                guard pixels[i + 3] > 200 else { continue }
                let r = Int(pixels[i]), g = Int(pixels[i + 1]), b = Int(pixels[i + 2])
                let high = max(r, g, b), delta = high - min(r, g, b)
                let edge = min(x, width - 1 - x) < max(1, width / 20)
                    || min(y, height - 1 - y) < max(1, height / 20)
                let weight = edge ? 1 : 3
                total += weight
                gray += (r + g + b) * weight
                // Ignore ink, paper and compression noise. A saturated motif needs
                // less area than a muted hue, but a few stray pixels never win.
                guard high >= 48, delta >= 20, delta * 8 >= high else { continue }
                // A large expanse of warm paper should not drown out a smaller
                // illustration. Reward real chroma, not saturation in shadows.
                let emphasis = 1 + min(3, delta / 36)
                let sector = high == r ? g - b : high == g ? b - r + 2 * delta : r - g + 4 * delta
                let bin = ((sector + 6 * delta) * 4 + delta / 2) / delta % 24
                buckets[bin].add(r, g, b, weight: weight * emphasis)
            }
        }
        guard total > 0 else { return nil }
        var groups = buckets
        for i in buckets.indices where buckets[i].weight > 0 {
            groups[i].merge(buckets[(i + 23) % 24])
            groups[i].merge(buckets[(i + 1) % 24])
        }
        // Neighbouring bins describe the same hue. Require a separate peak
        // at least 60° away, with enough area to be more than a publisher logo.
        let best = groups.indices.max { groups[$0].weight < groups[$1].weight }!
        if groups[best].weight * 100 >= total * 9 {
            let second = groups.indices.filter {
                let distance = abs($0 - best)
                return min(distance, 24 - distance) >= 4
            }.max { groups[$0].weight < groups[$1].weight }
            var accent: NativeAmbientColor?
            if let second, groups[second].weight * 5 >= total,
               groups[second].weight * 6 >= groups[best].weight {
                accent = groups[second].wash
            }
            return NativeCoverPalette(primary: groups[best].wash, accent: accent)
        }
        let value = 0.35 + 0.30 * Double(gray) / Double(total * 3 * 255)
        return NativeCoverPalette(primary: NativeAmbientColor(red: value, green: value, blue: value, strength: 0.06))
    }
}
