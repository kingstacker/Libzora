import SwiftUI

/// Also available from My → Read Aloud Settings before any speech session exists.
struct NativeSpeechSettingsPage: View {
    @ObservedObject var store: NativeStore
    @Environment(\.dismiss) private var dismiss
    var body: some View {
        NativeSpeechSettings(store: store, close: { dismiss() }, usesInPageNavigationBar: true)
    }
}

struct NativeSpeechSettings: View {
    @ObservedObject var store: NativeStore
    let close: () -> Void
    var usesInPageNavigationBar = false
    @State private var voices: [SpeechVoice] = []
    @State private var fishVoices: [SpeechVoice] = []
    @State private var customVoices: [SpeechVoice] = []
    @State private var customName = ""
    @State private var customId = ""
    @State private var deleteTarget: SpeechVoice?
    @State private var provider = "edge-tts"
    @State private var systemVoice = "zh-CN-XiaoxiaoNeural"
    @State private var fishVoice = ""
    @State private var fishModel = "s3-pro-free"
    @State private var fishModels: [SpeechModel] = []
    @State private var apiKey = ""
    @State private var hasApiKey = false
    @State private var detectedLanguage = "zh"
    @State private var speed = 1.0
    @State private var autoAdvance = true
    @State private var systemMediaControls = true
    @State private var ready = false
    @State private var busy = false
    @State private var saving = false
    @State private var previewing = false

    private var canEdit: Bool { ready && !busy && !saving }
    private var isFish: Bool { store.memberPerksUnlocked && provider == "fish-audio" }
    private var selectedModel: SpeechModel? { fishModels.first(where: { $0.id == fishModel }) }
    private var selectedVoiceCulture: String {
        if isFish { return "zh-CN" }
        if systemVoice == "zh-CN-XiaoxiaoNeural" { return detectedLanguage == "en" ? "en-US" : "zh-CN" }
        return voices.first(where: { $0.id == systemVoice })?.culture ?? (detectedLanguage == "en" ? "en-US" : "zh-CN")
    }
    private var previewDisabled: Bool {
        !ready || busy || previewing || (isFish && !hasApiKey && apiKey.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty)
    }

