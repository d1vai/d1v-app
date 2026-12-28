import Foundation
import Observation

/// An account kept on this device for switching. Holds nothing secret: its token is in the
/// Keychain under a key of its own.
public struct SavedAccount: Codable, Equatable, Identifiable, Sendable {
    public var id: Int
    public var email: String?
    public var name: String
    public var avatarURL: String

    init(_ user: User) {
        id = user.id
        email = user.email
        name = user.profileName
        avatarURL = user.picture
    }
}

/// Owns the signed-in session: token (Keychain), current user, every sign-in flow and the other
/// accounts saved on this device.
@MainActor
@Observable
public final class AuthStore {
    public enum Phase: Equatable, Sendable {
        /// Reading the stored session at launch.
        case restoring
        case signedOut
        /// Leaving one account for another: nothing of either is shown until the old one is cleared.
        case switching
        case signedIn
    }

    public static let tokenKey = "auth_token"
    public static let defaultInviteCode = "D1VLAB"
    private static let cachedUserKey = "auth_user_cache"
    private static let accountsKey = "auth_accounts"

    static func accountTokenKey(_ id: Int) -> String { "\(tokenKey).account.\(id)" }

    public private(set) var phase: Phase = .restoring
    public private(set) var user: User?
    /// Set when the server rejected the stored token; the login page shows a notice.
    public var sessionExpired = false

    public var isSignedIn: Bool { phase == .signedIn }

    /// Every account saved on this device, the current one included, in the order added.
    public private(set) var accounts: [SavedAccount] = []
    public var otherAccounts: [SavedAccount] { accounts.filter { $0.id != user?.id } }
    /// The sign-in screen is shown to add an account; the current one stays signed in until
    /// another sign-in succeeds.
    public private(set) var isAddingAccount = false
    private var addsAccountInSettings = false
    var addsAccountInSettingsWindow: Bool { isAddingAccount && addsAccountInSettings }
    public private(set) var isSwitching = false
    /// Why the last switch did not happen.
    public var switchError: String?
    /// Bumped each time an account starts a session, so views rebuild their state.
    public private(set) var sessionNumber = 0
    /// Changes whenever the account or the phase does; for `.task(id:)`.
    public var sessionKey: String { "\(phase) \(sessionNumber)" }

    /// Clears what belongs to the account being left. Gets its token when the user leaves it, nil
    /// when the server rejected the token. The next account starts only after the task ends.
    @ObservationIgnored public var onLeaveAccount: (@MainActor (String?) -> Task<Void, Never>)?
    @ObservationIgnored private var cleanup: Task<Void, Never>?
    /// Bumped by every change of session, to drop the result of an overtaken one.
    @ObservationIgnored private var epoch = 0

    /// The sign-in the user is finishing in the browser.
    public private(set) var browserSignIn: BrowserSignIn?
    /// Why the browser's answer did not sign the user in; it arrives as a link, not to a caller.
    public var browserSignInError: String?

    @ObservationIgnored private let api: APIClient
    @ObservationIgnored private let keychain: KeychainStoring
    @ObservationIgnored private let authService: AuthService
    @ObservationIgnored private let userService: UserService
    @ObservationIgnored private let defaults: UserDefaults
    @ObservationIgnored private let persistsUser: Bool
    @ObservationIgnored private lazy var oauthSession = OAuthSession()
    @ObservationIgnored private var pendingProvider: OAuthProvider?

    public init(api: APIClient, keychain: KeychainStoring = KeychainStore(), defaults: UserDefaults = .standard, persistsUser: Bool = true) {
        self.api = api
        self.keychain = keychain
        self.defaults = defaults
        self.persistsUser = persistsUser
        self.authService = AuthService(api: api)
        self.userService = UserService(api: api)
        if persistsUser, let data = defaults.data(forKey: AuthStore.accountsKey) {
            accounts = (try? JSONDecoder().decode([SavedAccount].self, from: data)) ?? []
        }
        api.setUnauthorizedHandler { [weak self] token in
            Task { @MainActor in self?.expireSession(token: token) }
        }
    }

    /// A store that starts signed in with the given user and token (demo mode, previews, tests).
    public convenience init(api: APIClient, signedInAs user: User, token: String) {
        self.init(api: api, keychain: InMemoryKeychain([AuthStore.tokenKey: token]), persistsUser: false)
        api.tokenBox.token = token
        self.user = user
        remember(user, token: token)
        self.phase = .signedIn
    }

    // MARK: - Launch

    /// Restores the stored session. Shows cached user data immediately, then refreshes it.
    public func restore() async {
        guard phase == .restoring else { return }
        guard let token = APIClient.normalizedToken(keychain.string(for: AuthStore.tokenKey)) else {
            phase = .signedOut
            return
        }
        api.tokenBox.token = token
        if persistsUser, let data = defaults.data(forKey: AuthStore.cachedUserKey) {
            user = try? JSONDecoder().decode(User.self, from: data)
        }
        // An install from before account switching has only the active token: list it at once.
        if let user { remember(user, token: token) }
        phase = .signedIn
        try? await refreshUser()
    }

