import SwiftUI

private struct NativeCloudVersions: Decodable {
    struct Entry: Decodable, Identifiable, Equatable {
        let id: String
        let timestamp: Double
        let kind: String

        var dateLabel: String {
            Date(timeIntervalSince1970: timestamp / 1000).formatted(date: .abbreviated, time: .shortened)
        }
    }
    let cursor: Int64
    let epoch: Int64
    let needsLocalRestore: Bool
    let items: [Entry]
}

private struct NativeCloudRestoreOutcome: Decodable { let restored: Bool }

struct NativeCloudHistory: View {
    private enum Action: Equatable {
        case load, refresh, save, adopt
        case restore(NativeCloudVersions.Entry)
    }

    @ObservedObject var store: NativeStore
    @State private var versions: NativeCloudVersions?
    @State private var loadedScope: NativeAccountScope?
    @State private var requestRevision = 0
    @State private var activity: Action?
    @State private var message = ""
    @State private var restartRequired = false

    var body: some View {
        NativeForm {
            if restartRequired {
                Text(L("恢复已完成，请完全关闭并重新打开应用。"))
            } else if let current = versions, loadedScope == store.account?.scope {
                if current.needsLocalRestore {
                    Section {
                        actionRow(L("应用云端版本"), .adopt)
                    } footer: {
                        Text(L("云端已恢复。应用后将替换本机书库，未同步内容将保存在本机加密备份中。"))
                    }
                } else {
                    Section {
                        actionRow(L("同步并保存快照"), .save)
                            .accessibilityIdentifier("sync.history.save")
                    }
                    Section {
                        if current.items.isEmpty {
                            Text(L("暂无历史快照")).foregroundStyle(NativeTheme.secondary)
                        }
                        ForEach(current.items) { item in
                            HStack {
                                VStack(alignment: .leading, spacing: 4) {
                                    Text(item.dateLabel)
                                    Text(item.kind == "manual" ? L("手动快照") : item.kind == "protection" ? L("恢复前快照") : L("自动快照"))
                                        .font(NativeTheme.font(12, relativeTo: .caption)).foregroundStyle(NativeTheme.secondary)
                                }
                                Spacer()
                                Button { Task { await perform(.restore(item)) } } label: {
                                    Group {
                                        if activity == .restore(item) { ProgressView().controlSize(.small) }
                                        else { Text(L("回退")) }
                                    }
                                    .frame(minWidth: 44, minHeight: 44, alignment: .trailing)
                                    .contentShape(Rectangle())
                                }
                                .accessibilityLabel(L("回退到 {0} 的快照", item.dateLabel))
                                .accessibilityIdentifier("sync.history.restore.\(item.id)")
                                .disabled(activity != nil)
                            }
                        }
                    }
                }
            } else if !message.isEmpty {
                Text(message).foregroundStyle(NativeTheme.secondary).textSelection(.enabled)
            }
        }
        .overlay { if activity == .load { ProgressView() } }
        .refreshable { await perform(.refresh) }
        .nativePageBar(title: L("历史快照"))
        .task(id: store.account?.scope) {
            requestRevision += 1
            activity = nil
            versions = nil
            loadedScope = nil
            message = ""
            await perform(.load)
        }
        .accessibilityIdentifier("sync.cloudHistory")
    }

    private func actionRow(_ title: String, _ action: Action) -> some View {
        Button { Task { await perform(action) } } label: {
            HStack {
                Text(title)
                Spacer()
                if activity == action { ProgressView().controlSize(.small) }
            }
            .contentShape(Rectangle())
        }
        .disabled(activity != nil)
    }

    @MainActor private func perform(_ action: Action) async {
        guard activity == nil, !restartRequired, let scope = store.account?.scope else { return }
        requestRevision += 1
        let revision = requestRevision
        func isCurrent() -> Bool {
            !Task.isCancelled && revision == requestRevision && scope == store.account?.scope
        }
        activity = action
        defer { if revision == requestRevision { activity = nil } }
        message = ""
        do {
            switch action {
            case .load, .refresh: break
            case .save:
                guard scope == loadedScope, versions?.needsLocalRestore == false else { return }
                try await store.command("settings.sync.history.pin", scope.bridgeArguments)
                guard isCurrent() else { return }
                store.showToast(L("快照已保存"), success: true)
            case .restore, .adopt:
                guard scope == loadedScope, let current = versions else { return }
                var args = scope.bridgeArguments
                args["cursor"] = current.cursor
                args["epoch"] = current.epoch
                if case let .restore(item) = action {
                    guard !current.needsLocalRestore, current.items.contains(item) else { return }
                    args["mode"] = "Replace"
                    args["id"] = item.id
                    args["date"] = item.dateLabel
                } else {
                    guard current.needsLocalRestore else { return }
                    args["mode"] = "AdoptLatest"
                }
                // The bridge confirms before replacing the library. Cancel leaves the list untouched.
                let result: NativeCloudRestoreOutcome = try await store.request("settings.sync.history.restore", args)
                if isCurrent() && result.restored { restartRequired = true }
                return
            }
            let result: NativeCloudVersions = try await store.request("settings.sync.history.list", scope.bridgeArguments)
            guard isCurrent() else { return }
            loadedScope = scope
            versions = result
            if action == .refresh { store.showToast(L("历史快照已刷新"), success: true) }
        } catch {
            guard isCurrent() else { return }
            // Never leave stale restore targets actionable after a failed refresh or mutation.
            versions = nil
            loadedScope = nil
            message = error.localizedDescription
        }
    }
}
