import SwiftUI
import UIKit

private struct NativeAccountAvatar: Identifiable {
    let id: String
    let label: String

    // Order, names and rendered artwork mirror desktop AccountAvatarCatalog.
    static var all: [Self] { [
        .init(id: "pine", label: L("松树")), .init(id: "camphor", label: L("樟树")),
        .init(id: "maple", label: L("枫树")), .init(id: "willow", label: L("柳树")),
        .init(id: "ginkgo", label: L("银杏")), .init(id: "cypress", label: L("柏树")),
        .init(id: "sakura", label: L("樱花")), .init(id: "bamboo", label: L("竹")),
        .init(id: "palm", label: L("棕榈")), .init(id: "plum", label: L("梅树")),
        .init(id: "birch", label: L("白桦")), .init(id: "baobab", label: L("猴面包树"))
    ] }

    static let artwork: [String: UIImage] = Dictionary(uniqueKeysWithValues: all.compactMap { option in
        guard let file = Bundle.main.url(forResource: option.id, withExtension: "png", subdirectory: "AccountAvatars"),
              let image = UIImage(contentsOfFile: file.path) else { return nil }
        return (option.id, image)
    })
}

struct NativeAccountAvatarSnapshot {
    let scope: NativeAccountScope
    let avatarId: String?
}

private struct NativeAccountAvatarChoice: Decodable { let avatarId: String? }

extension NativeStore {
    var accountAvatarScope: NativeAccountScope? {
        guard let account, !account.requiresDataRestart,
              isAccountAvailable(for: account.region) else { return nil }
        return account.scope
    }

    func syncAccountAvatar(from previous: AccountStatus?) {
        guard let scope = accountAvatarScope else {
            accountAvatar = nil
            return
        }
        if let serverAvatar = account?.user?.avatarId, NativeAccountAvatar.artwork[serverAvatar] != nil {
            accountAvatar = NativeAccountAvatarSnapshot(scope: scope, avatarId: serverAvatar)
            return
        }
        if previous?.scope == scope, previous?.user?.avatarId != nil, account?.user?.avatarId == nil {
            accountAvatar = NativeAccountAvatarSnapshot(scope: scope, avatarId: nil)
            return
        }
        if accountAvatar?.scope != scope {
            accountAvatar = nil
        }
    }

    func loadAccountAvatar(for scope: NativeAccountScope) async throws {
        guard accountAvatar?.scope != scope else { return }
        let result: NativeAccountAvatarChoice = try await request("settings.account.avatar.get", scope.bridgeArguments)
        // Two visible surfaces can ask for a load. Do not overwrite a newer
        // selection (including restore-default) with an older read.
        guard !Task.isCancelled, accountAvatarScope == scope, accountAvatar?.scope != scope else { return }
        accountAvatar = NativeAccountAvatarSnapshot(scope: scope, avatarId: result.avatarId)
    }

    var accountAvatarName: String {
        guard let accountAvatar, accountAvatar.scope == accountAvatarScope else { return "" }
        return NativeAccountAvatar.all.first { $0.id == accountAvatar.avatarId }?.label ?? ""
    }

    var accountAvatarArtwork: UIImage? {
        guard let accountAvatar, accountAvatar.scope == accountAvatarScope,
              let id = accountAvatar.avatarId else { return nil }
        return NativeAccountAvatar.artwork[id]
    }
}

struct NativeAccountAvatarButton: View {
    @ObservedObject var store: NativeStore
    @Environment(\.locale) private var locale
    @State private var loadedScope: NativeAccountScope?
    @State private var showingPicker = false
    @State private var saving = false
    @State private var loadError = false
    @State private var error = ""

    private var currentScope: NativeAccountScope? { store.accountAvatarScope }
    private var displayedSelection: String? {
        guard let currentScope, store.accountAvatar?.scope == currentScope else { return nil }
        return store.accountAvatar?.avatarId
    }

    var body: some View {
        let _ = locale

        Button {
            if loadError {
                if let currentScope { Task { await load(currentScope) } }
            }
            error = ""
            showingPicker = true
        } label: {
            avatarImage(displayedSelection, size: 44)
                .overlay(alignment: .bottomTrailing) {
                    Image(systemName: "pencil")
                        .font(.system(size: 8, weight: .semibold))
                        .foregroundStyle(NativeTheme.secondary)
                        .frame(width: 16, height: 16)
                        .background(Color(uiColor: .secondarySystemGroupedBackground), in: Circle())
                        .accessibilityHidden(true)
                }
        }
        .buttonStyle(.borderless)
        .disabled(currentScope == nil)
        .accessibilityLabel(L("选择头像"))
        .accessibilityValue(store.accountAvatarName)
        .accessibilityIdentifier("account.avatar.picker")
        .sheet(isPresented: $showingPicker) {
            picker
        }
        .task(id: currentScope) {
            showingPicker = false
            loadedScope = nil
            error = ""
            loadError = false
            saving = false
            if let currentScope { await load(currentScope) }
        }
    }

