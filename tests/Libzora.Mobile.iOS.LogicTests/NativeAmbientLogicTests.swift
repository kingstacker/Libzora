import Foundation

@main
struct NativeAmbientLogicTests {
    private static func palette(_ pixel: (Int, Int) -> [UInt8]) -> NativeCoverPalette? {
        var rgba: [UInt8] = []
        for y in 0..<20 {
            for x in 0..<20 { rgba += pixel(x, y) }
        }
        return rgba.withUnsafeBytes { NativeAmbientPalette.artwork(pixels: $0, width: 20, height: 20) }
    }

    private static func color(_ pixel: (Int, Int) -> [UInt8]) -> NativeAmbientColor? {
        palette(pixel)?.primary
    }

    private static func testArtwork() {
        let blue = color { x, y in
            if x < 3 || y < 3 || x >= 17 || y >= 17 { return [255, 255, 255, 255] }
            if y < 8 { return [20, 20, 20, 255] }
            return [40, 90, 190, 255]
        }!
        precondition(blue.blue > blue.green && blue.green > blue.red && blue.strength == 1)
        // The artwork straddles red's hue seam. Either half alone would
        // lose to the smaller green area.
        let red = color { x, _ in
            if x < 8 { return [15, 180, 25, 255] }
            return x < 14 ? [215, 24, 47, 255] : [210, 48, 25, 255]
        }!
        precondition(red.red > max(red.blue, red.green) * 3)
        let paper = color { x, y in
            if x == 8 && y < 4 { return [255, 0, 0, 255] }
            let level: UInt8 = y < 10 ? 20 : 240
            return [level, level, level, 255]
        }!
        precondition(paper.strength < 0.2 && paper.red == paper.green && paper.green == paper.blue)
        for gray: UInt8 in [0, 255] {
            let neutral = color { _, _ in [gray, gray, gray, 255] }!
            precondition(neutral.strength <= 0.06 && (0.34...0.66).contains(neutral.red))
            // A small printed motif should survive a mostly black or white cover.
            let motif = color { x, y in
                (8..<11).contains(x) && (8..<11).contains(y) ? [20, 94, 202, 255] : [gray, gray, gray, 255]
            }!
            precondition(motif.blue > motif.red && motif.strength == 1)
        }
        let ink = color { x, _ in x < 15 ? [19, 28, 42, 255] : [190, 80, 40, 255] }!
        precondition(ink.red > ink.blue)
        let pastel = color { _, _ in [160, 184, 199, 255] }!
        precondition(pastel.blue > pastel.red && pastel.blue - pastel.red < 0.3)
        precondition(color { _, _ in [0, 0, 0, 0] } == nil)

        let illustrated = palette { x, _ in
            x < 5 ? [26, 95, 207, 255] : [244, 227, 210, 255]
        }!
        precondition(illustrated.primary.blue > illustrated.primary.red + 0.8)
        let split = palette { x, _ in x < 12 ? [21, 83, 164, 255] : [230, 114, 18, 255] }!
        precondition(split.primary.blue > split.primary.red)
        precondition(split.accent!.red > split.accent!.blue)
        let shades = palette { x, _ in x < 10 ? [215, 24, 47, 255] : [210, 48, 25, 255] }!
        precondition(shades.accent == nil)
        let logo = palette { x, y in x < 4 && y < 4 ? [240, 80, 20, 255] : [40, 80, 145, 255] }!
        precondition(logo.accent == nil)
        let single = [UInt8](arrayLiteral: 210, 40, 25, 255).withUnsafeBytes {
            NativeAmbientPalette.artwork(pixels: $0, width: 1, height: 1)
        }
        precondition(single != nil && single?.accent == nil)
    }

