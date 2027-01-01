import SwiftUI
import UIKit

@MainActor
final class NativeAmbientState: ObservableObject {
    private static let cacheKey = "libzora.ambient.lastPalette.v3"

    private struct CachedPalette: Codable, Equatable {
        let visible: [NativeAmbientColor]
        let fallback: [NativeAmbientColor]
    }

    @Published var visibleColors: [NativeAmbientColor] = [] {
        didSet { if !restoring && oldValue != visibleColors { schedulePersistence() } }
    }
    @Published var fallbackColors: [NativeAmbientColor] = [] {
        didSet { if !restoring && oldValue != fallbackColors { schedulePersistence() } }
    }
    private(set) var sampler = NativeAmbientSampler()
    private var persistence: Task<Void, Never>?
    private var restoring = false

    var colors: [NativeAmbientColor] {
        visibleColors.isEmpty ? fallbackColors : visibleColors
    }

    init() {
        guard let data = UserDefaults.standard.data(forKey: Self.cacheKey),
              let cached = try? JSONDecoder().decode(CachedPalette.self, from: data) else { return }
        restoring = true
        visibleColors = cached.visible
        fallbackColors = cached.fallback
        restoring = false
    }

    func clear() {
        restoring = true
        if !visibleColors.isEmpty { visibleColors = [] }
        if !fallbackColors.isEmpty { fallbackColors = [] }
        restoring = false
        persistence?.cancel()
        sampler = NativeAmbientSampler()
        UserDefaults.standard.removeObject(forKey: Self.cacheKey)
    }

    // Persist only a settled palette. Off-screen covers, filenames and the
    // sampling cache stay in memory and are never added to user defaults.
    private func schedulePersistence() {
        persistence?.cancel()
        persistence = Task { [weak self] in
            do { try await Task.sleep(nanoseconds: 450_000_000) } catch { return }
            self?.persistCache()
        }
    }

    private func persistCache() {
        if visibleColors.isEmpty && fallbackColors.isEmpty {
            UserDefaults.standard.removeObject(forKey: Self.cacheKey)
            return
        }
        let payload = CachedPalette(visible: visibleColors, fallback: fallbackColors)
        if let data = try? JSONEncoder().encode(payload) {
            UserDefaults.standard.set(data, forKey: Self.cacheKey)
        }
    }
}

extension NativeAmbientColor {
    var color: Color { Color(red: red, green: green, blue: blue) }
}

extension NativeAmbientPalette {
    static let fieldCenters: [UnitPoint] = (0..<9).map {
        UnitPoint(x: (Double($0 % 3) + 0.5) / 3, y: (Double($0 / 3) + 0.5) / 3)
    }

    // Keep each field close to its own cell even on a tall phone. Sharing
    // the geometry keeps reader transition snapshots aligned with SwiftUI.
    static func radii(size: CGSize, count: Int) -> CGSize {
        if count == 9 { return CGSize(width: size.width * 0.39, height: size.height * 0.39) }
        let radius = max(size.width * 0.55, size.height * 0.30)
        return CGSize(width: radius, height: radius)
    }

