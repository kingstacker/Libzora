import Foundation

@main
struct NativeAmbientLogicTests {
    private static func color(_ pixel: (Int, Int) -> [UInt8]) -> NativeAmbientColor? {
        var rgba: [UInt8] = []
        for y in 0..<20 {
            for x in 0..<20 { rgba += pixel(x, y) }
        }
        return rgba.withUnsafeBytes { NativeAmbientPalette.dominant(pixels: $0, width: 20, height: 20) }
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
        let pastel = color { _, _ in [160, 184, 199, 255] }!
        precondition(pastel.blue > pastel.red && pastel.blue - pastel.red < 0.3)
        precondition(color { _, _ in [0, 0, 0, 0] } == nil)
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

    private final class Counter { var decodes = 0 }

    private static func testSampling() async {
        let counter = Counter()
        let sample = NativeAmbientColor(red: 0.3, green: 0.6, blue: 0.9)
        let sampler = NativeAmbientSampler { _ in
            counter.decodes += 1
            return sample
        }
        let a = NativeVisibleCover(path: "art", version: "a")
        let b = NativeVisibleCover(path: "art", version: "b")
        async let fields = sampler.regional(Array(repeating: a, count: 9))
        async let fallback = sampler.fallback([a])
        let (grid, single) = await (fields, fallback)
        precondition(grid.count == 9 && single == [sample] && counter.decodes == 1)
        _ = await sampler.regional([b])
        precondition(counter.decodes == 2)
        for index in 0..<NativeAmbientSampler.capacity {
            _ = await sampler.regional([NativeVisibleCover(path: "other-\(index)", version: "v1")])
        }
        _ = await sampler.regional([a])
        precondition(counter.decodes == NativeAmbientSampler.capacity + 3)
    }

    static func main() async {
        testArtwork()
        testFields()
        await testSampling()
        print("Native ambient artwork, shelf geometry and cache checks passed.")
    }
}