    private static func testFields() {
        let covers = (0..<5000).map { NativeVisibleCover(path: "art-\($0)", version: "a") }
        let grid = NativeAmbientShelf(covers: covers, columns: 3, top: 50, stride: 100)
        precondition(grid.fields(offset: 50, height: 300) == Array(covers.prefix(9)))
        precondition(grid.fields(offset: 5050, height: 300) == Array(covers[150..<159]))
        let wide = NativeAmbientShelf(covers: covers, columns: 6, top: 0, stride: 100)
        let fields = wide.fields(offset: 0, height: 300)
        precondition(fields.count == 9 && fields.last == covers[16])
        let list = NativeAmbientShelf(covers: [covers[0], nil, covers[2]], columns: 1, top: 0, stride: 86)
        precondition(list.fields(offset: 86, height: 86).isEmpty)
        precondition(list.fields(offset: 172, height: 86) == Array(repeating: covers[2], count: 9))
    }

    private static func testRecents() throws {
        let books = try (0..<100).map { i -> LibraryBook in
            let json = #"{"id":"\#(i)","title":"","authors":"","formats":"","size":"","coverPath":"\#(i)","progress":0,"favorite":false,"readingStatus":0,"collectionIds":[],"updatedAt":"\#(i % 7)","createdAt":"","tags":"","category":""}"#
            return try JSONDecoder().decode(LibraryBook.self, from: Data(json.utf8))
        }
        let expected = books.sorted { $0.updatedAt == $1.updatedAt ? $0.id < $1.id : $0.updatedAt > $1.updatedAt }
        precondition(NativeAmbientShelf.recentCovers(in: books) == expected.prefix(18).compactMap { NativeVisibleCover($0) })
    }

    private final class Counter { var decodes = 0 }

    private static func testSampling() async {
        let counter = Counter()
        let sample = NativeAmbientColor(red: 0.3, green: 0.6, blue: 0.9)
        let sampler = NativeAmbientSampler { _ in
            counter.decodes += 1
            return NativeCoverPalette(primary: sample, accent: sample)
        }
        let a = NativeVisibleCover(path: "art", version: "a")
        let b = NativeVisibleCover(path: "art", version: "b")
        async let fields = sampler.regional(Array(repeating: a, count: 9))
        async let fallback = sampler.fallback([a])
        let (grid, single) = await (fields, fallback)
        precondition(grid.count == 9 && single == [sample] && counter.decodes == 1)
        let detail = await sampler.palette(a)
        precondition(detail?.accent == sample && counter.decodes == 1)
        _ = await sampler.regional([b])
        precondition(counter.decodes == 2)
        for index in 0..<NativeAmbientSampler.capacity {
            _ = await sampler.regional([NativeVisibleCover(path: "other-\(index)", version: "v1")])
        }
        _ = await sampler.regional([a])
        precondition(counter.decodes == NativeAmbientSampler.capacity + 3)
    }

    private static func testNeutralFields() async {
        let gray = NativeAmbientColor(red: 0.5, green: 0.5, blue: 0.5, strength: 0.06)
        let red = NativeAmbientColor(red: 1, green: 0, blue: 0)
        let blue = NativeAmbientColor(red: 0, green: 0, blue: 1)
        let sampler = NativeAmbientSampler { path in
            ["r": red, "b": blue, "g": gray][path].map { NativeCoverPalette(primary: $0) }
        }
        let covers = ["r", "g", "g", "g", "g", "missing", "g", "g", "b"].map { NativeVisibleCover(path: $0, version: "1") }
        let fields = await sampler.regional(covers)
        precondition(fields.count == 9 && fields[0] == red && fields[8] == blue)
        precondition(fields[1].red == 1 && fields[5].blue == 1 && fields[7].blue == 1)
        precondition(fields[4].strength < fields[1].strength && fields[1].strength < red.strength)
        let mono = await sampler.regional([covers[1], covers[1]])
        precondition(mono == [gray, gray])
    }

    static func main() async throws {
        try testRecents()
        await testNeutralFields()
        testArtwork()
        testFields()
        await testSampling()
        print("Native ambient artwork, shelf geometry and cache checks passed.")
    }
}
