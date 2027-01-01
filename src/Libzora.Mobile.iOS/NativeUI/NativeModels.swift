import Foundation

enum JSONValue: Codable, Equatable {
    case null, bool(Bool), number(Double), string(String), array([JSONValue]), object([String: JSONValue])
    init(from decoder: Decoder) throws {
        let container = try decoder.singleValueContainer()
        if container.decodeNil() { self = .null }
        else if let value = try? container.decode(Bool.self) { self = .bool(value) }
        else if let value = try? container.decode(String.self) { self = .string(value) }
        else if let value = try? container.decode(Double.self) { self = .number(value) }
        else if let value = try? container.decode([JSONValue].self) { self = .array(value) }
        else { self = .object(try container.decode([String: JSONValue].self)) }
    }
    func encode(to encoder: Encoder) throws {
        var container = encoder.singleValueContainer()
        switch self {
        case .null: try container.encodeNil()
        case .bool(let value): try container.encode(value)
        case .number(let value): try container.encode(value)
        case .string(let value): try container.encode(value)
        case .array(let value): try container.encode(value)
        case .object(let value): try container.encode(value)
        }
    }
    var foundationValue: Any {
        switch self {
        case .null: return NSNull()
        case .bool(let value): return value
        case .number(let value): return value
        case .string(let value): return value
        case .array(let value): return value.map(\.foundationValue)
        case .object(let value): return value.mapValues(\.foundationValue)
        }
    }
}

func requestObject<Value: Encodable>(_ value: Value) throws -> Any {
    try JSONSerialization.jsonObject(with: JSONEncoder().encode(value))
}

struct CreatedFolder: Decodable { let id: String; let name: String }
struct CoverResult: Decodable { let cover: String? }
struct BookReflectionRecord: Decodable, Equatable {
    let bookId: String
    let content: String
    let previewMarkdown: String
    let previewText: String
    let createdAt: String?
    let updatedAt: String?
    let hasContent: Bool
}
struct ReflectionCitation: Decodable, Identifiable, Equatable {
    let id: String
    let bookId: String
    let bookTitle: String
    let chapterLabel: String
    let selectedText: String
    let note: String
    let updatedAt: String
    let displayText: String
}
struct MessageResult: Decodable {
    let message: String
    let warning: String?
    var retryAfterSeconds: Int? = nil
    var syncRunId: String?
    var missingBookIds: [String]?
    var paused: Bool? = nil
    var success: Bool? = nil
}
struct TextResult: Decodable { let text: String }
struct AiSource: Decodable, Identifiable, Equatable {
    let id: String
    let label: String
    let content: String
    let isPdf: Bool
    let chapterIndex: Int
    let offset: Int
    let pdfPage: Int
}
struct AiResult: Decodable {
    let text: String
    let reasoning: String
    let status: String
    let sources: [AiSource]
}
struct AiInfo: Decodable, Equatable {
    let configured: Bool
    let provider: String
    let model: String
}
struct AiJumpResult: Decodable { let jumped: Bool }
struct ReaderFontOption: Decodable, Identifiable, Equatable {
    let key: String
    let name: String
    let detail: String
    /// builtin, system or download.
    let kind: String
    let installed: Bool
    let bytes: Int64
    let license: String?
    let previewName: String
    let path: String?
    var id: String { key }
}
struct ReaderFontList: Decodable { let current: String; let fonts: [ReaderFontOption]; let catalogDownloads: Bool }
struct ReaderFontInstall: Decodable { let key: String; let path: String; let previewName: String }
struct ProfileSummary: Decodable { let version: String; let sync: String; let ai: String; let kindle: String; let storage: String; let account: AccountStatus }
struct AccountUser: Decodable, Equatable {
    let id: String
    let username: String
    let email: String?
    let emailVerified: Bool?
    let appleLinked: Bool?
    let hasPassword: Bool?
    let avatarId: String?
    var companionNames: [String: String]? = nil
    var passwordConfigured: Bool { hasPassword ?? true }
}
struct AccountStatus: Decodable, Equatable {
    let serverUrl: String; let user: AccountUser?; let expiresAt: String?; let isLoggedIn: Bool
    let region: Int; let requiresDataRestart: Bool
    var sessionGeneration: Int64? = nil
    var supportsAccountUI: Bool { NativeAccountRegionPolicy.isPresented(region) }
    var regionName: String { supportsAccountUI ? L("国际区") : "" }
    var scope: NativeAccountScope? {
        guard supportsAccountUI, isLoggedIn, let user else { return nil }
        return NativeAccountScope(region: region, accountId: user.id, serverUrl: serverUrl,
                                  sessionGeneration: sessionGeneration ?? 0)
    }
}