    /// Renders the same ambient wash as `NativeAmbientWash` into a UIImage so
    /// UIKit transition snapshots (3D book close, widget slide handoffs) keep
    /// the colorful wash over opaque Metal reader pixels.
    static func renderWashImage(colors: [NativeAmbientColor], size: CGSize) -> UIImage? {
        guard !colors.isEmpty, size.width > 1, size.height > 1 else { return nil }
        let format = UIGraphicsImageRendererFormat()
        format.scale = 1
        format.opaque = false
        return UIGraphicsImageRenderer(size: size, format: format).image { context in
            let cg = context.cgContext
            let colorSpace = CGColorSpaceCreateDeviceRGB()
            let middle = colors[colors.count / 2]
            let linearColors: [CGColor] = [
                UIColor(red: colors[0].red, green: colors[0].green, blue: colors[0].blue, alpha: 0.12 * colors[0].strength).cgColor,
                UIColor(red: middle.red, green: middle.green, blue: middle.blue, alpha: 0.10 * middle.strength).cgColor,
                UIColor(red: colors[colors.count - 1].red, green: colors[colors.count - 1].green, blue: colors[colors.count - 1].blue, alpha: 0.12 * colors[colors.count - 1].strength).cgColor
            ]
            let linearLocations: [CGFloat] = [0, 0.5, 1]
            if let linear = CGGradient(colorsSpace: colorSpace, colors: linearColors as CFArray, locations: linearLocations) {
                cg.drawLinearGradient(
                    linear,
                    start: .zero,
                    end: CGPoint(x: size.width, y: size.height),
                    options: [.drawsBeforeStartLocation, .drawsAfterEndLocation]
                )
            }
            let radii = radii(size: size, count: colors.count)
            let anchors = colors.count == 9 ? fieldCenters : [
                UnitPoint(x: 0.15, y: 0.12), UnitPoint(x: 0.85, y: 0.4),
                UnitPoint(x: 0.15, y: 0.72), UnitPoint(x: 0.8, y: 0.95)
            ]
            let radialLocations: [CGFloat] = [0, 0.55, 1]
            for (index, item) in colors.enumerated() {
                let anchor = anchors[index % anchors.count]
                let center = CGPoint(x: size.width * anchor.x, y: size.height * anchor.y)
                let radialColors: [CGColor] = [
                    UIColor(red: item.red, green: item.green, blue: item.blue, alpha: 0.9 * item.strength).cgColor,
                    UIColor(red: item.red, green: item.green, blue: item.blue, alpha: 0.62 * item.strength).cgColor,
                    UIColor(red: item.red, green: item.green, blue: item.blue, alpha: 0).cgColor
                ]
                if let radial = CGGradient(colorsSpace: colorSpace, colors: radialColors as CFArray, locations: radialLocations) {
                    cg.saveGState()
                    cg.translateBy(x: center.x, y: center.y)
                    cg.scaleBy(x: radii.width, y: radii.height)
                    cg.drawRadialGradient(radial, startCenter: .zero, startRadius: 0, endCenter: .zero, endRadius: 1, options: [])
                    cg.restoreGState()
                }
            }
        }
    }
}

/// Screen-anchored fields use the library palette, independent of scroll geometry.
struct NativeAmbientWash: View {
    @EnvironmentObject private var store: NativeStore
    var colorsOverride: [NativeAmbientColor]? = nil
    var body: some View {
        NativeAmbientWashBody(ambient: store.ambient, colorsOverride: colorsOverride)
    }
}

private struct NativeAmbientWashBody: View {
    @ObservedObject var ambient: NativeAmbientState
    let colorsOverride: [NativeAmbientColor]?
    var body: some View {
        GeometryReader { geometry in
            let colors = colorsOverride ?? ambient.colors
            if !colors.isEmpty {
                let radii = NativeAmbientPalette.radii(size: geometry.size, count: colors.count)
                let anchors = colors.count == 9 ? NativeAmbientPalette.fieldCenters : [
                    UnitPoint(x: 0.15, y: 0.12), UnitPoint(x: 0.85, y: 0.4),
                    UnitPoint(x: 0.15, y: 0.72), UnitPoint(x: 0.8, y: 0.95)
                ]
                let middle = colors[colors.count / 2]
                ZStack {
                    // A low-opacity base keeps the corners and the gaps between
                    // the radial fields tinted instead of fading to plain white.
                    LinearGradient(stops: [
                        .init(color: colors[0].color.opacity(0.12 * colors[0].strength), location: 0),
                        .init(color: middle.color.opacity(0.10 * middle.strength), location: 0.5),
                        .init(color: colors[colors.count - 1].color.opacity(0.12 * colors[colors.count - 1].strength), location: 1)
                    ], startPoint: .topLeading, endPoint: .bottomTrailing)
                    ForEach(Array(colors.enumerated()), id: \.offset) { index, color in
                        Circle().fill(RadialGradient(gradient: Gradient(stops: [
                            .init(color: color.color.opacity(0.9 * color.strength), location: 0),
                            .init(color: color.color.opacity(0.62 * color.strength), location: 0.55),
                            .init(color: color.color.opacity(0), location: 1)
                        ]), center: .center, startRadius: 0, endRadius: radii.width))
                            .frame(width: radii.width * 2, height: radii.width * 2)
                            .scaleEffect(x: 1, y: radii.height / max(1, radii.width))
                            .position(x: geometry.size.width * anchors[index % anchors.count].x,
                                      y: geometry.size.height * anchors[index % anchors.count].y)
                    }
                }
                .frame(width: geometry.size.width, height: geometry.size.height)
                .clipped()
                // Rasterize the 9 radial gradients into one Metal texture so
                // 120Hz shelf scrolling does not re-blend them every frame.
                .drawingGroup(opaque: false)
            }
        }.allowsHitTesting(false).accessibilityHidden(true)
    }
}

