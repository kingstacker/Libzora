import SwiftUI
import UIKit

/// The toolbar owns this view only during scrubbing. SwiftUI cancels both tasks on
/// dismissal; NativeStore forwards task cancellation to the managed request token.
struct NativeMangaScrubPreview: View {
    let store: NativeStore
    let sessionId: String
    @Binding var progress: Double
    let height: CGFloat
    @State private var sampledProgress: Double?
    @State private var image: UIImage?

    private struct Reply: Decodable { let image: Data? }

    var body: some View {
        ZStack {
            if let image {
                Image(uiImage: image).resizable().scaledToFit()
                    .accessibilityLabel(L("漫画预览"))
                    .accessibilityIdentifier("reader.mangaThumbnail")
            }
        }
        .frame(width: height * 0.78, height: height)
        .padding(6)
        .modifier(NativeLiquidGlassSurface.readerToolbar(shape: RoundedRectangle(cornerRadius: 12)))
        .opacity(image == nil ? 0 : 1)
        .offset(y: -height - 22)
        .allowsHitTesting(false)
        .task(id: sessionId) {
            // Sample, rather than debounce, so an uninterrupted drag still shows pages.
            while !Task.isCancelled {
                if sampledProgress != progress { sampledProgress = progress }
                do { try await Task.sleep(nanoseconds: 90_000_000) } catch { return }
            }
        }
        .task(id: sampledProgress) {
            guard let sample = sampledProgress else { return }
            let result: Reply? = try? await store.request("reader.mangaThumbnail",
                ["sessionId": sessionId, "progress": sample])
            guard !Task.isCancelled, sample == sampledProgress else { return }
            image = result?.image.flatMap { UIImage(data: $0) }
        }
    }
}
