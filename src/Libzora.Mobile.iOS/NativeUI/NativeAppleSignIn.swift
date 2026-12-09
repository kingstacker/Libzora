import AuthenticationServices
import CryptoKit
import Security
import SwiftUI
import UIKit

struct NativeAppleSignInButton: UIViewRepresentable {
    let registerMode: Bool
    let colorScheme: ColorScheme
    var action: () -> Void
    @Environment(\.isEnabled) private var isEnabled

    func makeCoordinator() -> Coordinator { Coordinator(action: action) }

    func makeUIView(context: Context) -> UIView {
        let container = UIView()
        container.backgroundColor = .clear
        installButton(in: container, coordinator: context.coordinator)
        return container
    }

    func updateUIView(_ uiView: UIView, context: Context) {
        context.coordinator.action = action
        installButton(in: uiView, coordinator: context.coordinator)
        context.coordinator.button?.isEnabled = isEnabled
        context.coordinator.button?.alpha = isEnabled ? 1.0 : 0.45
    }

    @available(iOS 16.0, *)
    func sizeThatFits(_ proposal: ProposedViewSize, uiView: UIView, context: Context) -> CGSize? {
        CGSize(width: proposal.width ?? 280, height: 44)
    }

    private func installButton(in container: UIView, coordinator: Coordinator) {
        let expectedType: ASAuthorizationAppleIDButton.ButtonType = registerMode ? .signUp : .signIn
        let expectedStyle: ASAuthorizationAppleIDButton.Style = colorScheme == .dark ? .white : .black
        if coordinator.currentType == expectedType && coordinator.currentStyle == expectedStyle,
           coordinator.button != nil {
            return
        }
        container.subviews.forEach { $0.removeFromSuperview() }
        let button = ASAuthorizationAppleIDButton(authorizationButtonType: expectedType, authorizationButtonStyle: expectedStyle)
        button.cornerRadius = 10
        button.translatesAutoresizingMaskIntoConstraints = false
        button.accessibilityIdentifier = "account.apple.signin"
        button.accessibilityLabel = L("通过 Apple 登录")
        button.addTarget(coordinator, action: #selector(Coordinator.tapped), for: .touchUpInside)
        container.addSubview(button)
        NSLayoutConstraint.activate([
            button.topAnchor.constraint(equalTo: container.topAnchor),
            button.bottomAnchor.constraint(equalTo: container.bottomAnchor),
            button.leadingAnchor.constraint(equalTo: container.leadingAnchor),
            button.trailingAnchor.constraint(equalTo: container.trailingAnchor),
            button.heightAnchor.constraint(greaterThanOrEqualToConstant: 44)
        ])
        coordinator.button = button
        coordinator.currentType = expectedType
        coordinator.currentStyle = expectedStyle
    }

    final class Coordinator: NSObject {
        var action: () -> Void
        var currentType: ASAuthorizationAppleIDButton.ButtonType?
        var currentStyle: ASAuthorizationAppleIDButton.Style?
        weak var button: ASAuthorizationAppleIDButton?

        init(action: @escaping () -> Void) { self.action = action }

        @objc func tapped() { action() }
    }
}

struct NativeAppleSignInCredential {
    /// Device-only identifier for Apple's credential-state checks; never sent to an account server.
    let userIdentifier: String
    let identityToken: String
    let authorizationCode: String?
    let nonce: String
    let email: String?
    let displayName: String?

