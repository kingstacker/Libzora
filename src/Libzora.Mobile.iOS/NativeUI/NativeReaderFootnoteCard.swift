import SwiftUI
import UIKit
import ImageIO

/// Places the note card next to the tapped reference. The anchor arrives in
/// the rendered reader surface's coordinate space, the same space the
/// selection toolbar maps from, so a single scale accounts for any difference
/// between the Avalonia viewport and the SwiftUI overlay.
enum NativeFootnoteCardLayout {
    static func width(in size: CGSize, isMedia: Bool = false) -> CGFloat {
        max(180, min(isMedia ? 460 : 360, size.width - 32))
    }

    static func center(anchor: ReaderFootnoteAnchor, cardHeight: CGFloat, in size: CGSize,
                       bottomInset: CGFloat, chromeVisible: Bool, isMedia: Bool = false) -> CGPoint {
        let width = width(in: size, isMedia: isMedia)
        let surfaceHeight = max(1, size.height - bottomInset)
        let scaleX = anchor.viewportWidth > 1 ? size.width / CGFloat(anchor.viewportWidth) : 1
        let scaleY = anchor.viewportHeight > 1 ? surfaceHeight / CGFloat(anchor.viewportHeight) : 1
        var x = CGFloat(anchor.x + anchor.width / 2) * scaleX
        if anchor.width <= 0 || anchor.viewportWidth <= 1 { x = size.width / 2 }
        let anchorTop = CGFloat(anchor.y) * scaleY
        let anchorBottom = CGFloat(anchor.y + anchor.height) * scaleY
        let minTop: CGFloat = chromeVisible ? 76 : 8
        let maxBottom = max(minTop + cardHeight, size.height - bottomInset - 8)
        let above = anchorTop - 10 - cardHeight
        let below = anchorBottom + 10
        var top: CGFloat
        if above >= minTop { top = above }
        else if below + cardHeight <= maxBottom { top = below }
        else { top = min(max(minTop, below), max(minTop, maxBottom - cardHeight)) }
        top = min(max(minTop, top), max(minTop, maxBottom - cardHeight))
        let half = width / 2
        x = min(max(half + 8, x), max(half + 8, size.width - half - 8))
        return CGPoint(x: x, y: top + cardHeight / 2)
    }
}

struct NativeFootnoteCardHeightKey: PreferenceKey {
    static var defaultValue: CGFloat = 0
    static func reduce(value: inout CGFloat, nextValue: () -> CGFloat) {
        value = max(value, nextValue())
    }
}

private struct NativeFootnoteNoteHeightKey: PreferenceKey {
    static var defaultValue: CGFloat = 0
    static func reduce(value: inout CGFloat, nextValue: () -> CGFloat) {
        value = max(value, nextValue())
    }
}

struct NativeReaderFootnoteCard: View {
    @Environment(\.locale) private var uiLocale
    @Environment(\.nativeUiFont) private var uiFont
    @ScaledMetric(relativeTo: .body) private var noteFontSize: CGFloat = 15
    @ScaledMetric(relativeTo: .footnote) private var captionFontSize: CGFloat = 13
    let footnote: ReaderFootnote
    let cardWidth: CGFloat
    let close: () -> Void
    let jump: () -> Void
    let openMedia: () -> Void
    @State private var dragOffset: CGFloat = 0
    @State private var noteHeight: CGFloat = 0
    @State private var mediaDecodeFailed = false
    private static let maximumNoteHeight: CGFloat = 220
    private static let maximumMediaHeight: CGFloat = 220
    private static let maximumCaptionHeight: CGFloat = 88
    private var noteWidth: CGFloat { max(1, cardWidth - 28) }
    private var showsMediaPreview: Bool {
        footnote.isMedia
            && !mediaDecodeFailed
            && !(footnote.mediaPath?.isEmpty ?? true)
    }