struct NativeAmbientBackground: View {
    @EnvironmentObject private var store: NativeStore
    let fallback: Color
    let colorsOverride: [NativeAmbientColor]?
    init(fallback: Color = NativeTheme.page, colorsOverride: [NativeAmbientColor]? = nil) {
        self.fallback = fallback; self.colorsOverride = colorsOverride
    }
    var body: some View {
        NativeAmbientBackgroundBody(
            colorfulMode: store.isColorfulModeActive,
            animateChanges: !store.launchBrandActive && !store.preparingLibrary,
            ambient: store.ambient,
            fallback: fallback,
            colorsOverride: colorsOverride)
    }
}

private struct NativeAmbientBackgroundBody: View {
    @Environment(\.colorScheme) private var scheme
    let colorfulMode: Bool
    @Environment(\.accessibilityReduceMotion) private var reduceMotion
    let animateChanges: Bool
    @ObservedObject var ambient: NativeAmbientState
    let fallback: Color
    let colorsOverride: [NativeAmbientColor]?
    var body: some View {
        let colors = colorsOverride ?? ambient.colors
        ZStack {
            fallback
            if colorfulMode && !colors.isEmpty {
                NativeAmbientWash(colorsOverride: colors).opacity(scheme == .dark ? 0.28 : 0.36)
            }
        }.animation(animateChanges && !reduceMotion ? .easeInOut(duration: 0.4) : nil, value: colors)
            .ignoresSafeArea().allowsHitTesting(false).accessibilityHidden(true)
    }
}

/// A detail page owns its wash. Never show the previous book or the shelf's
/// cached palette while the current artwork is loading or missing.
struct NativeBookDetailBackground: View {
    @EnvironmentObject private var store: NativeStore
    @Environment(\.colorScheme) private var scheme
    @Environment(\.accessibilityReduceMotion) private var reduceMotion
    let cover: NativeVisibleCover?
    let wide: Bool
    @State private var loaded: NativeVisibleCover?
    @State private var palette: NativeCoverPalette?

    var body: some View {
        let source = store.isColorfulModeActive ? cover : nil
        let current = source != nil && loaded == source ? palette : nil
        ZStack {
            NativeTheme.page
            if let current {
                GeometryReader { geometry in
                    let dark = scheme == .dark
                    let primary = current.primary
                    let accent = current.accent ?? primary
                    let radius = min(geometry.size.width * 0.88, 420)
                    // Twin pools of colour frame the cover. Let the tint recede
                    // into the paper behind the synopsis and the metadata.
                    ZStack {
                        LinearGradient(colors: [primary.color.opacity(0.16), primary.color.opacity(0.025),
                                                accent.color.opacity(0.10)], startPoint: .top, endPoint: .bottom)
                            .opacity(primary.strength)
                        RadialGradient(colors: [primary.color.opacity((dark ? 0.32 : 0.48) * primary.strength),
                                                primary.color.opacity(0)],
                                       center: UnitPoint(x: wide ? 0.04 : 0.16, y: 0.16),
                                       startRadius: 0, endRadius: radius)
                        RadialGradient(colors: [accent.color.opacity((dark ? 0.25 : 0.40) * accent.strength),
                                                accent.color.opacity(0)],
                                       center: UnitPoint(x: wide ? 0.31 : 0.87, y: 0.30),
                                       startRadius: 0, endRadius: radius * 0.82)
                    }
                }
                .transition(.opacity)
            }
        }
        .ignoresSafeArea().allowsHitTesting(false).accessibilityHidden(true)
        .animation(reduceMotion || source == nil ? nil : .easeOut(duration: 0.28), value: current)
        .task(id: source) {
            guard let source else { loaded = nil; palette = nil; return }
            let sampler = store.ambient.sampler
            let result = await sampler.palette(source)
            guard !Task.isCancelled, store.isColorfulModeActive, sampler === store.ambient.sampler else { return }
            palette = result
            loaded = source
        }
    }
}

