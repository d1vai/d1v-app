import XCTest
@testable import D1V

/// One server, several accounts: the bearer token says who is asking.
private final class AccountsTransport: HTTPTransport, @unchecked Sendable {
    private let lock = NSLock()
    private var _rejected: Set<String> = []
    private var _offline = false
    private var _holding: String?
    private var _held: CheckedContinuation<Void, Never>?

    /// The next request with this token waits for `release()`.
    var holding: String? {
        get { lock.withLock { _holding } }
        set { lock.withLock { _holding = newValue } }
    }
    var isHeld: Bool { lock.withLock { _held != nil } }
    func release() {
        lock.withLock { let held = _held; _held = nil; return held }?.resume()
    }

    var rejected: Set<String> {
        get { lock.withLock { _rejected } }
        set { lock.withLock { _rejected = newValue } }
    }
    var offline: Bool {
        get { lock.withLock { _offline } }
        set { lock.withLock { _offline = newValue } }
    }

    /// Tokens are `token-<id>`; a login with code `<id>` answers with that token.
    func send(_ request: URLRequest) async throws -> (Data, HTTPURLResponse) {
        if offline { throw URLError(.notConnectedToInternet) }
        let token = (request.value(forHTTPHeaderField: "Authorization") ?? "").replacingOccurrences(of: "Bearer ", with: "")
        if token == holding {
            holding = nil
            await withCheckedContinuation { continuation in lock.withLock { _held = continuation } }
        }
        var status = 200
        var body = #"{"code":0,"msg":"ok","data":null}"#
        if request.url?.path.hasPrefix("/api/user/login") == true {
            let sent = request.httpBody.flatMap { try? JSONSerialization.jsonObject(with: $0) as? [String: Any] }
            let code = sent?["verify_code"] as? String ?? ""
            body = #"{"code":0,"msg":"ok","data":"token-\#(code)"}"#
        } else if rejected.contains(token) {
            status = 401
            body = #"{"detail":"Not authenticated"}"#
        } else if request.url?.path == "/api/user/info", let id = Int(token.dropFirst("token-".count)) {
            body = #"{"code":0,"msg":"ok","data":{"id":\#(id),"email":"user\#(id)@example.test","referral_code":"R"}}"#
        }
        let response = HTTPURLResponse(url: request.url!, statusCode: status, httpVersion: nil, headerFields: nil)!
        return (Data(body.utf8), response)
    }
}

/// Stands in for the cleanup of the account being left; ends when the test says so.
@MainActor
private final class Cleanup {
    private(set) var tokens: [String?] = []
    private(set) var finished = false
    private var waiting: CheckedContinuation<Void, Never>?
    private var released = false

    func start(_ token: String?) -> Task<Void, Never> {
        tokens.append(token)
        finished = false
        released = false
        return Task {
            await withCheckedContinuation { continuation in
                if released { continuation.resume() } else { waiting = continuation }
            }
            finished = true
        }
    }

    func release() {
        released = true
        waiting?.resume()
        waiting = nil
    }
}

@MainActor
final class AccountSwitchTests: XCTestCase {
    private let suite = "AccountSwitchTests"
    private var defaults: UserDefaults!
    private var keychain: InMemoryKeychain!
    private var transport: AccountsTransport!
    private var api: APIClient!

    override func setUp() async throws {
        defaults = UserDefaults(suiteName: suite)
        defaults.removePersistentDomain(forName: suite)
        keychain = InMemoryKeychain()
        transport = AccountsTransport()
        api = APIClient(baseURL: URL(string: "https://api.example.test")!, transport: transport)
    }

    override func tearDown() async throws {
        defaults.removePersistentDomain(forName: suite)
    }

    private func makeStore() -> AuthStore {
        AuthStore(api: api, keychain: keychain, defaults: defaults)
    }

    /// Signed in as account 2, with account 1 saved.
    private func makeStoreWithTwoAccounts() async throws -> AuthStore {
        let auth = makeStore()
        await auth.restore()
        try await auth.signIn(email: "a@example.test", code: "1")
        auth.beginAddingAccount()
        try await auth.signIn(email: "b@example.test", code: "2")
        return auth
    }

    private func waitUntil(_ condition: @MainActor () -> Bool) async {
        let deadline = Date().addingTimeInterval(2)
        while !condition(), Date() < deadline { try? await Task.sleep(for: .milliseconds(5)) }
        XCTAssertTrue(condition())
    }

