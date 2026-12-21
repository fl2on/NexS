package com.nexs.link

import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent

/**
 * After an update (the PC installs it over the cable), Android closes the app and with it the
 * Wi-Fi Direct network. Android lets an app run right after its own update: bring the network and
 * the link back here, so you never have to open the app or tap anything.
 */
class UpdateReceiver : BroadcastReceiver() {
    override fun onReceive(context: Context, intent: Intent) {
        if (intent.action != Intent.ACTION_MY_PACKAGE_REPLACED) return
        val prefs = context.getSharedPreferences("MainActivity", Context.MODE_PRIVATE)
        if (prefs.getString("mode", null) != "direct") return
        val pending = goAsync()
        val app = context.applicationContext
        var done = false
        lateinit var group: DirectGroup
        val finish = {
            if (!done) { done = true; pending.finish() }
        }
        group = DirectGroup(app) {
            if (group.active() && UsbService.code == null) {
                app.startForegroundService(Intent(app, UsbService::class.java)
                    .putExtra("address", GROUP_OWNER).putExtra("balance", prefs.getBoolean("balance", true)))
            }
            if (!group.busy) finish()
        }
        group.toggle()
        android.os.Handler(android.os.Looper.getMainLooper()).postDelayed(finish, 9000) // Android's limit for this work
    }

    private companion object {
        const val GROUP_OWNER = "192.168.49.1" // the phone's address on its own Wi-Fi Direct network
    }
}
