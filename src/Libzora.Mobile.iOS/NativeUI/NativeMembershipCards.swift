import SwiftUI

/// The account summary only describes the catalog. Eligibility, actions and
/// localized StoreKit prices still live on the existing plan detail pages.
struct NativeMembershipCards: View {
    @Environment(\.dynamicTypeSize) private var textSize
    @ScaledMetric(relativeTo: .headline) private var columnWidth: CGFloat = 138
    let currentPlan: NativeMembershipPlan?
    var trialCloudBytes: Int64? = nil
    var trialDays: Int? = nil
    let select: (NativeMembershipPlan) -> Void

    private var companionPlans: [NativeMembershipPlan] {
        NativeMembershipPlan.allCases.filter { $0.presentation == .compact }
    }

    var body: some View {
        VStack(spacing: 12) {
            ForEach(NativeMembershipPlan.allCases.filter { $0.presentation == .readingPass }) { plan in
                card(plan)
            }
            ForEach(Array(stride(from: 0, to: companionPlans.count, by: 2)), id: \.self) { start in
                companionRow(Array(companionPlans.dropFirst(start).prefix(2)))
            }
        }
    }

    @ViewBuilder
    private func companionRow(_ plans: [NativeMembershipPlan]) -> some View {
        if #available(iOS 16.0, *), !textSize.isAccessibilitySize {
            ViewThatFits(in: .horizontal) {
                HStack(alignment: .top, spacing: 10) {
                    ForEach(plans) { plan in
                        card(plan).frame(minWidth: columnWidth, idealWidth: columnWidth, maxWidth: .infinity)
                    }
                }
                stacked(plans)
            }
        } else {
            stacked(plans)
        }
    }

    private func stacked(_ plans: [NativeMembershipPlan]) -> some View {
        VStack(spacing: 10) {
            ForEach(plans) { plan in card(plan) }
        }
    }

    private func card(_ plan: NativeMembershipPlan) -> some View {
        let cloudCaption = plan == .trial ? trialCloudBytes.map {
            L("{0} 官方云空间", NativeOfficialCloudStorage.formatBytes($0, locale: NativeLocalization.locale))
        } : nil
        let title = plan == .trial ? trialDays.map { L("{0} 天试用", $0) } ?? plan.cardTitle : plan.cardTitle
        return Button { select(plan) } label: {
            NativeMembershipPlanCard(plan: plan, title: title, current: currentPlan == plan, subtitle: cloudCaption ?? plan.cardSubtitle)
        }
        .buttonStyle(.plain)
        .accessibilityLabel(title)
        .accessibilityHint(cloudCaption ?? "")
        .accessibilityValue(currentPlan == plan ? L("当前方案") : "")
        .accessibilityIdentifier("membership.plan.\(plan.rawValue)")
    }
}

private struct NativeMembershipPlanCard: View {
    @Environment(\.colorScheme) private var scheme
    @Environment(\.colorSchemeContrast) private var contrast
    @Environment(\.dynamicTypeSize) private var textSize
    @Environment(\.nativeUiFont) private var uiFont
    @ScaledMetric(relativeTo: .title) private var passTextWidth: CGFloat = 171
    @ScaledMetric(relativeTo: .headline) private var compactHeight: CGFloat = 82
    let plan: NativeMembershipPlan
    let title: String
    let current: Bool
    let subtitle: String

    private var paper: Color {
        scheme == .dark ? Color(red: 0.114, green: 0.114, blue: 0.110)
                        : Color(red: 0.989, green: 0.983, blue: 0.967)
    }

    private var outline: Color {
        NativeTheme.ink.opacity(contrast == .increased ? 0.63 : (scheme == .dark ? 0.31 : 0.16))
    }

    var body: some View {
        Group {
            switch plan.presentation {
            case .readingPass: readingPass
            case .compact: compact
            }
        }
        .contentShape(Rectangle())
    }