struct AccountDevice: Decodable, Identifiable {
    let deviceId: String; let name: String; let platform: String; let state: String
    let registeredAt: String; let lastSeenAt: String
    var id: String { deviceId }
}
struct AccountMembership: Decodable {
    let accountId: String; let region: Int; let tier: String; let hasLifetimeFeatures: Bool
    let proExpiresAt: String?; let deviceLimit: Int; let loggedInDeviceCount: Int; let activatedDeviceCount: Int
    let uploadBytes: Int64; let uploadQuota: Int64; let downloadBytes: Int64; let downloadRemainingBytes: Int64
    let downloadCreditBytes: Int64; let storageBytes: Int64; let storageQuota: Int64; let storageAddonNextExpiresAt: String?
    let plusRenewalLimitAt: String?; let pendingPlusDays: Int?
    let plusDownloadQuotaBytes: Int64?; let plusDownloadUsedBytes: Int64?; let plusDownloadExpiresAt: String?
    let plusEarlyDownloadQuotaBytes: Int64?; let plusEarlyDownloadUsedBytes: Int64?
    let plusEarlyDownloadEndsAt: String?
    let metadataDownloadQuotaBytes: Int64?; let metadataDownloadUsedBytes: Int64?
    let metadataDownloadResetsAt: String?
    let appleStoreKitLifetime: Bool?
    let manualLifetime: Bool?
    let storeKitTransactionId: String?
    let storeKitTransactionRevoked: Bool?
    let cloudProExpiresAt: String?
    let independentTrialProExpiresAt: String?
    let trialDays: Int?
    let trialAvailable: Bool?
    let trialClaimed: Bool?
    let trialClaimedAt: String?
    let trialExpiresAt: String?
    let featureExpiresAt: String?
    var featureExpiresAtDate: Date? { Self.date(featureExpiresAt ?? proExpiresAt ?? trialExpiresAt) }
    var tierName: String { planName }
    /// Historical paid periods retain their expiry, never a permanent buyout.
    var plan: String { plan(at: .now) }
    func plan(at now: Date) -> String {
        if tier == "lifetime" { return "lifetime" }
        if tier == "pro", hasLifetimeFeatures, (featureExpiresAtDate.map { $0 > now } ?? true) { return "pro" }
        if (tier == "trial" || tier == "pro"), let expiry = featureExpiresAtDate, expiry > now { return "trial" }
        return "free"
    }
    var planName: String {
        switch plan {
        case "pro": return "Pro"
        case "trial": return L("免费试用")
        case "lifetime": return L("永久会员")
        default: return L("免费版")
        }
    }
    var planSummary: String {
        if plan == "lifetime" { return L("永久会员") }
        if plan == "pro" { return "Pro" }
        if plan == "trial" {
            if let expiry = featureExpiresAtDate {
                let remaining = expiry.timeIntervalSinceNow
                if remaining > 0 {
                    let days = max(1, Int(ceil(remaining / 86_400)))
                    if days > 1 { return L("试用剩余 {0} 天", days) }
                }
            }
            return L("试用不足 1 天")
        }
        return "Free"
    }
    // Never reconstruct an expiry from a mutable offer.
    var claimedTrialEnd: Date? {
        guard trialClaimed == true,
              let start = Self.date(trialClaimedAt), let end = Self.date(trialExpiresAt),
              end > start else { return nil }
        return Self.date(featureExpiresAt).map { min($0, end) } ?? end
    }
    var isTrialExpired: Bool { plan != "lifetime" && plan != "pro" && (featureExpiresAtDate.map { $0 <= Date() } ?? false) }
    var planExpiryText: String {
        if plan == "pro" {
            if let expiry = featureExpiresAtDate { return L("有效至 ") + Self.day(expiry) }
            return L("长期有效")
        }
        if plan == "trial", let expiry = featureExpiresAtDate { return L("有效至 ") + Self.day(expiry) }
        return plan == "lifetime" ? L("永久有效") : isTrialExpired ? L("试用已到期") : L("永久免费")
    }
    private static func date(_ text: String?) -> Date? {
        guard let text else { return nil }
        let formatter = ISO8601DateFormatter()
        formatter.formatOptions = [.withInternetDateTime, .withFractionalSeconds]
        if let date = formatter.date(from: text) { return date }
        formatter.formatOptions = [.withInternetDateTime]
        return formatter.date(from: text)
    }
    private static func day(_ date: Date) -> String {
        let formatter = DateFormatter()
        formatter.locale = Locale(identifier: "en_US_POSIX")
        formatter.calendar = Calendar(identifier: .gregorian)
        formatter.dateFormat = "yyyy/MM/dd"
        return formatter.string(from: date)
    }
}
struct DeviceFeatureStatus: Decodable {
    let membership: AccountMembership; let devices: [AccountDevice]; let currentDeviceId: String
    let isCurrentDeviceActive: Bool; let canUseFeatures: Bool
    let canUseAccountCloudSync: Bool?
    let syncUntil: Int64?
}
struct SyncForm: Codable, Equatable {
    var provider = 0
    var providerId: String?
    var providerChosenByUser = false
    var enabled = false
    var automaticSyncEnabled = true
    var downloadBookFilesOnSync = false
    var endpoint = ""
    var accessKey = ""
    var secretKey = ""
    var webDavEndpoint = ""
    var webDavUsername = ""
    var webDavPassword = ""
    var bucket = ""
    var region = "us-east-1"
    var pathStyle = false
    var skipTlsVerify = false
    var prefix = "libzora"
}
extension SyncForm {
    var selectedProviderID: String { providerId ?? NativeSyncProviderKind(rawValue: provider)?.bridgeID ?? String(provider) }
    var providerKind: NativeSyncProviderKind? {
        guard let kind = NativeSyncProviderKind(rawValue: provider), selectedProviderID == kind.bridgeID else { return nil }
        return kind
    }