    var body: some View {
        let _ = uiLocale
        let _ = uiFont

        VStack(alignment: .leading, spacing: 10) {
            HStack(spacing: 8) {
                Text(footnote.title)
                    .font(NativeTheme.font(12, relativeTo: .footnote))
                    .fontWeight(.semibold)
                    .foregroundStyle(NativeTheme.muted)
                Spacer(minLength: 8)
                if footnote.canJump {
                    Button(action: jump) {
                        Image(systemName: "arrow.up.right")
                            .font(.system(size: 13, weight: .semibold))
                            .frame(width: 30, height: 30)
                            .contentShape(Rectangle())
                    }
                    .buttonStyle(.plain)
                    .accessibilityLabel(footnote.isMedia ? L("定位图表") : L("定位原注"))
                    .accessibilityIdentifier("reader.footnote.jump")
                }
                Button(action: close) {
                    Image(systemName: "xmark")
                        .font(.system(size: 13, weight: .semibold))
                        .frame(width: 30, height: 30)
                        .contentShape(Rectangle())
                }
                .buttonStyle(.plain)
                .accessibilityLabel(footnote.isMedia ? L("关闭图表") : L("关闭注释"))
                .accessibilityIdentifier("reader.footnote.close")
            }
            if footnote.loading {
                HStack(spacing: 8) {
                    ProgressView().controlSize(.small)
                    Text(footnote.isMedia ? L("正在加载图表…") : L("正在查找注释…"))
                        .font(NativeTheme.font(14))
                        .foregroundStyle(NativeTheme.secondary)
                }
                .frame(maxWidth: .infinity, alignment: .leading)
                .padding(.vertical, 6)
            } else if showsMediaPreview, let mediaPath = footnote.mediaPath {
                VStack(alignment: .leading, spacing: 8) {
                    NativeFootnoteMediaPreview(
                        path: mediaPath,
                        kind: footnote.mediaKind ?? "image",
                        availableWidth: noteWidth,
                        maxHeight: Self.maximumMediaHeight,
                        onTap: openMedia,
                        onFailure: { mediaDecodeFailed = true })
                    if let text = footnote.text, !text.isEmpty {
                        if noteHeight > Self.maximumCaptionHeight {
                            ScrollView { captionText(text) }
                                .frame(height: Self.maximumCaptionHeight)
                        } else {
                            captionText(text)
                        }
                    }
                }
            } else if let text = footnote.text, !text.isEmpty {
                if noteHeight > Self.maximumNoteHeight {
                    // Short notes get a card that hugs the text; only a note
                    // taller than the cap falls back to an internal scroll view.
                    ScrollView { noteText(text) }
                        .frame(height: Self.maximumNoteHeight)
                } else {
                    noteText(text)
                }
            } else {
                Text(footnote.isMedia && mediaDecodeFailed
                     ? L("无法显示图表")
                     : (footnote.error ?? L("未找到注释内容")))
                    .font(NativeTheme.font(14))
                    .foregroundStyle(NativeTheme.secondary)
                    .frame(maxWidth: .infinity, alignment: .leading)
                    .padding(.vertical, 4)
            }
        }
        .padding(14)
        .background(alignment: .topLeading) {
            if let text = footnote.text, !text.isEmpty {
                Group {
                    if showsMediaPreview {
                        captionText(text)
                    } else {
                        noteText(text)
                    }
                }
                .fixedSize(horizontal: false, vertical: true)
                .frame(width: noteWidth, alignment: .leading)
                .background(GeometryReader { proxy in
                    Color.clear.preference(
                        key: NativeFootnoteNoteHeightKey.self,
                        value: proxy.size.height)
                })
                .hidden()
                .accessibilityHidden(true)
            }
        }
        .onPreferenceChange(NativeFootnoteNoteHeightKey.self) { height in
            if height > 0 { noteHeight = height }
        }
        .onChange(of: footnote.id) { _ in
            noteHeight = 0
            mediaDecodeFailed = false
        }
        .onChange(of: footnote.mediaPath) { _ in
            mediaDecodeFailed = false
        }
        .modifier(NativeFloatingSurface())
        .offset(y: dragOffset)
        .gesture(
            DragGesture(minimumDistance: 8)
                .onChanged { value in dragOffset = max(0, value.translation.height) }
                .onEnded { value in
                    if value.translation.height > 48 { close() }
                    else { withAnimation(.easeOut(duration: 0.15)) { dragOffset = 0 } }
                }
        )
        .accessibilityElement(children: .contain)
        .accessibilityIdentifier("reader.footnote.card")
    }

    private func noteText(_ text: String) -> some View {
        NativeFootnoteJustifiedText(text: text, width: noteWidth,
                                    font: NativeTheme.uiKitFont(noteFontSize),
                                    color: UIColor(NativeTheme.ink), lineSpacing: 5)
            .fixedSize(horizontal: false, vertical: true)
            .frame(width: noteWidth, alignment: .leading)
    }

