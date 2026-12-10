import AuthenticationServices
import CryptoKit
import Security
import SwiftUI
import UIKit

/// Custom presentation only; the action still starts Apple's native authorization.
/// AccountAppleLogo uses unmodified Apple artwork with its original padding.
struct NativeAppleSignInButton: View {
    let registerMode: Bool
    let colorScheme: ColorScheme
    var cornerRadius: CGFloat = 26
    var action: () -> Void
    @Environment(\.isEnabled) private var isEnabled
    @Environment(\.nativeUiFont) private var uiFont

    private var title: String { registerMode ? L("通过 Apple 注册") : L("通过 Apple 登录") }

    var body: some View {
        Button(action: action) {
            HStack(spacing: 2) {
                Image("AccountAppleLogo")
                    .renderingMode(.original)
                    .resizable()
                    .scaledToFit()
                    // The supplied artwork is 24 × 44, including built-in padding.
                    .frame(width: 52 * 24 / 44, height: 52)
                    .accessibilityHidden(true)
                Text(title)
                    .font(NativeAccountActionTypography.font(useSystem: uiFont == 1))
                    .foregroundStyle(colorScheme == .dark ? Color.white : Color.black)
                    .lineLimit(1)
                    .minimumScaleFactor(0.85)
            }
            .padding(.horizontal, 24)
            .frame(maxWidth: .infinity)
            .frame(height: 52)
            .background(colorScheme == .dark ? Color.black : Color.white,
                        in: RoundedRectangle(cornerRadius: cornerRadius, style: .continuous))
            .contentShape(RoundedRectangle(cornerRadius: cornerRadius, style: .continuous))
        }
        .buttonStyle(NativeAccountPressStyle())
        .opacity(isEnabled ? 1 : 0.45)
        .accessibilityLabel(title)
        .accessibilityIdentifier("account.apple.signin")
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