    func testAnInstallWithOneStoredTokenListsItsAccountAfterUpgrade() async throws {
        try keychain.set("token-7", for: AuthStore.tokenKey)
        defaults.set(try JSONEncoder().encode(User(id: 7, email: "user7@example.test")), forKey: "auth_user_cache")
        transport.offline = true
        let auth = makeStore()

        await auth.restore()

        XCTAssertTrue(auth.isSignedIn)
        XCTAssertEqual(auth.accounts.map(\.id), [7])
        XCTAssertEqual(keychain.string(for: AuthStore.accountTokenKey(7)), "token-7")
        XCTAssertEqual(keychain.string(for: AuthStore.tokenKey), "token-7")
    }

    func testAddingKeepsTheCurrentAccountAndStoresNoTokenInDefaults() async throws {
        let auth = try await makeStoreWithTwoAccounts()

        XCTAssertEqual(auth.user?.id, 2)
        XCTAssertEqual(auth.otherAccounts.map(\.id), [1])
        XCTAssertFalse(auth.isAddingAccount)
        XCTAssertEqual(keychain.string(for: AuthStore.tokenKey), "token-2")
        XCTAssertEqual(keychain.string(for: AuthStore.accountTokenKey(1)), "token-1")
        XCTAssertEqual(makeStore().accounts.map(\.id), [1, 2])
        for (key, value) in defaults.persistentDomain(forName: suite) ?? [:] {
            let text = (value as? Data).flatMap { String(data: $0, encoding: .utf8) } ?? "\(value)"
            XCTAssertFalse(text.contains("token-"), key)
        }
    }

    func testAddingCanBeAbandoned() async throws {
        let auth = try await makeStoreWithTwoAccounts()
        auth.beginAddingAccount(inSettingsWindow: true)
        XCTAssertTrue(auth.isAddingAccount)
        XCTAssertTrue(auth.addsAccountInSettingsWindow)
        XCTAssertEqual(api.tokenBox.token, "token-2")

        auth.cancelAddingAccount()

        XCTAssertFalse(auth.isAddingAccount)
        XCTAssertFalse(auth.addsAccountInSettingsWindow)
        XCTAssertEqual(auth.user?.id, 2)
        XCTAssertTrue(auth.isSignedIn)
    }

    func testTheNewAccountStartsOnlyAfterTheOldOneIsCleared() async throws {
        let auth = try await makeStoreWithTwoAccounts()
        let cleanup = Cleanup()
        auth.onLeaveAccount = { cleanup.start($0) }
        let session = auth.sessionNumber

        let switching = Task { await auth.switchAccount(to: 1) }
        await waitUntil { auth.phase == .switching }

        XCTAssertEqual(cleanup.tokens, ["token-2"])
        XCTAssertFalse(auth.isSignedIn)
        XCTAssertNil(auth.user)
        XCTAssertNil(api.tokenBox.token)

        cleanup.release()
        await switching.value

        XCTAssertTrue(cleanup.finished)
        XCTAssertEqual(auth.phase, .signedIn)
        XCTAssertEqual(auth.user?.id, 1)
        XCTAssertEqual(api.tokenBox.token, "token-1")
        XCTAssertEqual(keychain.string(for: AuthStore.tokenKey), "token-1")
        XCTAssertGreaterThan(auth.sessionNumber, session)
        XCTAssertEqual(auth.otherAccounts.map(\.id), [2])
    }

    func testSignOutRemovesOnlyTheCurrentAccountAndTheNextSignInWaitsForItsCleanup() async throws {
        let auth = try await makeStoreWithTwoAccounts()
        let cleanup = Cleanup()
        auth.onLeaveAccount = { cleanup.start($0) }

        auth.signOut()

        XCTAssertEqual(auth.phase, .signedOut)
        XCTAssertEqual(auth.accounts.map(\.id), [1])
        XCTAssertNil(keychain.string(for: AuthStore.accountTokenKey(2)))
        XCTAssertNil(keychain.string(for: AuthStore.tokenKey))

        let switching = Task { await auth.switchAccount(to: 1) }
        try await Task.sleep(for: .milliseconds(50))
        XCTAssertFalse(auth.isSignedIn)
        XCTAssertNil(api.tokenBox.token)

        cleanup.release()
        await switching.value
        XCTAssertEqual(auth.user?.id, 1)
        XCTAssertEqual(cleanup.tokens, ["token-2"])
    }