    private func captionText(_ text: String) -> some View {
        NativeFootnoteJustifiedText(text: text, width: noteWidth,
                                    font: NativeTheme.uiKitFont(captionFontSize),
                                    color: UIColor(NativeTheme.secondary), lineSpacing: 4)
            .fixedSize(horizontal: false, vertical: true)
            .frame(width: noteWidth, alignment: .leading)
    }
}

/// SwiftUI Text cannot justify wrapped lines. Use TextKit only for the card's
/// plain text, retaining the existing SwiftUI sizing, scrolling and controls.
private struct NativeFootnoteJustifiedText: UIViewRepresentable {
    let text: String
    let width: CGFloat
    let font: UIFont
    let color: UIColor
    let lineSpacing: CGFloat

    func makeUIView(context: Context) -> NativeFootnoteTextView {
        let view = NativeFootnoteTextView()
        view.backgroundColor = .clear
        view.isEditable = false
        view.isSelectable = true
        view.isScrollEnabled = false
        view.dataDetectorTypes = []
        view.textContainerInset = .zero
        view.textContainer.lineFragmentPadding = 0
        view.setContentCompressionResistancePriority(.defaultLow, for: .horizontal)
        view.accessibilityIdentifier = "reader.footnote.text"
        return view
    }

    func updateUIView(_ view: NativeFootnoteTextView, context: Context) {
        let paragraph = NSMutableParagraphStyle()
        paragraph.alignment = .justified
        paragraph.baseWritingDirection = .natural
        // TextKit preserves word boundaries, with character fallback for a word
        // or URL wider than the column; no source text or offsets are rewritten.
        paragraph.lineBreakMode = .byWordWrapping
        paragraph.lineSpacing = lineSpacing
        let attributed = NSAttributedString(string: text, attributes: [
            .font: font, .foregroundColor: color, .paragraphStyle: paragraph,
        ])
        if view.attributedText?.isEqual(to: attributed) != true {
            view.attributedText = attributed
            view.accessibilityLabel = text
        }
        view.measuredWidth = width
        view.invalidateIntrinsicContentSize()
    }
}

private final class NativeFootnoteTextView: UITextView {
    var measuredWidth: CGFloat = 1

    // The card already knows its text width. Measuring with that same width
    // also supports iOS 15, before UIViewRepresentable.sizeThatFits existed,
    // and lets the hidden copy choose the existing short-note/scrolling cap.
    override var intrinsicContentSize: CGSize {
        let fitted = sizeThatFits(CGSize(width: max(1, measuredWidth),
                                        height: .greatestFiniteMagnitude))
        return CGSize(width: measuredWidth, height: ceil(fitted.height))
    }
}

private struct NativeFootnoteMediaPreview: View {
    let path: String
    let kind: String
    let availableWidth: CGFloat
    let maxHeight: CGFloat
    let onTap: () -> Void
    let onFailure: () -> Void

    @State private var loadedImage: UIImage?
    @State private var decodedPath: String?

    private var predictedSize: CGSize {
        guard let pixelSize = Self.imageSize(at: path),
              pixelSize.width > 0,
              pixelSize.height > 0 else {
            return CGSize(width: availableWidth, height: min(maxHeight, 140))
        }
        if kind == "table" {
            let scale = availableWidth / pixelSize.width
            let height = pixelSize.height * scale
            return CGSize(width: availableWidth, height: min(maxHeight, max(44, height)))
        }
        let scale = min(1.0, min(availableWidth / pixelSize.width, maxHeight / pixelSize.height))
        return CGSize(
            width: max(44, pixelSize.width * scale),
            height: max(44, pixelSize.height * scale))
    }

    private var isTableClipped: Bool {
        guard kind == "table",
              let pixelSize = Self.imageSize(at: path),
              pixelSize.width > 0 else {
            return false
        }
        return pixelSize.height * (availableWidth / pixelSize.width) > maxHeight
    }