    var hasSavedPersonalConfiguration: Bool {
        !endpoint.isEmpty || !accessKey.isEmpty || !secretKey.isEmpty
            || !webDavEndpoint.isEmpty || !webDavUsername.isEmpty || !webDavPassword.isEmpty
            || !bucket.isEmpty || (!prefix.isEmpty && prefix != "libzora")
            || pathStyle || skipTlsVerify
    }

    /// Never bridge dormant provider secrets when operating another connection.
    func connectionArguments() throws -> [String: Any] {
        guard let all = try requestObject(self) as? [String: Any] else { throw CocoaError(.coderInvalidValue) }
        let keys = Set(["provider", "providerId", "enabled", "automaticSyncEnabled", "downloadBookFilesOnSync"]
            + (providerKind?.connectionFields ?? []))
        return all.filter { keys.contains($0.key) }
    }
}
struct NativeSyncProviderOption: Decodable, Identifiable {
    let provider: Int
    let displayName: String
    let providerId: String?
    var id: String { providerId ?? NativeSyncProviderKind(rawValue: provider)?.bridgeID ?? String(provider) }
}
struct NativeSyncReadiness: Decodable {
    var state = 1
    var title = L("正在检查 iCloud…")
    var message: String?
    var canSync = false
    var canSaveEnabled = false
}