@MainActor
extension NativeStore {
    /// Stored preferences are not entitlements. Keep the selection on
    /// downgrade, but never start sampling or render ambient color until
    /// the current account is eligible again.
    var isColorfulModeActive: Bool { memberPerksUnlocked && preferences.colorfulMode }

    func setColorfulMode(_ enabled: Bool) {
        guard memberPerksUnlocked else { return }
        var value = preferences
        value.colorfulMode = enabled
        setPreferences(value)
    }

    /// The cached palette can appear immediately. A first-time extraction
    /// warms the shelf in the background, never gating a usable destination.
    func startInitialAmbientPreparation(viewport: CGSize) {
        initialAmbientTask?.cancel()
        guard isColorfulModeActive else {
            ambient.clear()
            initialAmbientTask = nil
            return
        }
        guard !library.isEmpty else {
            ambient.clear()
            initialAmbientTask = nil
            return
        }

        let fallback = ambientFallbackCovers
        var fields: [NativeVisibleCover] = []
        if !preferences.collectionsView {
            let sorted = NativeBookOrder.sorted(library, sort: preferences.sort)
            let displayed: [LibraryBook] = preferences.stackBookSeries && !preferences.listView
                ? NativeBookSeries.entries(sorted).compactMap { entry in
                    switch entry {
                    case .book(let book): return book
                    case .series(let series): return frontBook(for: series)
                    }
                }
                : sorted
            let effectiveWidth = viewport.width > 10 ? viewport.width : viewportRect.width
            let effectiveHeight = viewport.height > 100 ? max(1, viewport.height - 49) : max(1, viewportRect.height - 49)
            let pageWidth = NativeAdaptiveLayout.pageWidth(viewportWidth: effectiveWidth)
            let hasContinue = continueBookId.flatMap { id in library.first { $0.id == id } } != nil
            let headerHeight: CGFloat = 124 + (hasContinue ? 92 : 0)
            let listView = preferences.listView
            let gallery = preferences.galleryMode && !listView
            let cols = listView ? 1 : max(1, NativeBookShelf.columnCount(pageWidth: pageWidth))
            let coverW = NativeBookShelf.coverWidth(pageWidth: pageWidth)
            let rowStride: CGFloat = listView ? 86 : coverW * 1.45 + (gallery ? 18 : 74)
            fields = NativeAmbientShelf(covers: displayed.map { NativeVisibleCover($0) }, columns: cols,
                                        top: headerHeight, stride: rowStride)
                .fields(offset: 0, height: effectiveHeight)
        }

        let sampler = ambient.sampler
        let task = Task { @MainActor [weak self] in
            let regional = await sampler.regional(fields)
            let colors = await sampler.fallback(fallback)
            guard let self, !Task.isCancelled else { return }
            defer { self.initialAmbientTask = nil }
            guard self.isColorfulModeActive, self.ambient.sampler === sampler else { return }
            if self.ambient.fallbackColors != colors {
                self.ambient.fallbackColors = colors
            }
            // Never overwrite a newer shelf position with the launch estimate.
            if self.preparingLibrary && !regional.isEmpty && self.ambient.visibleColors != regional {
                self.ambient.visibleColors = regional
            }
        }
        initialAmbientTask = task
    }
}