    var body: some View {
        let boxSize = predictedSize
        Button(action: onTap) {
            ZStack(alignment: .top) {
                Color.clear
                if let image = loadedImage, decodedPath == path {
                    if kind == "table" {
                        Image(uiImage: image)
                            .resizable()
                            .aspectRatio(contentMode: .fit)
                            .frame(width: boxSize.width, alignment: .top)
                            .frame(width: boxSize.width, height: boxSize.height, alignment: .top)
                            .clipped()
                            .overlay(alignment: .bottom) {
                                if isTableClipped {
                                    LinearGradient(
                                        colors: [.clear, NativeTheme.surface.opacity(0.92)],
                                        startPoint: .top,
                                        endPoint: .bottom)
                                    .frame(height: 18)
                                    .allowsHitTesting(false)
                                }
                            }
                    } else {
                        Image(uiImage: image)
                            .resizable()
                            .aspectRatio(contentMode: .fit)
                            .frame(width: boxSize.width, height: boxSize.height)
                    }
                } else {
                    ProgressView()
                        .controlSize(.small)
                        .frame(width: boxSize.width, height: boxSize.height)
                }
            }
            .frame(width: boxSize.width, height: boxSize.height)
            .background(kind == "table" ? Color.clear : NativeTheme.surface)
            .clipShape(RoundedRectangle(cornerRadius: 8))
            .overlay {
                if kind != "table" {
                    RoundedRectangle(cornerRadius: 8)
                        .stroke(NativeTheme.divider, lineWidth: 0.5)
                }
            }
        }
        .buttonStyle(.plain)
        .frame(maxWidth: .infinity, alignment: .center)
        .accessibilityLabel(L("放大查看图表"))
        .accessibilityIdentifier("reader.footnote.media")
        .task(id: path) {
            let targetPath = path
            let maxPixelSize: CGFloat? = kind == "table" ? nil : 1200
            let decoded = await Task.detached(priority: .userInitiated) {
                Self.decode(targetPath, maxPixelSize: maxPixelSize)
            }.value
            guard !Task.isCancelled else { return }
            if let decoded {
                decodedPath = targetPath
                loadedImage = decoded
            } else {
                loadedImage = nil
                decodedPath = targetPath
                onFailure()
            }
        }
    }

    private nonisolated static func imageSize(at path: String) -> CGSize? {
        let url = URL(fileURLWithPath: path) as CFURL
        guard let source = CGImageSourceCreateWithURL(url, nil),
              let properties = CGImageSourceCopyPropertiesAtIndex(source, 0, nil) as? [CFString: Any],
              let rawWidth = (properties[kCGImagePropertyPixelWidth] as? NSNumber)?.doubleValue,
              let rawHeight = (properties[kCGImagePropertyPixelHeight] as? NSNumber)?.doubleValue,
              rawWidth > 0, rawHeight > 0 else { return nil }
        let exif = (properties[kCGImagePropertyOrientation] as? NSNumber)?.uint32Value ?? 1
        let swapped = exif >= 5 && exif <= 8
        return swapped
            ? CGSize(width: rawHeight, height: rawWidth)
            : CGSize(width: rawWidth, height: rawHeight)
    }

    private nonisolated static func decode(_ path: String, maxPixelSize: CGFloat?) -> UIImage? {
        let url = URL(fileURLWithPath: path) as CFURL
        guard let source = CGImageSourceCreateWithURL(url, nil) else { return nil }
        let properties = CGImageSourceCopyPropertiesAtIndex(source, 0, nil) as? [CFString: Any]
        let width = (properties?[kCGImagePropertyPixelWidth] as? NSNumber)?.doubleValue ?? 0
        let height = (properties?[kCGImagePropertyPixelHeight] as? NSNumber)?.doubleValue ?? 0
        let needsDownsample = maxPixelSize.map { max(width, height) > Double($0) } ?? false
        if needsDownsample, let maxPixelSize {
            let options: [CFString: Any] = [
                kCGImageSourceCreateThumbnailFromImageAlways: true,
                kCGImageSourceCreateThumbnailWithTransform: true,
                kCGImageSourceThumbnailMaxPixelSize: maxPixelSize,
            ]
            if let image = CGImageSourceCreateThumbnailAtIndex(source, 0, options as CFDictionary) {
                return UIImage(cgImage: image)
            }
        }
        guard let image = CGImageSourceCreateImageAtIndex(source, 0, nil) else { return nil }
        let exif = (properties?[kCGImagePropertyOrientation] as? NSNumber)?.uint32Value ?? 1
        return UIImage(cgImage: image, scale: 1, orientation: uiImageOrientation(exif))
    }

    private nonisolated static func uiImageOrientation(_ exif: UInt32) -> UIImage.Orientation {
        switch exif {
        case 2: return .upMirrored
        case 3: return .down
        case 4: return .downMirrored
        case 5: return .leftMirrored
        case 6: return .right
        case 7: return .rightMirrored
        case 8: return .left
        default: return .up
        }
    }
}