    // MARK: - Sign-in flows

    public func sendVerificationCode(to email: String) async throws {
        try await authService.sendVerificationCode(email: email)
    }

    public func signIn(email: String, code: String) async throws {
        try await completeLogin(token: authService.login(email: email, code: code))
    }

    public func signIn(email: String, password: String) async throws {
        try await completeLogin(token: authService.login(email: email, password: password))
    }

    /// Native Sign in with Apple (iOS).
    public func signInWithApple(_ request: AppleLoginRequest) async throws {
        try await completeLogin(token: authService.appleLogin(request))
    }

    /// Web OAuth in a system authentication session.
    public func signIn(with provider: OAuthProvider) async throws {
        pendingProvider = provider
        defer { pendingProvider = nil }
        let start = try authService.oauthStartURL(provider: provider)
        let callback = try await oauthSession.authenticate(url: start)
        let code = try OAuthCallback.code(from: callback)
        try await completeLogin(token: authService.oauthExchange(provider: provider, code: code))
    }

    /// Starts "Continue with D1V" and returns the page to open. The answer comes back through
    /// `handleLoginCallback(_:)`.
    public func beginBrowserSignIn() -> URL {
        let request = BrowserSignIn()
        browserSignIn = request
        browserSignInError = nil
        return request.url(device: Self.deviceKind)
    }

    public func cancelBrowserSignIn() { browserSignIn = nil }

    /// "Continue with D1V" in the system's authentication session, which returns by itself.
    /// The App Store builds use this; App Review turns down a sign-in that leaves for the browser.
    public func signInWithD1V() async throws {
        let start = beginBrowserSignIn()
        defer { browserSignIn = nil }
        try await finishBrowserSignIn(oauthSession.authenticate(url: start))
    }

    /// Only the kind of device: its name can hold the user's own.
    private static var deviceKind: String {
        #if os(macOS)
        "Mac"
        #else
        "iPhone / iPad"
        #endif
    }

    private func finishBrowserSignIn(_ url: URL) async throws {
        guard let request = browserSignIn, request.matches(url) else { return }
        // A second copy of the same link finds nothing to answer.
        browserSignIn = nil
        let code = try OAuthCallback.code(from: url)
        try await completeLogin(token: authService.browserExchange(code: code, verifier: request.verifier))
    }

    /// Handles a `d1vai://login` deep link delivered outside the authentication session.
    /// Returns false when the URL is not a login callback this store can finish.
    @discardableResult
    public func handleLoginCallback(_ url: URL) async throws -> Bool {
        if BrowserSignIn.isCallback(url) {
            guard !isSignedIn || isAddingAccount, browserSignIn?.matches(url) == true else { return false }
            do {
                try await finishBrowserSignIn(url)
            } catch {
                browserSignInError = error.asAPIError.userMessage
                throw error
            }
            return true
        }
        guard OAuthCallback.isLoginCallback(url), !isSignedIn || isAddingAccount,
              let provider = OAuthCallback.provider(from: url) ?? pendingProvider else {
            return false
        }
        let code = try OAuthCallback.code(from: url)
        try await completeLogin(token: authService.oauthExchange(provider: provider, code: code))
        return true
    }

    // MARK: - Accounts

    /// Shows the sign-in screen while the current account stays as it is.
    public func beginAddingAccount(inSettingsWindow: Bool = false) {
        guard isSignedIn else { return }
        switchError = nil
        addsAccountInSettings = inSettingsWindow
        isAddingAccount = true
    }

    public func cancelAddingAccount() {
        isAddingAccount = false
        browserSignIn = nil
    }

    /// Signs out of one account. The others stay saved and signed in.
    public func removeAccount(_ id: Int) async {
        guard id == user?.id, isSignedIn else { return forget(id) }
        let next = otherAccounts.first?.id
        signOut()
        // The user still has an account here: go on with it rather than ask them to choose.
        if let next { await switchAccount(to: next) }
    }

    /// Signs in to a saved account. The token is checked first, so nothing changes when the
    /// server cannot be reached; a rejected token removes the account.
    public func switchAccount(to id: Int) async {
        guard !isSwitching, phase == .signedIn || phase == .signedOut else { return }
        if isSignedIn, user?.id == id { return cancelAddingAccount() }
        isSwitching = true
        defer { isSwitching = false }
        switchError = nil
        sessionExpired = false
        guard let token = APIClient.normalizedToken(keychain.string(for: AuthStore.accountTokenKey(id))) else {
            forget(id)
            sessionExpired = true
            return
        }
        let started = epoch
        do {
            let fresh = try await UserService(api: api.scoped(token: token)).info()
            guard started == epoch else { return }
            try await activate(token: token, user: fresh)
        } catch {
            guard started == epoch else { return }
            let apiError = error.asAPIError
            if apiError.isUnauthorized {
                forget(id)
                sessionExpired = true
            } else if !apiError.isCancelled {
                switchError = apiError.userMessage
            }
        }
    }

