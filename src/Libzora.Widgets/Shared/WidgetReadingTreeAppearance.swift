import Foundation

/// A local portrait, not a new role. The original asset is first for upgrades.
enum CompanionAppearance: String {
    case gray = "cat", orange = "cat-orange", tabby = "cat-tabby"
    case tuxedo = "cat-tuxedo", calico = "cat-calico", ragdoll = "cat-ragdoll"
    case golden = "dog", shiba = "dog-shiba", corgi = "dog-corgi"
    case samoyed = "dog-samoyed", collie = "dog-collie", labrador = "dog-labrador"
}

extension ReadingCompanion {
    var appearances: [CompanionAppearance] {
        switch self {
        case .cat: return [.gray, .orange, .tabby, .tuxedo, .calico, .ragdoll]
        case .dog: return [.golden, .shiba, .corgi, .samoyed, .collie, .labrador]
        default: return []
        }
    }

    private var appearanceFile: String { "companion-\(rawValue)-appearance.txt" }

    func appearance(from root: URL?) -> CompanionAppearance? {
        let choices = appearances
        guard !choices.isEmpty, let url = root?.appendingPathComponent(appearanceFile),
              let value = try? String(contentsOf: url, encoding: .utf8),
              let choice = CompanionAppearance(rawValue: value), choices.contains(choice) else { return choices.first }
        return choice
    }

    func selectAppearance(_ choice: CompanionAppearance, in root: URL?, reload: () -> Void) throws {
        guard appearances.contains(choice) else { throw CocoaError(.fileWriteInvalidFileName) }
        guard let root else { throw CocoaError(.fileNoSuchFile) }
        guard choice != appearance(from: root) else { return }
        try FileManager.default.createDirectory(at: root, withIntermediateDirectories: true)
        try Data(choice.rawValue.utf8).write(to: root.appendingPathComponent(appearanceFile), options: .atomic)
        reload()
    }
}