    var body: some View {
        NativeForm {
            Section(L("朗读引擎")) {
                if store.memberPerksUnlocked {
                    Picker(L("朗读引擎"), selection: $provider) {
                        Text(L("系统语音")).tag("edge-tts")
                        Text("Fish Audio").tag("fish-audio")
                    }
                    .pickerStyle(.segmented)
                    .accessibilityIdentifier("speech.provider")
                } else {
                    Label(L("系统语音"), systemImage: "speaker.wave.2")
                    Label(L("自定义朗读语音"), systemImage: "lock")
                        .foregroundStyle(NativeTheme.secondary)
                        .accessibilityIdentifier("speech.custom.locked")
                    Text(L("需要试用会员或永久会员。"))
                        .font(NativeTheme.font(12, relativeTo: .caption))
                        .foregroundStyle(NativeTheme.secondary)
                }
            }
            if isFish {
                Section {
                    Picker(L("Fish Audio 模型"), selection: fishModelSelection) {
                        ForEach(fishModels) { model in
                            Text(model.name).tag(model.id)
                                .accessibilityIdentifier("speech.fish.model.\(model.id)")
                        }
                    }
                    .accessibilityIdentifier("speech.fish.model")
                    .accessibilityLabel(L("Fish Audio 模型"))
                    .accessibilityValue(Text(selectedModel?.name ?? fishModel))
                } footer: {
                    VStack(alignment: .leading, spacing: 3) {
                        if let selectedModel { Text(L(selectedModel.description)) }
                        Text(L("模型可用性与费用取决于 Fish Audio 账号；无法使用时不会自动切换。"))
                    }
                    .font(NativeTheme.font(12, relativeTo: .caption))
                    .foregroundStyle(NativeTheme.secondary)
                }
                Section {
                    SecureField(hasApiKey ? L("已保存，留空保持不变") : "API Key", text: $apiKey)
                        .textContentType(.password)
                        .autocorrectionDisabled()
                        .textInputAutocapitalization(.never)
                        .accessibilityLabel("Fish Audio API Key")
                        .accessibilityIdentifier("speech.fish.key")
                } header: { Text("Fish Audio API Key") }
                footer: {
                    Text(hasApiKey || !apiKey.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty
                           ? L("API Key 仅保存在本机安全存储中，不会显示已保存的密钥。")
                           : L("请先填写 Fish Audio API Key，未配置时无法朗读，不会切换到系统语音。"))
                        .font(NativeTheme.font(12, relativeTo: .caption))
                        .foregroundStyle(NativeTheme.secondary)
                }
                Section {
                    ForEach(fishVoices) { item in
                        Button { fishVoice = item.id } label: {
                            HStack {
                                Text(L(item.name)).foregroundStyle(NativeTheme.ink)
                                Spacer()
                                if fishVoice == item.id { Image(systemName: "checkmark").foregroundStyle(NativeTheme.ink) }
                            }
                        }
                        .accessibilityIdentifier("speech.fish.voice.\(item.id)")
                        .accessibilityAddTraits(fishVoice == item.id ? .isSelected : [])
                    }
                } header: { Text(L("语音")) }
                footer: {
                    Text(L("朗读文本会发送到 Fish Audio 云端合成。"))
                        .font(NativeTheme.font(12, relativeTo: .caption)).foregroundStyle(NativeTheme.secondary)
                        .accessibilityIdentifier("speech.fish.cloudNotice")
                }
                customVoiceSection
            } else {
                Section {
                    Picker(L("语音"), selection: $systemVoice) {
                        Text(detectedLanguage == "en" ? L("系统默认（英文）") : L("系统默认（中文）")).tag("zh-CN-XiaoxiaoNeural")
                        if !zhVoices.isEmpty {
                            Section(L("中文语音")) {
                                ForEach(zhVoices) { item in Text(item.displayLabel).tag(item.id) }
                            }
                        }
                        if !enVoices.isEmpty {
                            Section(L("英文语音")) {
                                ForEach(enVoices) { item in Text(item.displayLabel).tag(item.id) }
                            }
                        }
                    }
                    .accessibilityIdentifier("speech.system.voice")
                } header: { Text(L("系统语音")) }
                footer: {
                    Text(L("优先推荐增强/高品质语音。可在系统「设置 → 辅助功能 → 朗读内容 → 语音」中下载离线高品质人声。"))
                        .font(NativeTheme.font(12, relativeTo: .caption)).foregroundStyle(NativeTheme.secondary)
                }
            }
            Section(L("语速")) {
                Text("\(speed, specifier: "%.1f")×")
                Slider(value: $speed, in: 0.5...2, step: 0.1).accessibilityLabel(L("朗读语速"))
                Button(action: previewVoice) {
                    HStack {
                        Text(previewing ? L("正在试听…") : L("试听声音")).foregroundStyle(NativeTheme.ink)
                        Spacer()
                        if previewing {
                            ProgressView()
                        } else {
                            Image(systemName: "speaker.wave.2").foregroundStyle(NativeTheme.ink)
                        }
                    }
                }
                .disabled(previewDisabled)
                .accessibilityIdentifier("speech.preview")
            }
            Section {
                Toggle(L("自动翻到下一章或下一页"), isOn: $autoAdvance).tint(NativeTheme.systemSwitchTint)
                Toggle(L("系统媒体控制"), isOn: $systemMediaControls)
                    .tint(NativeTheme.systemSwitchTint)
                    .accessibilityIdentifier("speech.systemMediaControls")
            } footer: {
                Text(L("切换引擎后请重新开始朗读；语音和语速修改立即生效，支持锁屏和后台听书。"))
                    .font(NativeTheme.font(12, relativeTo: .caption)).foregroundStyle(NativeTheme.secondary)
            }
        }
        .disabled(!ready || busy)
        // Keep the form and toolbar at their normal tint throughout dismissal.
        .allowsHitTesting(!saving)
        .modifier(speechChrome)
        .task {
            guard !ready else { return }
            do {
                let value: SpeechSnapshot = try await store.request("settings.speech.get")
                guard !Task.isCancelled, !ready else { return }
                voices = value.voices
                fishVoices = value.fishVoices
                customVoices = value.customVoices
                provider = value.provider
                fishModel = value.fishModel
                fishModels = value.fishModels
                hasApiKey = value.hasApiKey
                detectedLanguage = value.detectedLanguage ?? "zh"
                systemVoice = voices.contains(where: { $0.id == value.systemVoice }) ? value.systemVoice : "zh-CN-XiaoxiaoNeural"
                fishVoice = (fishVoices + customVoices).contains(where: { $0.id == value.fishVoice }) ? value.fishVoice : (fishVoices.first?.id ?? "")
                speed = value.settings.speed
                autoAdvance = value.settings.autoAdvance
                systemMediaControls = value.settings.systemMediaControls ?? true
                ready = true
            }
            catch { if !Task.isCancelled { store.failure = error.localizedDescription } }
        }
        .onChange(of: store.memberPerksUnlocked) { unlocked in
            if !unlocked { provider = "edge-tts"; apiKey = "" }
        }
        .onDisappear {
            saving = false
            apiKey = ""
            if previewing {
                Task { try? await store.command("settings.speech.preview.stop") }
            }
        }
        .alert(L("删除自定义音色"), isPresented: Binding(
            get: { deleteTarget != nil }, set: { if !$0 { deleteTarget = nil } }), presenting: deleteTarget) { item in
            Button(L("取消"), role: .cancel) { deleteTarget = nil }
            Button(L("确认删除"), role: .destructive) { deleteVoice(item) }
        } message: { item in
            Text(L("将从列表中移除“{0}”，不会删除 Fish Audio 账号中的音色。", item.name))
        }
    }

    // Model selection persists immediately, independent of saving the provider and voice.
    private var fishModelSelection: Binding<String> {
        Binding(get: { fishModel }, set: { id in
            guard canEdit, id != fishModel else { return }
            busy = true
            store.perform {
                defer { busy = false }
                try await store.command("settings.speech.model", ["model": id])
                fishModel = id
            }
        })
    }