    var bridgeArguments: [String: Any] {
        var args: [String: Any] = [
            "identityToken": identityToken,
            "nonce": nonce,
            // Same-process completion event only; the managed request DTO excludes this field.
            "appleUserIdentifier": userIdentifier
        ]
        if let authorizationCode, !authorizationCode.isEmpty {
            args["authorizationCode"] = authorizationCode
        }
        if let email, !email.isEmpty {
            args["email"] = email
        }
        if let displayName, !displayName.isEmpty {
            args["displayName"] = displayName
        }
        return args
    }
}

/// Runs Apple's native Sign in with Apple sheet with a SHA-256 nonce and
/// returns `nil` when the user cancels.
@MainActor
final class NativeAppleSignInCoordinator: NSObject, ASAuthorizationControllerDelegate,
    ASAuthorizationControllerPresentationContextProviding {
    private weak var anchorWindow: UIWindow?
    private var continuation: CheckedContinuation<NativeAppleSignInCredential?, Error>?
    private var rawNonce = ""
    private var activeController: ASAuthorizationController?

    static func authorize(in window: UIWindow?) async throws -> NativeAppleSignInCredential? {
        let coordinator = NativeAppleSignInCoordinator()
        return try await coordinator.run(in: window)
    }

    private func run(in window: UIWindow?) async throws -> NativeAppleSignInCredential? {
        anchorWindow = window
        let nonce = Self.generateNonce()
        rawNonce = nonce

        let request = ASAuthorizationAppleIDProvider().createRequest()
        request.requestedScopes = [.fullName, .email]
        request.nonce = Self.sha256Hex(nonce)

        let controller = ASAuthorizationController(authorizationRequests: [request])
        controller.delegate = self
        controller.presentationContextProvider = self
        activeController = controller

        return try await withCheckedThrowingContinuation { continuation in
            self.continuation = continuation
            controller.performRequests()
        }
    }

    nonisolated func presentationAnchor(for controller: ASAuthorizationController) -> ASPresentationAnchor {
        MainActor.assumeIsolated {
            if let anchorWindow { return anchorWindow }
            if let active = UIApplication.shared.connectedScenes
                .compactMap({ $0 as? UIWindowScene })
                .flatMap(\.windows)
                .first(where: { $0.isKeyWindow }) {
                return active
            }
            return UIWindow()
        }
    }

    nonisolated func authorizationController(
        controller: ASAuthorizationController,
        didCompleteWithAuthorization authorization: ASAuthorization
    ) {
        MainActor.assumeIsolated {
            defer { activeController = nil }
            guard let appleID = authorization.credential as? ASAuthorizationAppleIDCredential,
                  let tokenData = appleID.identityToken,
                  let identityToken = String(data: tokenData, encoding: .utf8),
                  !identityToken.isEmpty else {
                finish(with: .failure(NativeFailure(message: L("未能获取 Apple 登录凭证，请重试。"))))
                return
            }
            let authCode = appleID.authorizationCode.flatMap { String(data: $0, encoding: .utf8) }
            let formattedName: String? = appleID.fullName.flatMap { components in
                let text = PersonNameComponentsFormatter().string(from: components)
                    .trimmingCharacters(in: .whitespacesAndNewlines)
                return text.isEmpty ? nil : text
            }
            let credential = NativeAppleSignInCredential(
                userIdentifier: appleID.user,
                identityToken: identityToken,
                authorizationCode: authCode,
                nonce: rawNonce,
                email: appleID.email,
                displayName: formattedName
            )
            finish(with: .success(credential))
        }
    }

    nonisolated func authorizationController(
        controller: ASAuthorizationController,
        didCompleteWithError error: Error
    ) {
        MainActor.assumeIsolated {
            defer { activeController = nil }
            if let authError = error as? ASAuthorizationError, authError.code == .canceled {
                finish(with: .success(nil))
                return
            }
            finish(with: .failure(NativeFailure(message: L("Apple 登录失败，请重试。"))))
        }
    }

    private func finish(with result: Result<NativeAppleSignInCredential?, Error>) {
        guard let continuation else { return }
        self.continuation = nil
        continuation.resume(with: result)
    }

    private static func generateNonce(length: Int = 32) -> String {
        let charset = Array("0123456789ABCDEFGHIJKLMNOPQRSTUVXYZabcdefghijklmnopqrstuvwxyz-._")
        var bytes = [UInt8](repeating: 0, count: length)
        let status = SecRandomCopyBytes(kSecRandomDefault, bytes.count, &bytes)
        if status != errSecSuccess {
            return UUID().uuidString.replacingOccurrences(of: "-", with: "")
        }
        return String(bytes.map { charset[Int($0) % charset.count] })
    }

    private static func sha256Hex(_ input: String) -> String {
        let digest = SHA256.hash(data: Data(input.utf8))
        return digest.map { String(format: "%02x", $0) }.joined()
    }
}
