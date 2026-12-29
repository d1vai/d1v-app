package ai.d1v.android.remote

import ai.d1v.android.R
import ai.d1v.android.ui.Sheet
import ai.d1v.android.ui.Space
import androidx.compose.foundation.Canvas
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.outlined.Terminal
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.geometry.Size
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.StrokeCap
import androidx.compose.ui.graphics.drawscope.Stroke
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.unit.dp
import org.json.JSONObject
import java.text.DateFormat
import java.text.NumberFormat
import java.util.Date

internal data class ProviderUsage(val id: String, val name: String, val status: String, val windows: List<Limit>,
    val account: String = "", val current: Boolean = true, val legacy: Boolean = false) {
    data class Limit(val label: String, val group: String?, val used: Double, val resetAt: Long?, val left: Double?, val total: Double?) {
        val fraction: Float? get() = used.takeIf { it in 0.0..100.0 }?.div(100)?.toFloat()
    }

    val rings: List<Float?> get() = windows.filter { it.group == windows.firstOrNull()?.group }
        .take(2).asReversed().map(Limit::fraction).ifEmpty { listOf(null) }

    companion object {
        fun read(body: JSONObject): List<ProviderUsage> = body.getJSONArray("providers").objects()
            .filter { it.optString("status") != "not_installed" }
            .flatMap { provider ->
                val multiple = provider.optString("id") in setOf("codex", "claude") &&
                    (provider.optJSONArray("accounts")?.length() ?: 0) > 1
                val others = if (multiple) provider.optJSONArray("account_usage")?.objects().orEmpty() else emptyList()
                listOf(parse(provider, multiple, true, multiple && others.isEmpty())) +
                    others.map { parse(it, true, false, false) }
            }

        private fun parse(provider: JSONObject, multiple: Boolean, current: Boolean, legacy: Boolean) =
                ProviderUsage(provider.getString("id"), provider.getString("name"), provider.getString("status"),
                    provider.getJSONArray("windows").objects().map { window ->
                        Limit(window.getString("label"), window.text("group").takeIf(String::isNotEmpty), window.getDouble("used"),
                            window.optLong("reset_at").takeIf { it in 1L until 253_402_300_800L },
                            window.optDouble("left").takeIf(Double::isFinite), window.optDouble("total").takeIf(Double::isFinite))
                    }, if (multiple) provider.text("account") else "", current, legacy)
    }
}

@Composable internal fun RemoteUsageSheet(controller: RemoteController, close: () -> Unit) {
    var attempt by remember { mutableIntStateOf(0) }
    var providers by remember(controller.computer?.id) { mutableStateOf<List<ProviderUsage>?>(null) }
    var loading by remember { mutableStateOf(true) }
    var target by remember(controller.computer?.id) { mutableStateOf<ProviderUsage?>(null) }
    var failed by remember(controller.computer?.id) { mutableStateOf(false) }
    LaunchedEffect(controller.computer?.id, controller.ready, attempt) {
        val selected = target
        target = null
        loading = true
        failed = selected != null && !controller.switchProvider(selected.id, selected.account)
        providers = controller.providerUsage()
        loading = false
    }
    Sheet(stringResource(R.string.remote_usage), close) {
        when {
            loading -> Box(Modifier.fillMaxWidth().height(112.dp), contentAlignment = Alignment.Center) {
                CircularProgressIndicator()
            }
            else -> LazyColumn(
                Modifier.fillMaxWidth().heightIn(max = 640.dp),
                contentPadding = PaddingValues(horizontal = Space.xl, vertical = Space.m),
                verticalArrangement = Arrangement.spacedBy(Space.m)
            ) {
                if (providers == null) item { Text(stringResource(R.string.remote_usage_unavailable)) }
                else if (providers?.isEmpty() == true) item { Text(stringResource(R.string.remote_usage_empty)) }
                if (failed) item { Text(stringResource(R.string.remote_switch_error), color = MaterialTheme.colorScheme.error) }
                items(providers.orEmpty(), key = { it.id + "/" + it.account }) { provider ->
                    ProviderQuotaRow(provider, controller.mayCreate) { target = provider; attempt++ }
                }
                item {
                    TextButton({ attempt++ }, enabled = controller.ready) {
                        Text(stringResource(if (providers == null) R.string.ui_retry else R.string.remote_usage_refresh))
                    }
                }
            }
        }
    }
}