    /// Saves or updates the account. Does nothing when its token cannot be stored.
    private func remember(_ user: User, token: String) {
        let key = AuthStore.accountTokenKey(user.id)
        if keychain.string(for: key) != token {
            guard (try? keychain.set(token, for: key)) != nil else { return }
        }
        // A token belongs to one account: drop an entry that holds it under another id.
        for other in accounts where other.id != user.id && keychain.string(for: AuthStore.accountTokenKey(other.id)) == token {
            forget(other.id)
        }
        let account = SavedAccount(user)
        if let index = accounts.firstIndex(where: { $0.id == user.id }) {
            guard accounts[index] != account else { return }
            accounts[index] = account
        } else {
            accounts.append(account)
        }
        saveAccounts()
    }

    private func forget(_ id: Int) {
        keychain.remove(AuthStore.accountTokenKey(id))
        accounts.removeAll { $0.id == id }
        saveAccounts()
    }

    private func saveAccounts() {
        guard persistsUser, let data = try? JSONEncoder().encode(accounts) else { return }
        defaults.set(data, forKey: AuthStore.accountsKey)
    }

    // MARK: - Session

    public func refreshUser() async throws {
        let token = api.tokenBox.token
        let fresh = try await userService.info()
        // Another account may have taken over while the request was in flight.
        guard phase == .signedIn, token == api.tokenBox.token else { return }
        user = fresh
        cacheUser()
    }

    /// Signing out only clears local state; the server keeps no session to revoke. The account
    /// is removed from the saved ones.
    public func signOut() {
        if isSignedIn, let token = api.tokenBox.token {
            if let id = user?.id { forget(id) }
            leaveAccount(token)
        }
        clearSession()
        sessionExpired = false
    }

    private func completeLogin(token rawToken: String) async throws {
        guard let token = APIClient.normalizedToken(rawToken) else {
            throw APIError.decoding(message: "Empty token")
        }
        // The shared client keeps the current account's token until this one is accepted.
        let users = UserService(api: api.scoped(token: token))
        var fresh = try await users.info()
        if !fresh.hasReferralCode {
            // New accounts are attached to the default invitation. Best effort: a failure
            // here must not block sign-in.
            if (try? await users.acceptInvitation(code: AuthStore.defaultInviteCode)) != nil {
                fresh = (try? await users.info()) ?? fresh
            }
        }
        try await activate(token: token, user: fresh)
    }

    /// Makes `token` the session. Leaving another account, its cleanup ends before the new
    /// token is used or the new user shown.
    private func activate(token: String, user fresh: User) async throws {
        let changes = isSignedIn && user?.id != fresh.id
        let leaving = changes ? api.tokenBox.token : nil
        try keychain.set(token, for: AuthStore.tokenKey)
        remember(fresh, token: token)
        cache(fresh)
        sessionExpired = false
        switchError = nil
        if changes {
            api.tokenBox.token = nil
            user = nil
            phase = .switching
            leaveAccount(leaving)
        }
        epoch += 1
        let mine = epoch
        if let cleanup { await cleanup.value }
        guard mine == epoch else { return }
        api.tokenBox.token = token
        user = fresh
        isAddingAccount = false
        if phase != .signedIn { sessionNumber += 1 }
        phase = .signedIn
    }

    private func leaveAccount(_ token: String?) {
        cleanup = onLeaveAccount?(token)
    }

    /// Only for the token in use: a late answer to a request of the previous account says
    /// nothing about this one.
    private func expireSession(token: String) {
        guard phase == .signedIn, token == APIClient.normalizedToken(api.tokenBox.token) else { return }
        if let id = user?.id { forget(id) }
        leaveAccount(nil)
        clearSession()
        sessionExpired = true
    }

    private func clearSession() {
        epoch += 1
        api.tokenBox.token = nil
        keychain.remove(AuthStore.tokenKey)
        if persistsUser { defaults.removeObject(forKey: AuthStore.cachedUserKey) }
        user = nil
        isAddingAccount = false
        browserSignIn = nil
        phase = .signedOut
    }

    private func cacheUser() {
        guard let user else { return }
        if let token = APIClient.normalizedToken(api.tokenBox.token) { remember(user, token: token) }
        cache(user)
    }

    private func cache(_ user: User) {
        guard persistsUser, let data = try? JSONEncoder().encode(user) else { return }
        defaults.set(data, forKey: AuthStore.cachedUserKey)
    }
}