struct SyncFormSnapshot: Decodable {
    let hasKey: Bool
    let enabled: Bool
    let sessionGeneration: Int64
    let access: NativeSyncAccess?
    let settings: SyncForm
    let summary: String
    let providers: [NativeSyncProviderOption]?
    let officialCandidate: Bool?
    let suspended: Bool?
}

struct AiForm: Codable {
    var provider = "deepseek"
    var baseUrl = "https://api.deepseek.com"
    var model = ""
    var apiKey = ""
}
struct AiDefaults: Decodable { let baseUrl: String; let model: String }
struct AiModelListResult: Decodable { let models: [String] }

struct EmailForm: Codable {
    var kindleEmailAddress = ""
    var senderEmailAddress = ""
    var smtpHost = ""
    var smtpPort = 587
    var smtpUsername = ""
    var smtpPassword = ""
    var enableSsl = true
}

struct MaterialRecord: Decodable, Identifiable, Equatable {
    let id: String
    let bookId: String
    let bookTitle: String
    let kind: String
    let quote: String
    let note: String
    let locationText: String
    let updatedAt: String
    let location: JSONValue
    let highlightColor: String?
    let underlineStyle: String?
    let bookCoverPath: String?
    var kindLabel: String {
        switch kind {
        case "note": return L("笔记")
        case "bookmark": return L("书签")
        case "reflection": return L("读后思考")
        default: return L("划线")
        }
    }
}

struct DashboardBook: Decodable, Identifiable {
    let bookId: String
    let title: String
    let author: String?
    let progressPercent: Double
    let cumulativeSeconds: Int64
    let listeningSeconds: Int64?
    let hasFinished: Bool?
    var isFinished: Bool { hasFinished ?? (progressPercent >= 99.5) }
    let isInLibrary: Bool
    let coverPath: String?
    let updatedAt: String?
    var id: String { bookId }
}
struct ReadingDay: Decodable, Identifiable {
    let date: String
    let activeSeconds: Int64
    let listeningSeconds: Int64?
    var id: String { date }
}
struct ReadingDashboard: Decodable {
    let booksStarted: Int
    let booksFinished: Int
    let totalSeconds: Int64
    let listeningSeconds: Int64?
    let totalWords: Int64?
    let averageWordsPerMinute: Double?
    let averageProgress: Double
    let bookmarkCount: Int
    let annotationCount: Int
    let peakReadingHour: Int?
    let peakListeningHour: Int?
    let recentBooks: [DashboardBook]
    let dailyReading: [ReadingDay]
    let books: [DashboardBook]
    let mostReadBooks: [DashboardBook]

    var totalWordsText: String {
        let words = max(0, totalWords ?? 0)
        // Round to hundreds of words before formatting, including exact half steps.
        let value = (Double(words) / 100).rounded() / 100
        return L("{0}w 字", (1..<100).contains(words) ? "<0.01" : String(format: "%.2f", value))
    }

    var averageSpeedText: String {
        guard let speed = averageWordsPerMinute, speed.isFinite, speed > 0 else { return "—" }
        return L("{0} 字/分钟", speed < 1 ? "<1" : String(format: "%.0f", speed.rounded()))
    }
}
struct Medal: Decodable, Identifiable {
    let name: String
    let rule: String
    let icon: String
    let isUnlocked: Bool
    let fraction: Double
    var id: String { name }
}
struct ReadingPeriodBucket: Decodable, Identifiable {
    let startDate: String; let endDate: String; let activeSeconds: Int64
    var id: String { startDate }
    func contains(_ date: String) -> Bool { date >= startDate && date <= endDate }
}
struct DashboardSnapshot: Decodable {
    let dashboard: ReadingDashboard; let medals: [Medal]; let streak: Int
    let period: Int; let today: String; let buckets: [ReadingPeriodBucket]
}
struct TrashRecord: Decodable, Identifiable { let id: String; let title: String; let detail: String; let deletedAt: String }