@Composable private fun ProviderQuotaRow(provider: ProviderUsage, canSwitch: Boolean, switch: () -> Unit) {
    val tint = when (provider.id) {
        "codex" -> Color(0xFF1AA887)
        "claude" -> Color(0xFFD9734D)
        "copilot" -> Color(0xFF8F6BF0)
        "opencode" -> Color(0xFF8C919E)
        "antigravity" -> Color(0xFF4285F5)
        else -> MaterialTheme.colorScheme.primary
    }
    val colors = MaterialTheme.colorScheme
    Surface(shape = MaterialTheme.shapes.medium, color = colors.surfaceContainer) {
        Row(Modifier.fillMaxWidth().padding(Space.m), horizontalArrangement = Arrangement.spacedBy(Space.m)) {
            Box(Modifier.size(54.dp), contentAlignment = Alignment.Center) {
                Canvas(Modifier.fillMaxSize()) {
                    val stroke = 4.dp.toPx()
                    provider.rings.forEachIndexed { index, fraction ->
                        val inset = stroke / 2 + index * (stroke * 1.5f + 1.dp.toPx())
                        val diameter = size.width - 2 * inset
                        drawCircle(colors.outlineVariant, radius = diameter / 2, style = Stroke(stroke))
                        if (fraction != null && fraction > 0) {
                            drawArc(tint.copy(alpha = if (index == provider.rings.lastIndex) 1f else .55f),
                                -90f, fraction * 360f, false, Offset(inset, inset), Size(diameter, diameter),
                                style = Stroke(stroke, cap = StrokeCap.Round))
                        }
                    }
                }
                Icon(Icons.Outlined.Terminal, null, Modifier.size(18.dp), tint = tint)
            }
            Column(Modifier.weight(1f), verticalArrangement = Arrangement.spacedBy(Space.xs)) {
                Text(provider.name, style = MaterialTheme.typography.titleSmall)
                if (provider.account.isNotEmpty()) {
                    Text(provider.account, style = MaterialTheme.typography.bodyMedium)
                    if (provider.current) Text(stringResource(R.string.remote_current), color = colors.primary)
                    else TextButton(onClick = switch, enabled = canSwitch) { Text(stringResource(R.string.remote_switch_account)) }
                    if (provider.legacy) Text(stringResource(R.string.remote_upgrade_accounts), style = MaterialTheme.typography.bodySmall)
                }
                if (provider.windows.isEmpty()) {
                    Text(stringResource(if (provider.status == "signed_in") R.string.remote_usage_signed_in else R.string.remote_usage_empty),
                        style = MaterialTheme.typography.bodySmall, color = colors.onSurfaceVariant)
                }
                provider.windows.forEach { limit ->
                    val period = when (limit.label) {
                        "AI" -> stringResource(R.string.remote_usage_ai)
                        "credits" -> stringResource(R.string.remote_usage_credits)
                        else -> limit.label
                    }
                    val display = limit.group?.let { "$it · $period" } ?: period
                    Row(horizontalArrangement = Arrangement.spacedBy(Space.s)) {
                        Text(display, Modifier.weight(1f), style = MaterialTheme.typography.bodyMedium)
                        val percent = limit.fraction?.let {
                            if (it > 0 && it < .005f) "<1%" else NumberFormat.getPercentInstance().format(it)
                        } ?: "—"
                        Text(percent, style = MaterialTheme.typography.bodyMedium)
                    }
                    if (limit.left != null && limit.total != null) {
                        val format = NumberFormat.getIntegerInstance()
                        Text(stringResource(R.string.remote_usage_credits_left, format.format(limit.left), format.format(limit.total)),
                            style = MaterialTheme.typography.bodySmall, color = colors.onSurfaceVariant)
                    }
                    limit.resetAt?.let {
                        val date = DateFormat.getDateTimeInstance(DateFormat.MEDIUM, DateFormat.SHORT).format(Date(it * 1000))
                        Text(stringResource(R.string.remote_usage_reset, date),
                            style = MaterialTheme.typography.bodySmall, color = colors.onSurfaceVariant)
                    }
                }
                if (provider.windows.isNotEmpty() && provider.status != "ok") {
                    Text(stringResource(R.string.remote_usage_stale), style = MaterialTheme.typography.bodySmall, color = colors.onSurfaceVariant)
                }
            }
        }
    }
}
