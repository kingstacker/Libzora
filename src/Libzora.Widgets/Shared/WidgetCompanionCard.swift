#if os(iOS)
import SwiftUI
import WidgetKit

/// WidgetKit can discard the entire wash when the Home Screen is tinted.
struct KkCompanionBackdrop: View {
    let season: KkTreeSeason
    let character: ReadingCompanion
    @Environment(\.colorScheme) private var scheme
    @Environment(\.widgetRenderingMode) private var mode

    private var wash: Color {
        switch season {
        case .spring: return Color(red: 0.46, green: 0.69, blue: 0.51)
        case .summer: return Color(red: 0.29, green: 0.65, blue: 0.66)
        case .autumn: return Color(red: 0.89, green: 0.53, blue: 0.24)
        case .winter: return Color(red: 0.36, green: 0.57, blue: 0.78)
        }
    }

    var body: some View {
        ZStack {
            KkTheme.page(scheme)
            if mode == .fullColor {
                let dark = scheme == .dark
                LinearGradient(colors: [wash.opacity(dark ? 0.28 : 0.18), .clear,
                                        Color.orange.opacity(dark ? 0.03 : 0.06)],
                               startPoint: .topLeading, endPoint: .bottom)
                // The tree already has a local ground and shadow. Keep the
                // full-width hills only behind the two pet portraits.
                if character != .tree {
                    Canvas { context, size in
                        let w = size.width
                        let h = size.height
                        for layer in 0...1 {
                            let base = h * (layer == 0 ? 0.61 : 0.73)
                            let offset = h * (layer == 0 ? -0.10 : 0.08)
                            var ridge = Path()
                            ridge.move(to: CGPoint(x: 0, y: base + offset))
                            ridge.addCurve(to: CGPoint(x: w, y: base - offset),
                                           control1: CGPoint(x: w * 0.27, y: base + offset * 0.9),
                                           control2: CGPoint(x: w * 0.47, y: base - offset * 2.0))
                            ridge.addLine(to: CGPoint(x: w, y: h))
                            ridge.addLine(to: CGPoint(x: 0, y: h))
                            ridge.closeSubpath()
                            context.fill(ridge, with: .linearGradient(
                                Gradient(colors: [wash.opacity(dark ? 0.13 : 0.10), wash.opacity(0)]),
                                startPoint: CGPoint(x: 0, y: base), endPoint: CGPoint(x: 0, y: h * 0.95)))
                        }
                    }
                }
            }
        }
    }
}

struct KkCompanionCard: View {
    let profile: KkReadingTreeProfile
    let character: ReadingCompanion
    let language: WidgetLanguage
    let medium: Bool
    let hasData: Bool
    @Environment(\.colorScheme) private var scheme

    private var name: String {
        WidgetLocalization.companionName(character, language)
    }

    private var stage: String {
        character == .tree ? profile.localizedStageTitle(language) : profile.stage.petTitle(language)
    }

    private var hint: String {
        character == .tree ? profile.localizedNextHint(language) : profile.petHint(language)
    }

    private var today: String {
        "\(WidgetLocalization.todayLabel(language)) \(KkFormat.duration(profile.todaySeconds, language: language))"
    }

    private var total: String {
        let duration = KkFormat.localizedCompactHours(profile.totalSeconds, language: language)
        return "\(WidgetLocalization.totalShort(language)) \(duration)"
    }

    private var streak: String { WidgetLocalization.streakBadge(profile.streakDays, language) }
    private var scene: some View {
        KkReadingTreeCanvas(profile: profile, companion: character)
            .accessibilityHidden(true)
    }

    var body: some View {
        GeometryReader { proxy in
            if medium {
                HStack(spacing: 8) {
                    scene.frame(width: min(proxy.size.width * 0.48, proxy.size.height * 1.08))
                    if hasData {
                        details
                    } else {
                        Text(WidgetLocalization.openToReadShort(language))
                            .kkTitleFont(15).lineLimit(2).minimumScaleFactor(0.75)
                    }
                }
                .padding(.leading, 4).padding(.trailing, 18)
                .frame(width: proxy.size.width, height: proxy.size.height)
            } else {
                VStack(spacing: 0) {
                    scene
                    Text(hasData ? total : WidgetLocalization.openToReadShort(language))
                        .kkLabelFont(12, weight: .medium)
                        .monospacedDigit()
                        .padding(.horizontal, 14)
                        .padding(.bottom, 13)
                }
                .frame(width: proxy.size.width, height: proxy.size.height)
            }
        }
        .foregroundStyle(KkTheme.ink(scheme))
        .lineLimit(1)
        .minimumScaleFactor(0.70)
        .accessibilityElement(children: .ignore)
        .accessibilityLabel(Text(spokenSummary))
    }

    private var details: some View {
        VStack(alignment: .leading, spacing: 0) {
            HStack(spacing: 4) {
                Text(name).layoutPriority(1)
                if character != .tree {
                    Spacer(minLength: 0)
                    Text(today).monospacedDigit()
                }
            }
            .kkLabelFont(11, weight: .medium)
            .foregroundStyle(KkTheme.secondaryInk(scheme))
            Spacer(minLength: 3)
            Text(stage).kkTitleFont(23)
            Text(hint).kkBodyFont(11)
                .foregroundStyle(KkTheme.secondaryInk(scheme))
                .padding(.top, 4)
            if profile.nextStage != nil {
                KkProgressBar(progress: profile.stageProgress * 100, height: 3)
                    .padding(.top, 8)
            }
            Spacer(minLength: 5)
            HStack(spacing: 5) {
                Text(total)
                Spacer(minLength: 0)
                Text(streak)
            }
            .kkLabelFont(11, weight: .medium)
            .monospacedDigit()
        }
        .frame(maxWidth: .infinity, alignment: .leading)
        .padding(.vertical, 18)
    }

    private var spokenSummary: String {
        var parts = [WidgetLocalization.companionTitle(language), name]
        if !hasData {
            parts.append(WidgetLocalization.openToReadShort(language))
        } else {
            parts += [stage, hint]
            if character != .tree { parts.append(today) }
            parts += [total, streak]
        }
        return parts.joined(separator: ", ")
    }
}
#endif