    func testSigningOutAnotherAccountLeavesTheCurrentSessionAlone() async throws {
        let store = try await makeStoreWithTwoAccounts()
        let current = try XCTUnwrap(store.user?.id)
        let other = try XCTUnwrap(store.otherAccounts.first?.id)
        let session = store.sessionNumber
        await store.removeAccount(other)
        XCTAssertEqual(store.accounts.map(\.id), [current])
        XCTAssertNil(keychain.string(for: AuthStore.accountTokenKey(other)))
        XCTAssertEqual(store.phase, .signedIn)
        XCTAssertEqual(store.sessionNumber, session)
    }

    func testSigningOutTheCurrentAccountGoesOnWithAnother() async throws {
        let store = try await makeStoreWithTwoAccounts()
        let current = try XCTUnwrap(store.user?.id)
        let other = try XCTUnwrap(store.otherAccounts.first?.id)
        await store.removeAccount(current)
        XCTAssertEqual(store.accounts.map(\.id), [other])
        XCTAssertEqual(store.user?.id, other)
        XCTAssertEqual(store.phase, .signedIn)
        XCTAssertNil(keychain.string(for: AuthStore.accountTokenKey(current)))
    }

    func testARejectedSavedTokenRemovesThatAccountAndKeepsTheCurrentOne() async throws {
        let auth = try await makeStoreWithTwoAccounts()
        transport.rejected = ["token-1"]

        await auth.switchAccount(to: 1)

        XCTAssertTrue(auth.sessionExpired)
        XCTAssertEqual(auth.accounts.map(\.id), [2])
        XCTAssertNil(keychain.string(for: AuthStore.accountTokenKey(1)))
        XCTAssertEqual(auth.user?.id, 2)
        XCTAssertTrue(auth.isSignedIn)
        XCTAssertEqual(api.tokenBox.token, "token-2")
    }

    func testANetworkFailureOnSwitchChangesNothing() async throws {
        let auth = try await makeStoreWithTwoAccounts()
        transport.offline = true

        await auth.switchAccount(to: 1)

        XCTAssertNotNil(auth.switchError)
        XCTAssertFalse(auth.sessionExpired)
        XCTAssertEqual(auth.accounts.map(\.id), [1, 2])
        XCTAssertEqual(auth.user?.id, 2)
        XCTAssertTrue(auth.isSignedIn)
        XCTAssertFalse(auth.isSwitching)
        XCTAssertEqual(keychain.string(for: AuthStore.accountTokenKey(1)), "token-1")
    }

    func testALateUnauthorizedAnswerForTheOldTokenIsIgnored() async throws {
        let auth = makeStore()
        await auth.restore()
        try await auth.signIn(email: "a@example.test", code: "1")
        transport.holding = "token-1"
        let late = Task { try await auth.refreshUser() }
        await waitUntil { transport.isHeld }
        auth.beginAddingAccount()
        try await auth.signIn(email: "b@example.test", code: "2")

        transport.rejected = ["token-1"]
        transport.release()
        _ = try? await late.value
        try await Task.sleep(for: .milliseconds(100))

        XCTAssertTrue(auth.isSignedIn)
        XCTAssertFalse(auth.sessionExpired)
        XCTAssertEqual(auth.user?.id, 2)
        XCTAssertEqual(auth.accounts.map(\.id), [1, 2])
    }

    func testAnExpiredCurrentSessionRemovesItsAccount() async throws {
        let auth = try await makeStoreWithTwoAccounts()
        transport.rejected = ["token-2"]

        try? await auth.refreshUser()
        await waitUntil { auth.phase == .signedOut }

        XCTAssertTrue(auth.sessionExpired)
        XCTAssertEqual(auth.accounts.map(\.id), [1])
        XCTAssertNil(keychain.string(for: AuthStore.accountTokenKey(2)))
    }

    func testLeavingClearsTheAccountStoresAtOnce() async throws {
        let auth = try await makeStoreWithTwoAccounts()
        let environment = AppEnvironment(api: api, auth: auth, networkPath: FixedNetworkPath(available: false))
        environment.projectList.upsert(Project(id: "p1", name: "Shop", userId: 2))
        environment.router.selection = .plan
        environment.router.shellSheet = .newProject

        await auth.switchAccount(to: 1)

        XCTAssertTrue(environment.projectList.projects.isEmpty)
        XCTAssertEqual(environment.router.selection, .projects)
        XCTAssertNil(environment.router.shellSheet)
        XCTAssertEqual(auth.user?.id, 1)
    }
}
