import SwiftUI

private struct NativeCloudVersions: Decodable {
    struct Entry: Decodable, Identifiable, Equatable {
        let id: String
        let timestamp: Double
        let kind: String

        var kindLabel: String {
            kind == "manual" ? L("手动快照") : kind == "protection" ? L("恢复前快照") : L("自动快照")
        }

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

private struct NativeHistorySummary: Decodable {
    struct Counts: Decodable {
        let current, after, restored, removed, changed: Int

        var details: String {
            var parts = [String]()
            if restored > 0 { parts.append(L("恢复 {0}", restored)) }
            if removed > 0 { parts.append(L("移出 {0}", removed)) }
            if changed > 0 { parts.append(L("覆盖 {0}", changed)) }
            return parts.isEmpty ? L("无变化") : parts.joined(separator: " · ")
        }
    }
    let books, annotations, bookmarks, pageTabs: Counts
}

private struct NativeHistoryComparison: View {
    let summary: NativeHistorySummary

    var body: some View {
        Section {
            row(L("书籍"), summary.books)
            row(L("批注"), summary.annotations)
            row(L("书签"), summary.bookmarks)
            row(L("页边贴"), summary.pageTabs)
        } header: {
            Text(L("当前 → 回退后"))
        } footer: {
            Label(L("仅在本机解密和分析，统计结果不会上传。"), systemImage: "lock")
        }
    }

    private func values(_ title: String, _ before: String, _ after: String) -> some View {
        HStack(alignment: .firstTextBaseline) {
            Text(title)
            Spacer(minLength: 8)
            Text(before).foregroundStyle(NativeTheme.secondary)
            Image(systemName: "arrow.right").font(.caption).foregroundStyle(NativeTheme.secondary)
            Text(after).fontWeight(.semibold)
        }
        .monospacedDigit()
        .accessibilityElement(children: .ignore)
        .accessibilityLabel(Text(title + ", " + L("当前 {0}，回退后 {1}", before, after)))
    }

    private func row(_ title: String, _ counts: NativeHistorySummary.Counts) -> some View {
        VStack(alignment: .leading, spacing: 4) {
            values(title, String(counts.current), String(counts.after))
            Text(counts.details).font(NativeTheme.font(13, relativeTo: .footnote))
                .foregroundStyle(NativeTheme.secondary)
        }
        .accessibilityElement(children: .combine)
    }
}

struct NativeCloudHistory: View {
    private enum Action: Equatable {
        case load, refresh, save, adopt
        case preview(NativeCloudVersions.Entry), restore(NativeCloudVersions.Entry)
    }

    @ObservedObject var store: NativeStore
    @State private var versions: NativeCloudVersions?
    @State private var loadedScope: NativeAccountScope?
    @State private var requestRevision = 0
    @State private var activity: Action?
    @State private var message = ""
    @State private var restartRequired = false
    @State private var selection: NativeCloudVersions.Entry?
    @State private var summary: NativeHistorySummary?

    var body: some View {
        NativeForm {
            if restartRequired {
                Text(L("恢复已完成，请完全关闭并重新打开应用。"))
            } else if let current = versions, loadedScope == store.account?.scope {
                if let item = selection {
                    previewContent(item)
                } else if current.needsLocalRestore {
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
                                    Text(item.kindLabel)
                                        .font(NativeTheme.font(12, relativeTo: .caption)).foregroundStyle(NativeTheme.secondary)
                                }
                                Spacer()
                                Button { Task { await perform(.preview(item)) } } label: {
                                    Text(L("回退"))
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
                actionRow(L("重试"), .load)
            }
        }
        .id(selection?.id)
        .overlay { if activity == .load { ProgressView() } }
        .refreshable { await perform(.refresh) }
        .nativePageBar(title: selection == nil ? L("历史快照") : L("回退预览"))
        .task(id: store.account?.scope) {
            requestRevision += 1
            activity = nil
            selection = nil
            summary = nil
            versions = nil
            loadedScope = nil
            message = ""
            await perform(.load)
        }
        .accessibilityIdentifier("sync.cloudHistory")
    }

    @ViewBuilder private func previewContent(_ item: NativeCloudVersions.Entry) -> some View {
        Section {
            VStack(alignment: .leading, spacing: 4) {
                Text(item.dateLabel).fontWeight(.semibold)
                Text(item.kindLabel).font(.footnote).foregroundStyle(NativeTheme.secondary)
            }
        }
        if let summary {
            NativeHistoryComparison(summary: summary)
            Section {
                Text(L("本机和云端书库将一起回退，包括阅读进度和已同步的偏好设置。回退前会自动保存一份快照。"))
                    .font(.footnote).foregroundStyle(NativeTheme.secondary)
                Button(role: .destructive) { Task { await perform(.restore(item)) } } label: {
                    HStack {
                        Text(L("回退"))
                        Spacer()
                        if activity == .restore(item) { ProgressView().controlSize(.small) }
                    }.contentShape(Rectangle())
                }
                .accessibilityIdentifier("sync.history.confirm")
                .disabled(activity != nil)
            }
        } else if activity != nil {
            HStack { ProgressView(); Text(L("正在分析快照…")) }
        } else {
            Text(message).foregroundStyle(NativeTheme.secondary)
            actionRow(L("重试"), .preview(item))
        }
        Button(L("取消")) { selection = nil; summary = nil; message = "" }
            .disabled(activity != nil)
            .accessibilityIdentifier("sync.history.cancel")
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
            case .load, .refresh:
                selection = nil
                summary = nil
            case let .preview(item):
                guard scope == loadedScope, let current = versions, !current.needsLocalRestore,
                      current.items.contains(item) else { return }
                selection = item
                summary = nil
                var args = scope.bridgeArguments
                args["id"] = item.id
                args["cursor"] = current.cursor
                args["epoch"] = current.epoch
                let result: NativeHistorySummary = try await store.request("settings.sync.history.preview", args)
                if isCurrent() { summary = result }
                return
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
                    guard item == selection, summary != nil, !current.needsLocalRestore,
                          current.items.contains(item) else { return }
                    args["mode"] = "Replace"
                    args["id"] = item.id
                    args["date"] = item.dateLabel
                } else {
                    guard current.needsLocalRestore else { return }
                    args["mode"] = "AdoptLatest"
                }
                // The bridge confirms before replacing the library. Cancel leaves the list untouched.
                let result: NativeCloudRestoreOutcome = try await store.request("settings.sync.history.restore", args)
                if isCurrent() && result.restored {
                    summary = nil
                    selection = nil
                    restartRequired = true
                }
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
            summary = nil
            if case .preview = action {
                message = L("无法预览此快照。请重试，或同步书库后刷新历史快照。")
                return
            }
            message = error.localizedDescription
            selection = nil
            versions = nil
            loadedScope = nil
        }
    }
}
