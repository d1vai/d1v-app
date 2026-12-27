package ai.d1v.android.remote

import org.json.JSONObject
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Test

class ProviderUsageTest {
    @Test fun keepsQuotaWindowsAndSupportsHostsWithoutResetTimes() {
        val data = JSONObject("""
            {"providers":[
              {"id":"codex","name":"Codex","status":"ok","windows":[
                {"label":"5h","used":25,"reset_at":1767225600},
                {"label":"7d","used":75},
                {"label":"7d","group":"Extra models","used":10}
              ]},
              {"id":"claude","name":"Claude Code","status":"not_installed","windows":[]}
            ]}
        """.trimIndent())
        val provider = ProviderUsage.read(data).single()
        assertEquals(listOf(.75f, .25f), provider.rings)
        assertEquals(1767225600L, provider.windows[0].resetAt)
        assertNull(provider.windows[1].resetAt)
        assertEquals("Extra models", provider.windows[2].group)
    }
}
