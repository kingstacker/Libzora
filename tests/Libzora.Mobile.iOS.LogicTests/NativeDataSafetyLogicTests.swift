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
        var deletion = NativePendingMaterialDeletes()
        assert(deletion.begin("note") && !deletion.begin("note"))
        deletion.finish("note")
        assert(!deletion.includes("note"))
        assert(deletion.begin("note"))
        deletion.finish("note"); deletion.finish("note")
        assert(deletion.ids.isEmpty)
        assert(!NativeMaterialExportPolicy.canExport(count: 0, loading: false, busy: false))
        assert(!NativeMaterialExportPolicy.canExport(count: 2, loading: true, busy: false))
        assert(!NativeMaterialExportPolicy.canExport(count: 2, loading: false, busy: true))
        assert(NativeMaterialExportPolicy.canExport(count: 1, loading: false, busy: false))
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
        consent.selectTab(term: "local", showingWikipedia: false)
        dispatch("local", wikipedia: true)
        consent.selectTab(term: "  ", showingWikipedia: true)
        assert(sent.isEmpty && consent.pending == nil)
        consent.selectTab(term: "  approved  ", showingWikipedia: true)
        let first = consent.pending!
        consent.selectTab(term: "overwritten", showingWikipedia: true)
        dispatch("wrong word", wikipedia: true)
        dispatch("approved", wikipedia: false)
        dispatch("approved", wikipedia: true)
        assert(sent == ["approved"])
        consent.selectTab(term: "approved", showingWikipedia: false)
        assert(consent.pending == nil)
        consent.selectTab(term: "approved", showingWikipedia: true, hasArticle: true)
        assert(consent.pending == nil)
        assert(!consent.accepts(first, term: "approved", showingWikipedia: true))
        consent.selectTab(term: "approved", showingWikipedia: true)
        assert(!consent.accepts(first, term: "approved", showingWikipedia: true))
        print("Passed native data-safety regression assertions.")
    }
}
