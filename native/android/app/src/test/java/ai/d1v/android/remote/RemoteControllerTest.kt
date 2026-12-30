package ai.d1v.android.remote

import ai.d1v.android.R
import ai.d1v.android.demo.DemoRemote
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.ExperimentalCoroutinesApi
import kotlinx.coroutines.test.*
import org.junit.After
import org.junit.Assert.*
import org.junit.Before
import org.junit.Test

@OptIn(ExperimentalCoroutinesApi::class)
class RemoteControllerTest {
    private val dispatcher = StandardTestDispatcher()
    @Before fun setUp() = Dispatchers.setMain(dispatcher)
    @After fun tearDown() = Dispatchers.resetMain()

    private fun TestScope.startPairing(backend: RemoteBackend, service: MutableList<Boolean>): RemoteController {
        val c = RemoteController(backend) { service.add(it) }
        c.refresh(); runCurrent()
        c.open(c.hosts.first { !it.allowed && it.online })
        return c
    }

    @Test fun leavingBeforeCodeAndReturningKeepsTheSameAttempt() = runTest(dispatcher) {
        val service = mutableListOf<Boolean>()
        val c = startPairing(DemoRemote(holdsPairing = true), service)
        c.suspendScreen()
        runCurrent()
        val code = c.pairing as Pairing.Code
        repeat(3) {
            advanceTimeBy(60_000)
            c.resumeScreen()
            assertSame(code, c.pairing)
            c.suspendScreen()
        }
        assertEquals(listOf(true), service)
        c.resumeScreen()
        c.leaveHost(); runCurrent()
        assertNull(c.pairing)
        assertEquals(listOf(true, false), service)
        c.close()
    }

    @Test fun approvalInBackgroundDoesNotLoadSessionsOrPairAgain() = runTest(dispatcher) {
        val service = mutableListOf<Boolean>()
        val backend = DemoRemote()
        val c = startPairing(backend, service)
        runCurrent()
        c.suspendScreen()
        advanceTimeBy(4_000); runCurrent()
        assertEquals(Pairing.Approved(Grant.CONTROL), c.pairing)
        assertEquals(Phase.SUSPENDED, c.phase)
        assertFalse("sessions.list" in backend.calls)
        assertEquals(listOf(true, false), service)
        c.resumeScreen(); runCurrent()
        assertTrue(c.ready)
        assertTrue(c.sessionsListed)
        c.finishPairing()
        c.suspendScreen()
        assertEquals(Phase.SUSPENDED, c.phase)
        assertEquals(listOf(true, false), service)
        c.close()
    }

    @Test fun backgroundRefusalAndExpiryNeedExplicitRetry() = runTest(dispatcher) {
        for (reason in listOf("declined", "expired", "network")) {
            val service = mutableListOf<Boolean>()
            val c = startPairing(DemoRemote(refusal = reason), service)
            c.suspendScreen(); runCurrent()
            c.resumeScreen(); runCurrent()
            assertEquals(Pairing.Failed(reason), c.pairing)
            assertEquals(listOf(true, false), service)
            c.retry(); runCurrent()
            assertEquals(listOf(true, false, true, false), service)
            c.close()
        }
    }

    @Test fun closingWhileWaitingEndsBackgroundWork() = runTest(dispatcher) {
        val service = mutableListOf<Boolean>()
        val c = startPairing(DemoRemote(holdsPairing = true), service)
        runCurrent()
        c.suspendScreen()
        c.close(); runCurrent()
        assertNull(c.pairing)
        assertEquals(listOf(true, false), service)
    }

    /** A backend whose connections all fail with one reason. */
    private class Refusing(private val reason: String) : RemoteBackend {
        var attempts = 0
        val forgotten = mutableListOf<String>()
        override fun signedIn() = true
        override suspend fun computers() = ComputerList(listOf(Computer("h1", "Mac", "macos", "", true, allowed = true)), null, "a@example.com")
        override suspend fun use(hostId: String) = Unit
        override suspend fun connect(host: Computer, events: LinkEvents) { attempts++; throw RemoteFailure(reason) }
        override suspend fun forget(hostId: String) { forgotten += hostId }
        override fun remember(hostId: String, access: Grant) = Unit
    }

    private fun TestScope.refused(reason: String): Pair<Refusing, RemoteController> {
        val backend = Refusing(reason)
        val c = RemoteController(backend)
        c.refresh(); runCurrent()
        c.open(c.hosts.first())
        advanceTimeBy(4_000); runCurrent()
        return backend to c
    }

    private fun TestScope.assertStops(reason: String, keepsPin: Boolean) {
        val (backend, c) = refused(reason)
        assertEquals("$reason is not retried", 1, backend.attempts)
        assertEquals(if (keepsPin) emptyList<String>() else listOf("h1"), backend.forgotten)
        assertEquals(Phase.STOPPED, c.phase)
        assertEquals(reason, c.fault)
        c.close()
    }

