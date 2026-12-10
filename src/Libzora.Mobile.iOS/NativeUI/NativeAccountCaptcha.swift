import SwiftUI
import UIKit
import WebKit

private struct NativeCaptchaRequest: Decodable {
    let enabled: Bool
    let pageUrl: String
}

extension NativeStore {
    /// Retry once only after a server CAPTCHA error. Ordinary login and reading never open a challenge.
    func requestWithCaptcha<Value: Decodable>(_ command: String, _ args: [String: Any] = [:]) async throws -> Value {
        let statusBefore = account
        var original = args
        if command == "settings.account.email.request", let scope = statusBefore?.scope {
            original.merge(scope.bridgeArguments) { _, captured in captured }
        }
        do { return try await request(command, original) }
        catch {
            guard let failure = error as? NativeFailure,
                  failure.code == "CAPTCHA_REQUIRED" || failure.code == "CAPTCHA_INVALID" else { throw error }
            try Task.checkCancellation()
            let action: String
            switch command {
            case "settings.account.register": action = "register"
            case "settings.account.register.resend": action = "register_resend"
            case "settings.account.reset.request": action = "reset_password"
            case "settings.account.email.request": action = "verify_email"
            case "settings.account.login": action = "login"
            default: throw error
            }
            let endpoint = args["serverUrl"] as? String ?? account?.serverUrl ?? ""
            var scope: [String: Any] = ["serverUrl": endpoint, "action": action]
            scope["registrationId"] = args["registrationId"]
            let config: NativeCaptchaRequest = try await request("settings.account.captcha", scope)
            guard config.enabled, let page = URL(string: config.pageUrl) else { throw error }
            guard let token = try await NativeCaptchaController.token(page: page, window: navigationWindow) else {
                throw CancellationError()
            }
            try Task.checkCancellation()
            guard account?.region == statusBefore?.region, account?.serverUrl == statusBefore?.serverUrl,
                  account?.scope == statusBefore?.scope else { throw CancellationError() }
            var retry = original
            retry["turnstileToken"] = token
            return try await request(command, retry)
        }
    }
}

/// An ephemeral, account-only HTTPS WebView. It has no reader bridge or persistent browser profile.
@MainActor
private final class NativeCaptchaController: UIViewController, WKNavigationDelegate, WKUIDelegate, UIAdaptivePresentationControllerDelegate {
    private let page: URL
    private let web: WKWebView
    private var completion: ((Result<String?, Error>) -> Void)?
    private var poll: Task<Void, Never>?
    private var trusted = false
    init(page: URL) {
        self.page = page
        let configuration = WKWebViewConfiguration()
        configuration.websiteDataStore = .nonPersistent()
        web = WKWebView(frame: .zero, configuration: configuration)
        super.init(nibName: nil, bundle: nil)
    }
    required init?(coder: NSCoder) { nil }
    static func token(page: URL, window: UIWindow?) async throws -> String? {
        let local = page.host == "127.0.0.1" || page.host == "localhost" || page.host == "::1"
        guard (page.scheme == "https" || local), page.user == nil, page.password == nil, page.fragment == nil,
              page.path.hasSuffix("/account-challenge"), var presenter = window?.rootViewController else {
            throw NativeFailure(message: L("人机验证页面无法打开，请稍后再试。"))
        }
        while let shown = presenter.presentedViewController { presenter = shown }
        let controller = NativeCaptchaController(page: page)
        let navigation = UINavigationController(rootViewController: controller)
        navigation.modalPresentationStyle = .pageSheet
        navigation.sheetPresentationController?.detents = [.medium()]
        return try await withTaskCancellationHandler {
            try Task.checkCancellation()
            return try await withCheckedThrowingContinuation { continuation in
                controller.completion = { continuation.resume(with: $0) }
                presenter.present(navigation, animated: true)
                navigation.presentationController?.delegate = controller
            }
        } onCancel: {
            Task { @MainActor in controller.finish(nil) }
        }
    }
    override func viewDidLoad() {
        super.viewDidLoad()
        title = L("安全验证")
        view.backgroundColor = .systemBackground
        web.navigationDelegate = self; web.uiDelegate = self; web.allowsLinkPreview = false
        web.translatesAutoresizingMaskIntoConstraints = false
        view.addSubview(web)
        NSLayoutConstraint.activate([
            web.leadingAnchor.constraint(equalTo: view.leadingAnchor, constant: 16),
            web.trailingAnchor.constraint(equalTo: view.trailingAnchor, constant: -16),
            web.topAnchor.constraint(equalTo: view.safeAreaLayoutGuide.topAnchor),
            web.bottomAnchor.constraint(equalTo: view.safeAreaLayoutGuide.bottomAnchor)
        ])
        navigationItem.rightBarButtonItem = UIBarButtonItem(title: L("取消"), style: .plain, target: self, action: #selector(cancel))
        web.load(URLRequest(url: page))
        poll = Task { [weak self] in
            for _ in 0..<1000 {
                do { try await Task.sleep(nanoseconds: 300_000_000) } catch { return }
                guard let self, !Task.isCancelled else { return }
                if self.trusted, let value = try? await self.web.evaluateJavaScript("window.libzoraCaptchaToken || ''"),
                   let token = value as? String, !token.isEmpty, token.utf8.count <= 2048 {
                    self.finish(token); return
                }
            }
            self?.finish(nil)
        }
    }
    @objc private func cancel() { finish(nil) }
    private func finish(_ value: String?) { finish(with: .success(value)) }
    private func finish(with result: Result<String?, Error>) {
        guard let completion else { return }
        self.completion = nil; poll?.cancel(); poll = nil
        web.stopLoading(); web.navigationDelegate = nil; web.uiDelegate = nil
        if let navigation = navigationController, navigation.presentingViewController != nil, !navigation.isBeingDismissed {
            navigation.dismiss(animated: true) { completion(result) }
        } else { completion(result) }
    }
    func presentationControllerDidDismiss(_ presentationController: UIPresentationController) { finish(nil) }
    func webView(_ webView: WKWebView, didFailProvisionalNavigation navigation: WKNavigation!, withError error: Error) {
        finish(with: .failure(NativeFailure(message: L("人机验证页面无法打开，请稍后再试。"))))
    }
    func webView(_ webView: WKWebView, didFail navigation: WKNavigation!, withError error: Error) {
        finish(with: .failure(NativeFailure(message: L("人机验证页面无法打开，请稍后再试。"))))
    }
    func webView(_ webView: WKWebView, didFinish navigation: WKNavigation!) {
        trusted = webView.url?.scheme == page.scheme && webView.url?.host == page.host
            && webView.url?.port == page.port && webView.url?.path == page.path
    }
    func webView(_ webView: WKWebView, decidePolicyFor navigationAction: WKNavigationAction,
                 decisionHandler: @escaping (WKNavigationActionPolicy) -> Void) {
        guard let url = navigationAction.request.url else { decisionHandler(.cancel); return }
        let same = url.scheme == page.scheme && url.host == page.host && url.port == page.port && url.path == page.path
        let challengeFrame = navigationAction.targetFrame?.isMainFrame == false
            && url.scheme == "https" && url.host == "challenges.cloudflare.com"
        if navigationAction.targetFrame?.isMainFrame != false { trusted = false }
        decisionHandler(same || challengeFrame ? .allow : .cancel)
    }
    func webView(_ webView: WKWebView, createWebViewWith configuration: WKWebViewConfiguration,
                 for navigationAction: WKNavigationAction, windowFeatures: WKWindowFeatures) -> WKWebView? { nil }
}