    private var customVoiceSection: some View {
        Section(L("自定义音色")) {
            ForEach(customVoices) { item in
                HStack(spacing: 12) {
                    Button { fishVoice = item.id } label: {
                        HStack {
                            VStack(alignment: .leading, spacing: 4) {
                                Text(item.name).foregroundStyle(NativeTheme.ink)
                                Text(item.id).font(.system(size: 11, design: .monospaced))
                                    .foregroundStyle(NativeTheme.secondary).lineLimit(1).minimumScaleFactor(0.7)
                            }
                            Spacer(minLength: 4)
                            if fishVoice == item.id { Image(systemName: "checkmark").foregroundStyle(NativeTheme.ink) }
                        }
                    }
                    .accessibilityIdentifier("speech.fish.custom.\(item.id)")
                    .accessibilityAddTraits(fishVoice == item.id ? .isSelected : [])
                    Button(role: .destructive) { deleteTarget = item } label: {
                        Image(systemName: "trash").frame(width: 44, height: 44).contentShape(Rectangle())
                    }
                    .buttonStyle(.plain)
                    .accessibilityLabel(L("删除自定义音色"))
                    .accessibilityIdentifier("speech.fish.delete.\(item.id)")
                }
            }
            TextField(L("音色名称"), text: $customName)
                .accessibilityIdentifier("speech.fish.custom.name")
            TextField(L("音色 ID"), text: $customId)
                .autocorrectionDisabled().textInputAutocapitalization(.never).keyboardType(.asciiCapable)
                .accessibilityIdentifier("speech.fish.custom.id")
            Button(L("添加音色"), action: addVoice)
                .disabled(customName.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty
                          || customId.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty || busy)
                .accessibilityIdentifier("speech.fish.custom.add")
        }
    }

    private func previewVoice() {
        guard !saving, !previewDisabled else { return }
        previewing = true
        let voice = isFish ? fishVoice : systemVoice
        let culture = selectedVoiceCulture
        store.perform {
            defer { previewing = false }
            try await store.command("settings.speech.preview", [
                "provider": isFish ? "fish-audio" : "edge-tts",
                "voice": voice,
                "model": fishModel,
                "culture": culture,
                "apiKey": apiKey,
                "speed": speed
            ])
        }
    }

    private func addVoice() {
        guard canEdit else { return }
        let name = customName.trimmingCharacters(in: .whitespacesAndNewlines)
        let id = customId.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
        busy = true
        store.perform {
            defer { busy = false }
            let result: SpeechCustomVoices = try await store.request("settings.speech.custom.add", ["name": name, "id": id])
            customVoices = result.customVoices
            fishVoice = id
            customName = ""
            customId = ""
        }
    }

    private func deleteVoice(_ item: SpeechVoice) {
        deleteTarget = nil
        guard canEdit else { return }
        busy = true
        store.perform {
            defer { busy = false }
            let result: SpeechCustomVoices = try await store.request("settings.speech.custom.delete", ["id": item.id])
            customVoices = result.customVoices
            if fishVoice == item.id { fishVoice = fishVoices.first?.id ?? "" }
        }
    }

    private var speechChrome: NativeSpeechChromeModifier {
        NativeSpeechChromeModifier(
            usesInPageNavigationBar: usesInPageNavigationBar,
            disabled: !ready || busy,
            save: saveSpeechSettings
        )
    }

    private func saveSpeechSettings() {
        guard canEdit else { return }
        saving = true
        let settings: [String: Any] = [
            "provider": isFish ? "fish-audio" : "edge-tts", "voice": isFish ? fishVoice : systemVoice,
            "apiKey": apiKey, "model": fishModel, "speed": speed, "autoAdvance": autoAdvance,
            "systemMediaControls": systemMediaControls
        ]
        store.perform {
            do {
                try await store.command("settings.speech.save", settings)
            } catch {
                saving = false
                throw error
            }
            // A manual dismissal may have already returned to another reader panel.
            if saving { close() }
        }
    }

    private var zhVoices: [SpeechVoice] { voices.filter { ($0.culture ?? "").lowercased().hasPrefix("zh") } }
    private var enVoices: [SpeechVoice] { voices.filter { ($0.culture ?? "").lowercased().hasPrefix("en") } }
}

private struct NativeSpeechChromeModifier: ViewModifier {
    let usesInPageNavigationBar: Bool
    let disabled: Bool
    let save: () -> Void

    @ViewBuilder func body(content: Content) -> some View {
        if usesInPageNavigationBar {
            content.nativePageBar(
                title: L("朗读设置"),
                trailing: .title(L("保存"), disabled: disabled, identifier: "speech.save", action: save)
            )
        } else {
            content.toolbar {
                ToolbarItem(placement: .confirmationAction) {
                    Button(L("保存"), action: save)
                        .disabled(disabled)
                        .accessibilityIdentifier("speech.save")
                }
            }
        }
    }
}