    @Test fun relayStatusesAndCloseCodesMapLikeTheAppleClient() {
        assertEquals("paused", RemoteFailure.ofStatus(402).reason)
        assertEquals("paused", RemoteFailure.ofClose(4402).reason)
        assertEquals("turned_off", RemoteFailure.ofStatus(404).reason)
        assertEquals("unavailable", RemoteFailure.ofStatus(502).reason)
        assertEquals("offline", RemoteFailure.ofStatus(503).reason)
        assertEquals("removed", RemoteFailure.ofClose(4403).reason)
        assertEquals("not_paired", RemoteFailure.ofFrame("not_paired").reason)
        assertEquals(R.string.remote_e_turned_off, reasonText("turned_off"))
    }

    @Test fun aPausedComputerIsNotRetriedAndKeepsItsKey() = runTest(dispatcher) {
        val (backend, c) = refused("paused")
        assertEquals(1, backend.attempts)
        assertTrue(backend.forgotten.isEmpty())
        assertTrue(c.hosts.first().paused)
        assertEquals(Phase.STOPPED, c.phase)
        c.close()
    }

    @Test fun cloudComputerTurnedOffKeepsThePin() = runTest(dispatcher) { assertStops("turned_off", keepsPin = true) }
    @Test fun removalByTheRelayForgetsThePin() = runTest(dispatcher) { assertStops("removed", keepsPin = false) }
    @Test fun removalByTheComputerForgetsThePin() = runTest(dispatcher) { assertStops("not_paired", keepsPin = false) }
    @Test fun aChangedKeyStopsButIsNeverForgottenSilently() = runTest(dispatcher) { assertStops("changed_key", keepsPin = true) }

    @Test fun aLostNetworkIsRetriedAndKeepsThePin() = runTest(dispatcher) {
        val (backend, c) = refused("network")
        assertTrue(backend.attempts > 1)
        assertTrue(backend.forgotten.isEmpty())
        assertEquals(Phase.RECONNECTING, c.phase)
        c.close()
    }

    private fun TestScope.opened(backend: RemoteBackend): RemoteController {
        val c = RemoteController(backend)
        c.refresh(); runCurrent()
        c.open(c.hosts.first { it.id == "demo-macbook" }); runCurrent()
        return c
    }

    @Test fun stalledProbeReconnectsOnceAndReplaysFromLastEvent() = runTest(dispatcher) {
        val demo = DemoRemote()
        var attempts = 0
        var checks = 0
        var cursor = 0L
        val backend = object : RemoteBackend by demo {
            override suspend fun connect(host: Computer, events: LinkEvents) {
                attempts++
                demo.connect(host, object : LinkEvents by events {
                    override suspend fun ready(rpc: Rpc) {
                        events.ready(object : Rpc {
                            override suspend fun call(method: String, params: org.json.JSONObject?): org.json.JSONObject {
                                if (method == "remote.self" && ++checks == 2) kotlinx.coroutines.awaitCancellation()
                                if (method == "events.subscribe" && params?.has("session_id") == true) {
                                    cursor = params.getLong("after_seq")
                                    if (attempts == 2) for (offset in listOf(2L, 1L, 2L)) {
                                        events.notify(this, "event", obj("session_id" to "ses_checkout",
                                            "seq" to cursor + offset, "type" to "message", "role" to "user", "text" to "new"))
                                    }
                                }
                                return rpc.call(method, params)
                            }
                        })
                    }
                })
            }
        }
        val c = opened(backend)
        c.openSession("ses_checkout"); runCurrent()
        val seen = c.timeline.seen
        c.suspendScreen(); c.resumeScreen()
        advanceTimeBy(2_999); assertEquals(1, attempts)
        advanceTimeBy(2); runCurrent()
        assertEquals(2, attempts)
        assertEquals(seen, cursor)
        assertEquals(seen + 2, c.timeline.seen)
        assertTrue(c.timeline.rows.keys.containsAll(listOf(seen + 1, seen + 2)))
        assertTrue(c.loaded)
        c.close()
    }

    @Test fun shortSwitchProbesAndLongSwitchReplaysWithoutReloadingHistory() = runTest(dispatcher) {
        val backend = DemoRemote()
        val c = opened(backend)
        c.openSession("ses_checkout"); runCurrent()
        c.setText("unfinished")
        val seen = c.timeline.seen
        assertTrue(seen > 0)
        val calls = backend.calls.size
        c.suspendScreen(); advanceTimeBy(60_000)
        c.resumeScreen(); runCurrent()
        assertTrue(c.ready)
        assertEquals(listOf("remote.self"), backend.calls.drop(calls))
        advanceTimeBy(61_000)
        assertTrue(c.ready)
        c.suspendScreen(); advanceTimeBy(120_001)
        assertEquals(Phase.SUSPENDED, c.phase)
        c.resumeScreen(); runCurrent()
        assertTrue(c.loaded)
        assertEquals("unfinished", c.draft)
        assertTrue(c.timeline.seen >= seen)
        assertEquals(1, backend.calls.count { it == "events.list" })
        c.close()
    }

