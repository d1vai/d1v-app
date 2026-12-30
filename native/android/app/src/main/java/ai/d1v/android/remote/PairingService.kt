package ai.d1v.android.remote

import ai.d1v.android.MainActivity
import ai.d1v.android.R
import android.app.*
import android.content.Context
import android.content.Intent
import android.os.Handler
import android.os.Looper

/** Protect the user-initiated connection only while the computer decides. Never restart a pairing. */
internal class PairingService : Service() {
    private val handler = Handler(Looper.getMainLooper())

    override fun onBind(intent: Intent?) = null

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        try {
            val title = getString(R.string.remote_wait_approval)
            getSystemService(NotificationManager::class.java)
                .createNotificationChannel(NotificationChannel(CHANNEL, title, NotificationManager.IMPORTANCE_LOW))
            val open = PendingIntent.getActivity(this, 0, Intent(this, MainActivity::class.java)
                .addFlags(Intent.FLAG_ACTIVITY_SINGLE_TOP), PendingIntent.FLAG_IMMUTABLE)
            startForeground(41, Notification.Builder(this, CHANNEL)
                .setContentTitle(getString(R.string.app_name))
                .setContentText(title)
                .setSmallIcon(android.R.drawable.stat_sys_upload)
                .setContentIntent(open)
                .setOngoing(true)
                .build())
            // Safety cap beyond the five-minute approval window and connection setup.
            handler.postDelayed({ stopSelf(startId) }, 6 * 60_000L)
        } catch (_: IllegalStateException) {
            stopSelf(startId)
        } catch (_: SecurityException) {
            stopSelf(startId)
        }
        return START_NOT_STICKY
    }

    override fun onDestroy() {
        handler.removeCallbacksAndMessages(null)
        super.onDestroy()
    }

    companion object {
        private const val CHANNEL = "cloud_computer_pairing"

        fun setWaiting(context: Context, waiting: Boolean) {
            val intent = Intent(context, PairingService::class.java)
            // A restricted device can deny service startup. Keep the ordinary socket in that case.
            try {
                if (waiting) context.startForegroundService(intent) else context.stopService(intent)
            } catch (_: IllegalStateException) {
            } catch (_: SecurityException) {
            }
        }
    }
}
