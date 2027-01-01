import SwiftUI

/// The account summary only describes the catalog. Eligibility, actions and
/// localized StoreKit prices still live on the existing plan detail pages.
struct NativeMembershipCards: View {
    @Environment(\.locale) private var uiLocale
    @Environment(\.dynamicTypeSize) private var textSize
    @ScaledMetric(relativeTo: .headline) private var columnWidth: CGFloat = 138
    let currentPlan: NativeMembershipPlan?
    let cloudPlans: [NativeMembershipPlan]
    let activeCloudProduct: NativeCloudStoreKitProduct?
    var showPaidPlans = true
    var trialDays: Int?
    var ownsLifetime = false
    var trialPreviouslyUsed = false
    var cloudUpgradePending = false
    let select: (NativeMembershipPlan) -> Void

    private var plans: [NativeMembershipPlan] {
        showPaidPlans ? NativeMembershipPlan.basePlans + cloudPlans : (ownsLifetime ? NativeMembershipPlan.basePlans : [.free, .trial])
    }
    private var companionPlans: [NativeMembershipPlan] { plans.filter { $0.presentation == .compact } }

    var body: some View {
        VStack(spacing: 10) {
            ForEach(plans.filter { $0.presentation == .readingPass }) { plan in
                card(plan)
            }
            companionGrid
        }
        // Retain clear pixels outside the first and last card inside the row.
        .padding(.vertical, 2)
        .padding(.horizontal, 2)
    }

    @ViewBuilder
    private var companionGrid: some View {
        // Pick one column count for the whole group. Never stack only the row
        // with the longer localized title or the newly appearing status.
        if #available(iOS 16.0, *), !textSize.isAccessibilitySize {
            ViewThatFits(in: .horizontal) {
                VStack(spacing: 10) {
                    ForEach(Array(stride(from: 0, to: companionPlans.count, by: 2)), id: \.self) { start in
                        HStack(spacing: 10) {
                            ForEach(Array(companionPlans.dropFirst(start).prefix(2))) { plan in
                                card(plan).frame(minWidth: columnWidth, idealWidth: columnWidth, maxWidth: .infinity)
                            }
                            if companionPlans.count - start == 1 {
                                Color.clear.frame(minWidth: columnWidth, idealWidth: columnWidth, maxWidth: .infinity)
                                    .accessibilityHidden(true)
                            }
                        }
                    }
                }
                stackedCompanions
            }
        } else {
            stackedCompanions
        }
    }

    private var stackedCompanions: some View {
        VStack(spacing: 10) {
            ForEach(companionPlans) { plan in card(plan) }
        }
    }

    private func card(_ plan: NativeMembershipPlan) -> some View {
        let title = plan.cardTitle(locale: uiLocale, trialDays: trialDays)
        let current = activeCloudProduct.map { plan.cloudProduct == $0 } ?? (currentPlan == plan)
        let badge = current ? L("当前方案") :
            plan == .lifetime && ownsLifetime ? L("已购") :
            plan == .trial && trialPreviouslyUsed ? L("已试用") :
            plan == .cloudPlus && cloudUpgradePending ? L("升级确认中") : nil
        return Button { select(plan) } label: {
            NativeMembershipPlanCard(plan: plan, title: title, current: current, subtitle: plan.cardSubtitle, badge: badge)
        }
        .buttonStyle(.plain)
        .accessibilityLabel(title)
        .accessibilityValue(badge ?? "")
        .accessibilityIdentifier("membership.plan.\(plan.rawValue)")
    }
}

private struct NativeMembershipPlanCard: View {
    @Environment(\.colorScheme) private var scheme
    @Environment(\.colorSchemeContrast) private var contrast
    @Environment(\.dynamicTypeSize) private var textSize
    @Environment(\.locale) private var uiLocale
    @Environment(\.nativeUiFont) private var uiFont
    @Environment(\.displayScale) private var displayScale
    @ScaledMetric(relativeTo: .title) private var passTextWidth: CGFloat = 171
    @ScaledMetric(relativeTo: .headline) private var compactHeight: CGFloat = 70
    let plan: NativeMembershipPlan
    let title: String
    let current: Bool
    let subtitle: String
    let badge: String?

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

    private func cardPaper<Content: View>(_ content: Content, cornerRadius: CGFloat) -> some View {
        let shape = RoundedRectangle(cornerRadius: cornerRadius, style: .continuous)
        let pixel = 1 / max(1, displayScale)
        return content
            .background { shape.fill(paper) }
            .overlay {
                // One continuous inset stroke, with a full pixel clear of the Form mask.
                shape.inset(by: pixel).strokeBorder(current ? NativeTheme.ink : outline,
                    lineWidth: current ? 1.6 : max(pixel, 0.8))
                    .allowsHitTesting(false)
            }
    }

