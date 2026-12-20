import SwiftUI
import UIKit

/// Remembers the user's chosen sync provider (per account scope, never across
/// regions) and non-secret form drafts across leaving and re-entering the sync
/// screen. Credentials and encryption keys are never stored here.
@MainActor
enum NativeSyncDraftStore {
    struct Draft {
        let providerId: String
        let automaticSyncEnabled: Bool
        let downloadBookFilesOnSync: Bool
        let prefix: String
        let pathStyle: Bool
        let skipTlsVerify: Bool
        let endpoint: String
        let bucket: String
        let region: String
        let webDavEndpoint: String
        let webDavUsername: String
    }

    private static let keyPrefix = "libzora.sync.preferredProvider."
    private static var drafts: [String: Draft] = [:]

    private static func defaultsKey(for scope: NativeAccountScope) -> String {
        "\(keyPrefix)\(scope.region).\(scope.accountId)"
    }

    static func preferredProviderID(for scope: NativeAccountScope) -> String? {
        let key = defaultsKey(for: scope)
        if let draft = drafts[key], !draft.providerId.isEmpty {
            return draft.providerId
        }
        let stored = UserDefaults.standard.string(forKey: key)
        return stored?.isEmpty == false ? stored : nil
    }

    static func draft(for scope: NativeAccountScope) -> Draft? {
        drafts[defaultsKey(for: scope)]
    }

    static func saveSelection(from form: SyncForm, for scope: NativeAccountScope) {
        let providerId = form.selectedProviderID
        guard !providerId.isEmpty else { return }
        let key = defaultsKey(for: scope)
        UserDefaults.standard.set(providerId, forKey: key)
        drafts[key] = Draft(
            providerId: providerId,
            automaticSyncEnabled: form.automaticSyncEnabled,
            downloadBookFilesOnSync: form.downloadBookFilesOnSync,
            prefix: form.prefix,
            pathStyle: form.pathStyle,
            skipTlsVerify: form.skipTlsVerify,
            endpoint: form.endpoint,
            bucket: form.bucket,
            region: form.region,
            webDavEndpoint: form.webDavEndpoint,
            webDavUsername: form.webDavUsername
        )
    }

    static func saveCommittedProvider(_ providerId: String, for scope: NativeAccountScope) {
        guard !providerId.isEmpty else { return }
        let key = defaultsKey(for: scope)
        UserDefaults.standard.set(providerId, forKey: key)
        drafts.removeValue(forKey: key)
    }

    static func apply(_ draft: Draft, to form: inout SyncForm) {
        guard draft.providerId == form.selectedProviderID else { return }
        form.automaticSyncEnabled = draft.automaticSyncEnabled
        form.downloadBookFilesOnSync = draft.downloadBookFilesOnSync
        if !draft.prefix.isEmpty { form.prefix = draft.prefix }
        form.pathStyle = draft.pathStyle
        form.skipTlsVerify = draft.skipTlsVerify
        if !draft.endpoint.isEmpty { form.endpoint = draft.endpoint }
        if !draft.bucket.isEmpty { form.bucket = draft.bucket }
        if !draft.region.isEmpty { form.region = draft.region }
        if !draft.webDavEndpoint.isEmpty { form.webDavEndpoint = draft.webDavEndpoint }
        if !draft.webDavUsername.isEmpty { form.webDavUsername = draft.webDavUsername }
    }
}

struct NativeSyncProviderOptionPage: View {
    let providers: [NativeSyncProviderOption]
    @Binding var selectedID: String

    var body: some View {
        NativeForm {
            Section {
                ForEach(providers) { provider in
                    let isSelected = provider.id == selectedID
                    Button {
                        guard !isSelected else { return }
                        UISelectionFeedbackGenerator().selectionChanged()
                        selectedID = provider.id
                    } label: {
                        HStack(spacing: 12) {
                            Text(verbatim: provider.displayName)
                                .font(NativeTheme.font())
                                .foregroundStyle(NativeTheme.ink)
                            Spacer(minLength: 12)
                            if isSelected {
                                Image(systemName: "checkmark")
                                    .font(.system(size: 14, weight: .semibold))
                                    .foregroundStyle(Color(uiColor: .systemBlue))
                            }
                        }
                        .frame(minHeight: 26)
                        .contentShape(Rectangle())
                    }
                    .accessibilityLabel(provider.displayName)
                    .accessibilityAddTraits(isSelected ? .isSelected : [])
                    .accessibilityIdentifier("sync.provider.option.\(provider.id)")
                }
            }
        }
        .nativePageBar(title: L("同步方式"))
    }
}