    private var picker: some View {
        NavigationView {
            NativeAccountAvatarPicker(selected: displayedSelection,
                                      editable: loadedScope != nil && loadedScope == currentScope && !saving,
                                      loading: loadedScope == nil && !loadError,
                                      error: error, choose: save,
                                      retry: loadError ? { if let currentScope { Task { await load(currentScope) } } } : nil)
                .navigationTitle(L("选择头像"))
                .navigationBarTitleDisplayMode(.inline)
                .toolbar {
                    ToolbarItem(placement: .cancellationAction) {
                        Button(L("关闭")) { showingPicker = false }.disabled(saving)
                    }
                }
        }
        .navigationViewStyle(.stack)
        .interactiveDismissDisabled(saving)
    }

    @MainActor private func load(_ scope: NativeAccountScope) async {
        loadError = false
        error = ""
        do {
            try await store.loadAccountAvatar(for: scope)
            guard currentScope == scope, !Task.isCancelled else { return }
            loadedScope = scope
        } catch {
            guard currentScope == scope, !Task.isCancelled else { return }
            loadError = true
            self.error = error.localizedDescription
        }
    }

    @MainActor private func save(_ avatarId: String?) {
        guard let scope = currentScope, scope == loadedScope, !saving else { return }
        if avatarId == displayedSelection {
            showingPicker = false
            return
        }
        saving = true
        error = ""
        var args = scope.bridgeArguments
        args["avatarId"] = avatarId.map { $0 as Any } ?? NSNull()
        Task {
            defer { if self.currentScope == scope { saving = false } }
            do {
                let result: NativeAccountAvatarChoice = try await store.request("settings.account.avatar.save", args)
                guard self.currentScope == scope else { return }
                store.accountAvatar = NativeAccountAvatarSnapshot(scope: scope, avatarId: result.avatarId)
                showingPicker = false
            } catch {
                guard self.currentScope == scope else { return }
                self.error = error.localizedDescription
            }
        }
    }
}

private struct NativeAccountAvatarPicker: View {
    @Environment(\.dynamicTypeSize) private var textSize
    let selected: String?
    let editable: Bool
    let loading: Bool
    let error: String
    let choose: (String?) -> Void
    let retry: (() -> Void)?

    var body: some View {
        ScrollView {
            VStack(alignment: .leading, spacing: 16) {
                Text(L("12 种内置树木头像，随账号同步"))
                    .font(NativeTheme.font(13, relativeTo: .footnote))
                    .foregroundStyle(NativeTheme.secondary)
                LazyVGrid(columns: Array(repeating: GridItem(.flexible(), spacing: 8),
                                         count: textSize.isAccessibilitySize ? 2 : 4), spacing: 8) {
                    ForEach(NativeAccountAvatar.all) { option in
                        Button { choose(option.id) } label: {
                            VStack(spacing: 6) {
                                avatarImage(option.id, size: 44)
                                    .overlay(alignment: .bottomTrailing) {
                                        if option.id == selected {
                                            Image(systemName: "checkmark.circle.fill")
                                                .symbolRenderingMode(.palette)
                                                .foregroundStyle(Color.white, NativeTheme.success)
                                                .font(.system(size: 16))
                                        }
                                    }
                                Text(option.label)
                                    .font(NativeTheme.font(12, relativeTo: .caption))
                                    .foregroundStyle(NativeTheme.secondary)
                                    .multilineTextAlignment(.center)
                            }
                            .padding(.vertical, 10)
                            .frame(maxWidth: .infinity)
                            .background(Color(uiColor: .secondarySystemGroupedBackground),
                                        in: RoundedRectangle(cornerRadius: 12))
                            .overlay {
                                if option.id == selected {
                                    RoundedRectangle(cornerRadius: 12).strokeBorder(NativeTheme.success, lineWidth: 1.5)
                                }
                            }
                        }
                        .buttonStyle(.plain)
                        .disabled(!editable)
                        .accessibilityLabel(option.label)
                        .accessibilityAddTraits(option.id == selected ? .isSelected : [])
                        .accessibilityIdentifier("account.avatar.option.\(option.id)")
                    }
                }
                Button(L("恢复默认")) { choose(nil) }
                    .disabled(!editable || selected == nil)
                    .accessibilityIdentifier("account.avatar.reset")
                if loading {
                    ProgressView()
                }
                if !error.isEmpty {
                    Text(error).font(NativeTheme.font(13, relativeTo: .footnote)).foregroundStyle(NativeTheme.warning)
                }
                if let retry {
                    Button(L("重试"), action: retry)
                }
            }.padding(16)
        }
        .background(Color(uiColor: .systemGroupedBackground).ignoresSafeArea())
    }
}

private func avatarImage(_ avatarId: String?, size: CGFloat) -> some View {
    ZStack {
        Circle().fill(NativeTheme.planFree.opacity(0.12))
        if let avatarId, let image = NativeAccountAvatar.artwork[avatarId] {
            Image(uiImage: image)
                .resizable().scaledToFit().clipShape(Circle())
        } else {
            // Apple sign-in does not supply a profile photo; the same honest
            // placeholder is used regardless of authentication method.
            Image(systemName: "person.crop.circle").font(.system(size: size * 0.48, weight: .medium))
                .foregroundStyle(NativeTheme.planFree)
        }
    }.frame(width: size, height: size).accessibilityHidden(true)
}