    private var readingPass: some View {
        cardPaper(VStack(alignment: .leading, spacing: 8) {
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
                            .frame(width: 74, height: 56)
                            .accessibilityHidden(true)
                    }
                    .frame(minHeight: 58)
                    passTitle
                }
            } else {
                passTitle
            }

            Rectangle().fill(outline)
                .frame(height: 1)
                .accessibilityHidden(true)
            cardFooter(subtitle)
        }
        .padding(.horizontal, 18)
        .padding(.vertical, 14)
        .frame(maxWidth: .infinity, alignment: .leading), cornerRadius: 20)
    }

    private var passTitle: some View {
        VStack(alignment: .leading, spacing: 6) {
            Text(title)
                .font(NativeTheme.font(27, relativeTo: .title, useSystem: uiFont == 1).weight(.semibold))
                .foregroundStyle(NativeTheme.ink)
                .fixedSize(horizontal: false, vertical: true)
            if let badge { currentBadge(badge) }
        }
    }

    private var compact: some View {
        cardPaper(
            compactSizing
                .hidden().accessibilityHidden(true).allowsHitTesting(false)
                .overlay {
                    VStack(alignment: .leading, spacing: 0) {
                        compactHeading
                        Spacer(minLength: 5)
                        cardFooter(subtitle)
                    }
                    .frame(maxWidth: .infinity, alignment: .topLeading)
                }
                .padding(.horizontal, 14)
                .padding(.vertical, 12)
                .frame(maxWidth: .infinity, minHeight: compactHeight, alignment: .leading),
            cornerRadius: 17)
    }

    /// All four cards reserve the same measured title, status and footer
    /// heights at the same column width. This reference is strictly visual:
    /// neither VoiceOver nor hit testing sees any of its placeholder text.
    /// Include every state so a refresh or long badge never resizes the grid.
    private var compactSizing: some View {
        let candidates = NativeMembershipPlan.allCases.filter { $0.presentation == .compact }
        let statuses = [L("当前方案"), L("已试用"), L("升级确认中")]
        return VStack(alignment: .leading, spacing: 5) {
            VStack(alignment: .leading, spacing: 4) {
                ZStack(alignment: .topLeading) {
                    ForEach(candidates) { compactTitle($0.cardTitle(locale: uiLocale, trialDays: 30)) }
                }
                ZStack(alignment: .topLeading) {
                    ForEach(statuses.indices, id: \.self) { currentBadge(statuses[$0]) }
                }
            }
            ZStack(alignment: .topLeading) {
                ForEach(candidates) { cardFooter($0.cardSubtitle) }
            }
        }
        .frame(maxWidth: .infinity, alignment: .topLeading)
    }

    @ViewBuilder
    private var compactHeading: some View {
        if let badge, #available(iOS 16.0, *), !textSize.isAccessibilitySize {
            ViewThatFits(in: .horizontal) {
                HStack(spacing: 6) {
                    compactTitle(title).fixedSize()
                    Spacer(minLength: 0)
                    currentBadge(badge).fixedSize()
                }
                stackedHeading
            }
        } else {
            stackedHeading
        }
    }

    private var stackedHeading: some View {
        VStack(alignment: .leading, spacing: 4) {
            compactTitle(title)
            if let badge { currentBadge(badge) }
        }
    }

    private func compactTitle(_ value: String) -> some View {
        Text(value)
            .font(NativeTheme.font(17, relativeTo: .headline, useSystem: uiFont == 1))
            .foregroundStyle(NativeTheme.ink)
            .lineLimit(textSize.isAccessibilitySize ? nil : 1)
            .minimumScaleFactor(0.78)
            .fixedSize(horizontal: false, vertical: true)
    }

    private func currentBadge(_ value: String) -> some View {
        let accent = NativeTheme.planAccent(plan.rawValue)
        return Text(value)
            .font(NativeTheme.font(11, relativeTo: .caption2, useSystem: uiFont == 1).weight(.medium))
            .foregroundStyle(current ? accent : NativeTheme.secondary)
            .fixedSize(horizontal: false, vertical: true)
            .padding(.horizontal, 7)
            .padding(.vertical, 3)
            .background(
                current ? accent.opacity(scheme == .dark ? 0.22 : 0.12) : NativeTheme.ink.opacity(scheme == .dark ? 0.11 : 0.065),
                in: Capsule()
            )
    }

    private func cardFooter(_ value: String) -> some View {
        HStack(alignment: .lastTextBaseline, spacing: 6) {
            Text(value)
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
