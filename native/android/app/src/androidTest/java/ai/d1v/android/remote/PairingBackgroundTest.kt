package ai.d1v.android.remote

import ai.d1v.android.MainActivity
import ai.d1v.android.demo.DemoRemote
import android.app.ActivityManager
import androidx.lifecycle.Lifecycle
import androidx.lifecycle.LifecycleEventObserver
import androidx.test.core.app.ActivityScenario
import androidx.test.ext.junit.runners.AndroidJUnit4
import androidx.test.platform.app.InstrumentationRegistry
import org.junit.Assert.*
import org.junit.Test
import org.junit.runner.RunWith

@RunWith(AndroidJUnit4::class)
class PairingBackgroundTest {
    @Suppress("DEPRECATION")
    @Test fun stoppedActivityKeepsPairingServiceUntilCancellation() {
        val instrumentation = InstrumentationRegistry.getInstrumentation()
        val app = instrumentation.targetContext
        val manager = app.getSystemService(ActivityManager::class.java)
        fun running() = manager.getRunningServices(100).any {
            it.service.className == PairingService::class.java.name && it.foreground
        }
        lateinit var controller: RemoteController
        lateinit var code: Pairing.Code
        ActivityScenario.launch(MainActivity::class.java).use { scenario ->
            scenario.onActivity { activity ->
                controller = RemoteController(DemoRemote(holdsPairing = true)) { PairingService.setWaiting(app, it) }
                activity.lifecycle.addObserver(LifecycleEventObserver { _, event ->
                    when (event) {
                        Lifecycle.Event.ON_STOP -> controller.suspendScreen()
                        Lifecycle.Event.ON_START -> controller.resumeScreen()
                        Lifecycle.Event.ON_DESTROY -> controller.close()
                        else -> Unit
                    }
                })
                controller.refresh()
                controller.open(controller.hosts.first { it.online && !it.allowed })
                code = controller.pairing as Pairing.Code
            }
            instrumentation.waitForIdleSync()
            scenario.moveToState(Lifecycle.State.CREATED)
            Thread.sleep(12_000)
            assertTrue(running())
            scenario.moveToState(Lifecycle.State.RESUMED)
            scenario.onActivity {
                assertSame(code, controller.pairing)
                controller.leaveHost()
            }
            instrumentation.waitForIdleSync()
            assertFalse(running())
        }
    }
}