    private var readingPass: some View {
        let shape = RoundedRectangle(cornerRadius: 21, style: .continuous)
        return VStack(alignment: .leading, spacing: 10) {
            Text("LIBZORA · READING PASS")
                .font(.system(.caption2, design: .monospaced))
                .tracking(1.25)
                .foregroundStyle(NativeTheme.secondary)
                .fixedSize(horizontal: false, vertical: true)
                .accessibilityHidden(true)

            if #available(iOS 16.0, *), !textSize.isAccessibilitySize {
                ViewThatFits(in: .horizontal) {
                    HStack(alignment: .center, spacing: 10) {
                        passTitle.frame(minWidth: passTextWidth, idealWidth: passTextWidth,
                                        maxWidth: .infinity, alignment: .leading)
                        NativeReadingPassSpines()
                            .stroke(NativeTheme.ink.opacity(0.82),
                                    style: StrokeStyle(lineWidth: 0.85, lineCap: .round, lineJoin: .round))
                            .frame(width: 83, height: 63)
                            .accessibilityHidden(true)
                    }
                    .frame(minHeight: 66)
                    passTitle
                }
            } else {
                passTitle
            }

            Rectangle().fill(outline)
                .frame(height: 1)
                .accessibilityHidden(true)
            cardFooter
        }
        .padding(.horizontal, 19)
        .padding(.vertical, 17)
        .frame(maxWidth: .infinity, alignment: .leading)
        .background {
            shape.fill(paper)
                .overlay { shape.strokeBorder(NativeTheme.ink, lineWidth: 1.25) }
                .overlay {
                    RoundedRectangle(cornerRadius: 16, style: .continuous)
                        .strokeBorder(outline, lineWidth: 0.65)
                        .padding(5)
                }
        }
    }

    private var passTitle: some View {
        VStack(alignment: .leading, spacing: 6) {
            Text(plan.title)
                .font(NativeTheme.font(31, relativeTo: .title, useSystem: uiFont == 1).weight(.semibold))
                .foregroundStyle(NativeTheme.ink)
                .fixedSize(horizontal: false, vertical: true)
            if current { currentBadge }
        }
    }

    private var compact: some View {
        let shape = RoundedRectangle(cornerRadius: 17, style: .continuous)
        return VStack(alignment: .leading, spacing: 5) {
            compactHeading
            cardFooter
        }
        .padding(.horizontal, 14)
        .padding(.vertical, 12)
        .frame(maxWidth: .infinity, minHeight: compactHeight, alignment: .leading)
        .background {
            shape.fill(paper)
                .overlay { shape.strokeBorder(outline, lineWidth: 0.8) }
        }
    }

    @ViewBuilder
    private var compactHeading: some View {
        if current, #available(iOS 16.0, *), !textSize.isAccessibilitySize {
            ViewThatFits(in: .horizontal) {
                HStack(spacing: 6) {
                    compactTitle.fixedSize()
                    Spacer(minLength: 0)
                    currentBadge.fixedSize()
                }
                stackedHeading
            }
        } else {
            stackedHeading
        }
    }

    private var stackedHeading: some View {
        VStack(alignment: .leading, spacing: 4) {
            compactTitle
            if current { currentBadge }
        }
    }

    private var compactTitle: some View {
        Text(title)
            .font(NativeTheme.font(18, relativeTo: .headline, useSystem: uiFont == 1))
            .foregroundStyle(NativeTheme.ink)
            .fixedSize(horizontal: false, vertical: true)
    }

    private var currentBadge: some View {
        Text(L("当前方案"))
            .font(NativeTheme.font(11, relativeTo: .caption2, useSystem: uiFont == 1))
            .foregroundStyle(NativeTheme.secondary)
            .fixedSize(horizontal: false, vertical: true)
            .padding(.horizontal, 7)
            .padding(.vertical, 3)
            .background(NativeTheme.ink.opacity(scheme == .dark ? 0.11 : 0.065), in: Capsule())
    }

    private var cardFooter: some View {
        HStack(alignment: .lastTextBaseline, spacing: 6) {
            Text(subtitle)
                .font(NativeTheme.font(12, relativeTo: .footnote, useSystem: uiFont == 1))
                .fixedSize(horizontal: false, vertical: true)
            Spacer(minLength: 0)
            Image(systemName: "chevron.forward")
                .font(.system(size: 11, weight: .semibold))
                .accessibilityHidden(true)
        }
        .foregroundStyle(NativeTheme.secondary)
    }
}

/// Slim shelves and four book spines on the pass, independent of the card text.
private struct NativeReadingPassSpines: Shape {
    func path(in rect: CGRect) -> Path {
        let sx = rect.width / 83
        let sy = rect.height / 63
        return Path { path in
            for (x, top, width) in [
                (5.0, 20.0, 12.0), (22.0, 11.0, 15.0), (42.0, 5.0, 13.0)
            ] {
                path.addRoundedRect(in: CGRect(x: x, y: top, width: width, height: 57 - top),
                                    cornerSize: CGSize(width: 1.5, height: 1.5))
                for y in [top + 8, top + 11, 52] {
                    path.move(to: CGPoint(x: x + 3, y: y))
                    path.addLine(to: CGPoint(x: x + width - 3, y: y))
                }
            }

            var volume = Path()
            volume.addRoundedRect(in: CGRect(x: 0, y: -41, width: 11, height: 41),
                                  cornerSize: CGSize(width: 1, height: 1))
            volume.move(to: CGPoint(x: 0, y: -37))
            volume.addLine(to: CGPoint(x: 11, y: -37))
            path.addPath(volume, transform: CGAffineTransform(translationX: 70, y: 57).rotated(by: -.pi / 13))
            path.move(to: CGPoint(x: 1, y: 61))
            path.addLine(to: CGPoint(x: 82, y: 61))
        }.applying(CGAffineTransform(scaleX: sx, y: sy))
    }
}