struct ReaderToc: Decodable, Identifiable { let id: Int; let title: String; let level: Int; let selected: Bool }
struct ReaderDialog: Decodable, Equatable {
    let kind: String; let title: String; let text: String
    let annotationId: String?; let note: String?
    let underlineStyle: String?; let color: String?
}
struct ReaderMedia: Decodable, Identifiable, Equatable { let id: String; let kind: String; let title: String; let path: String }
struct SpeechVoice: Decodable, Identifiable {
    let id: String
    let name: String
    let culture: String?
    let qualityTier: Int?

    var displayLabel: String {
        var label = name
        if (qualityTier ?? 0) >= 2 {
            label += " · \(L("超清"))"
        } else if (qualityTier ?? 0) == 1 {
            label += " · \(L("高品质"))"
        }
        if let culture, !culture.isEmpty {
            label += " · \(culture)"
        }
        return label
    }
}
struct SpeechForm: Decodable { var voice: String; var speed: Double; var autoAdvance: Bool; var systemMediaControls: Bool? }
struct SpeechSnapshot: Decodable {
    let settings: SpeechForm; let voices: [SpeechVoice]; let detectedLanguage: String?
    let provider: String; let fishVoices: [SpeechVoice]; let fishVoice: String; let systemVoice: String
    let hasApiKey: Bool; let customVoices: [SpeechVoice]
    let fishModel: String; let fishModels: [SpeechModel]
}
struct SpeechModel: Decodable, Identifiable { let id: String; let name: String; let description: String }
struct SpeechCustomVoices: Decodable { let customVoices: [SpeechVoice] }
struct DictionaryRecord: Decodable, Identifiable { let id: String; let name: String; let entryCount: Int; let enabled: Bool; let sourceFormat: String? }
struct DictionaryEntry: Decodable { let term: String; let definition: String; let dictionaryName: String }
struct DictionaryLookupPayload: Decodable { let entries: [DictionaryEntry]; let renderedHtml: String?; let entryCount: Int? }
struct WikipediaArticle: Decodable { let title: String; let extract: String; let url: URL; let language: String }
struct TxtReview: Decodable, Identifiable { let id: Int64; let name: String }
struct TxtRules: Codable, Equatable { var encoding = 0; var headingPreset = 0; var customHeadingPattern = ""; var recognizeVolumes = true }
struct TxtChapter: Decodable, Identifiable { let number: Int; let title: String; let isVolume: Bool; var id: Int { number } }
struct TxtPreview: Decodable { let chapterCount: Int; let detectedEncoding: String; let chapters: [TxtChapter]; let hasPreviousPage: Bool; let hasNextPage: Bool }

/// Account storage and transfer sizes in decimal units, such as "1.5 GB".
func memberSize(_ bytes: Int64) -> String {
    let value = max(0, bytes)
    let (amount, unit): (Double, String) = value >= 1_000_000_000 ? (Double(value) / 1_000_000_000, "GB")
        : value >= 1_000_000 ? (Double(value) / 1_000_000, "MB")
        : value >= 1_000 ? (Double(value) / 1_000, "KB") : (Double(value), "B")
    let formatter = NumberFormatter()
    formatter.locale = Locale(identifier: "en_US_POSIX")
    formatter.numberStyle = .decimal
    formatter.minimumFractionDigits = 0; formatter.maximumFractionDigits = 2
    formatter.usesGroupingSeparator = false
    return (formatter.string(from: NSNumber(value: amount)) ?? String(amount)) + " " + unit
}

/// The desktop usage ring's percentage, including its "<0.1%" floor.
func memberPercent(_ ratio: Double) -> String {
    let percent = max(0, ratio) * 100
    if percent > 0 && percent < 0.1 { return "<0.1%" }
    let text = String(format: "%.1f", percent)
    return (text.hasSuffix(".0") ? String(text.dropLast(2)) : text) + "%"
}

func readingDuration(_ seconds: Int64) -> String {
    seconds < 3600 ? String(format: L("%.0f 分钟"), Double(seconds) / 60) : String(format: L("%.1f 小时"), Double(seconds) / 3600)
}
