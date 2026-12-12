import Foundation

@main
struct NativeDataSafetyLogicTests {
    static func main() {
        var state = NativeReflectionEditState()
        assert(!state.canEdit && !state.beginWrite())
        state.beginLoad(); state.finishLoad(succeeded: false)
        assert(!state.canEdit && !state.beginWrite())
        state.beginLoad(); state.finishLoad(succeeded: true)
        assert(state.canEdit && state.beginWrite())
        assert(!state.canEdit && !state.beginWrite())
        state.finishWrite(); assert(state.canEdit)
        assert(!NativeOnboardingPolicy.canOpenReader(confirmedAcceptance: false))
        assert(NativeOnboardingPolicy.canOpenReader(confirmedAcceptance: true))
        assert(NativeOnboardingPolicy.canOpenReader(confirmedAcceptance: false, debugBypass: true))
        let suite = "libzora.network.tests." + UUID().uuidString
        let defaults = UserDefaults(suiteName: suite)!
        defer { defaults.removePersistentDomain(forName: suite) }
        assert(NativeNetworkChoice.read(defaults) == nil)
        assert(!NativeNetworkChoice.canOpenReader(choice: nil, accepted: true, debugBypass: false))
        for choice in [NativeNetworkChoice.offline, .allowed] {
            defaults.set(choice.rawValue, forKey: NativeNetworkChoice.key)
            assert(NativeNetworkChoice.read(UserDefaults(suiteName: suite)!) == choice)
            assert(!NativeNetworkChoice.canOpenReader(choice: choice, accepted: false, debugBypass: false))
            assert(NativeNetworkChoice.canOpenReader(choice: choice, accepted: true, debugBypass: false))
        }
        defaults.set("invalid", forKey: NativeNetworkChoice.key)
        assert(NativeNetworkChoice.read(defaults) == nil)
        var deletion = NativePendingMaterialDeletes()
        assert(deletion.begin("note") && !deletion.begin("note"))
        deletion.finish("note")
        assert(!deletion.includes("note"))
        assert(deletion.begin("note"))
        deletion.finish("note"); deletion.finish("note")
        assert(deletion.ids.isEmpty)
        var loads = NativeMaterialLoadRevision()
        let oldSnapshot = loads.next()
        let deleteAcknowledgement = loads.next()
        assert(!loads.isCurrent(oldSnapshot) && loads.isCurrent(deleteAcknowledgement))
        let newSnapshot = loads.next()
        assert(!loads.isCurrent(deleteAcknowledgement) && loads.isCurrent(newSnapshot))
        var consent = NativeWikipediaConsent()
        var sent: [String] = []
        func dispatch(_ term: String, wikipedia: Bool) {
            if let request = consent.pending, consent.accepts(request, term: term, showingWikipedia: wikipedia) {
                sent.append(request.term)
            }
        }
        dispatch("local", wikipedia: false)
        consent.approve(term: "local", showingWikipedia: false)
        dispatch("local", wikipedia: true)
        consent.approve(term: "  ", showingWikipedia: true)
        assert(sent.isEmpty && consent.pending == nil)
        consent.approve(term: "  approved  ", showingWikipedia: true)
        let first = consent.pending!
        consent.approve(term: "overwritten", showingWikipedia: true)
        dispatch("wrong word", wikipedia: true)
        dispatch("approved", wikipedia: false)
        dispatch("approved", wikipedia: true)
        assert(sent == ["approved"])
        consent.cancel()
        assert(!consent.accepts(first, term: "approved", showingWikipedia: true))
        consent.approve(term: "approved", showingWikipedia: true)
        assert(!consent.accepts(first, term: "approved", showingWikipedia: true))
        print("Passed native data-safety regression assertions.")
    }
}
