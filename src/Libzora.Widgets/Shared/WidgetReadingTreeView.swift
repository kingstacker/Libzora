import SwiftUI
import WidgetKit

struct KkReadingTreeWidgetView: View {
    let entry: KkEntry
    @Environment(\.widgetFamily) private var family
    @Environment(\.colorScheme) private var scheme

    private var lang: WidgetLanguage { WidgetLocalization.current }
    private var snapshot: KkSnapshot { entry.snapshot ?? KkSnapshot.sample(language: lang) }
    private var profile: KkReadingTreeProfile {
        KkReadingTreeProfile(snapshot: snapshot, date: entry.date, isPreview: entry.isPlaceholder || !entry.hasData)
    }

    var body: some View {
        KkCompanionCard(
            profile: entry.hasData ? profile : KkReadingTreeProfile(
                totalSeconds: 0, todaySeconds: 0, streakDays: 0, booksFinished: 0, annotationCount: 0,
                atmosphere: .resolve(for: entry.date)),
            character: entry.companion, appearance: entry.companionAppearance,
            customName: entry.companionCustomName, language: lang,
            medium: family == .systemMedium, hasData: entry.hasData)
            .lzWidgetURL(URL(string: "libzora://dashboard"))
    }
}