    @Test fun approvalsAreAnsweredOnceAndAlwaysAllowNeedsFullControl() = runTest(dispatcher) {
        val backend = DemoRemote()
        val c = opened(backend)
        assertEquals(Phase.CONNECTED, c.phase)
        c.openSession("ses_checkout"); runCurrent()
        val approval = c.timeline.approvals.getValue("ap_1")
        c.respond(approval, "allow_always")
        c.respond(approval, "allow_once")
        c.respond(approval, "allow_once")
        runCurrent()
        assertEquals(1, backend.calls.count { it == "approvals.respond" })
        assertTrue(c.timeline.approvals.isEmpty())
        c.close()
    }

    @Test fun bypassNeedsFullControlAndTheOwnerCheck() = runTest(dispatcher) {
        for ((level, confirmed, sent) in listOf(Triple(Grant.CONTROL, true, 0), Triple(Grant.FULL, false, 0), Triple(Grant.FULL, true, 1))) {
            val backend = DemoRemote(level)
            val c = opened(backend)
            c.openSession("ses_docs"); runCurrent()
            c.changePreset("full_access", confirmed); runCurrent()
            assertEquals("$level $confirmed", sent, backend.calls.count { it == "sessions.update" })
            c.close()
        }
    }

    @Test fun viewOnlyAccessSendsNothing() = runTest(dispatcher) {
        val backend = DemoRemote(Grant.VIEW)
        val c = opened(backend)
        c.openSession("ses_docs"); runCurrent()
        c.send("hello"); c.interrupt(); c.archive(); c.fork(c.session!!); runCurrent()
        assertFalse(c.switchProvider("codex", "work"))
        assertFalse(backend.calls.any { it == "sessions.fork" || it == "account.switch" })
        assertFalse(backend.calls.any { it in setOf("sessions.send", "sessions.interrupt", "sessions.archive") })
        assertFalse(c.mayCreate)
        c.close()
    }

    @Test fun forksIncludeTheAnswerEvenAcrossPages() {
        fun end(i: Long) = obj("session_id" to "s", "seq" to i, "type" to "turn_finished")
        val t = Timeline().append("s", end(12)).prepend("s", listOf(end(5)))
        assertEquals(5L, t.forkEnd(4))
        assertEquals(12L, t.forkEnd(8))
        assertNull(t.forkEnd(13))
    }

    @Test fun selectedMentionsAndSideQuestionsUseTheirOwnWireFields() = runTest(dispatcher) {
        val backend = DemoRemote(Grant.CONTROL)
        val c = opened(backend)
        c.openSession("ses_docs"); runCurrent()
        val other = c.sessions.first { it.id != c.selected }
        c.setText("Read " + other.mentionToken); c.send(); runCurrent()
        val sent = backend.requests.last().second
        assertEquals(other.id, sent.getJSONArray("mentions").getJSONObject(0).getString("session_id"))
        c.setText("/goal finish"); c.send(); runCurrent()
        assertFalse(backend.requests.last().second.has("mentions"))
        assertEquals("Goal — finish", backend.requests.last().second.getString("text"))
        c.setText("/btw why"); c.send(); runCurrent()
        assertEquals("ses_side", c.selected)
        c.close()
    }

    @Test fun forkSelectsTheBranchAndOnlySendsACutoffForMessages() = runTest(dispatcher) {
        val backend = DemoRemote(Grant.CONTROL)
        val c = opened(backend)
        c.openSession("ses_docs"); runCurrent()
        val source = c.session!!
        c.fork(source, 2); runCurrent()
        assertEquals("ses_branch", c.selected)
        assertEquals(2L, backend.forkParams!!.getLong("through_seq"))
        c.fork(source); runCurrent()
        assertFalse(backend.forkParams!!.has("through_seq"))
        assertTrue(c.switchProvider("claude", "work"))
        assertFalse(c.switchProvider("other", "work"))
        c.close()
    }

    @Test fun theModelListAsksForTheComputersAgents() = runTest(dispatcher) {
        val c = opened(DemoRemote())
        c.openSession("ses_docs"); runCurrent()
        val ids = c.catalog?.providers?.map { it.id }.orEmpty()
        assertTrue("$ids", ids.containsAll(listOf("agent:codex", "agent:claude")))
        c.close()
    }

    @Test fun aNewSessionSendsItsFirstMessageOnce() = runTest(dispatcher) {
        val backend = DemoRemote()
        val c = opened(backend)
        var done = false
        c.create(c.folderChoices.first(), "ask", null, "Do it") { done = true }
        c.create(c.folderChoices.first(), "ask", null, "Do it")
        runCurrent()
        assertTrue(done)
        assertEquals(1, backend.calls.count { it == "sessions.create" })
        assertEquals(1, backend.calls.count { it == "sessions.send" })
        assertEquals("ses_new", c.selected)
        c.close()
    }

    @Test fun switchingAPausedComputerOpensIt() = runTest(dispatcher) {
        val c = RemoteController(DemoRemote(showsPaused = true))
        c.refresh(); runCurrent()
        val air = c.hosts.first { it.paused }
        c.open(air)
        assertNull(c.computer)
        c.use(air) { c.open(it) }; runCurrent()
        assertEquals("demo-air", c.computer?.id)
        assertEquals(Phase.CONNECTED, c.phase)
        c.close()
    }
}
