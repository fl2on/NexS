package com.nexs.link

import android.app.PendingIntent
import android.content.Intent
import android.os.Build
import android.service.quicksettings.Tile
import android.service.quicksettings.TileService

/** Quick Settings tile: shows the link state; tap stops it, or opens NexS to connect. */
class LinkTile : TileService() {
    override fun onStartListening() {
        val tile = qsTile ?: return
        val on = UsbService.code != null
        val live = on && UsbService.proxy?.connected() == true
        tile.state = if (on) Tile.STATE_ACTIVE else Tile.STATE_INACTIVE
        if (Build.VERSION.SDK_INT >= 29) tile.subtitle = if (live) UiLang.pick("Conectado", "Connected") else if (on) UiLang.pick("Esperando PC", "Waiting for PC") else UiLang.pick("Apagado", "Off")
        tile.updateTile()
    }

    override fun onClick() {
        if (UsbService.code != null) {
            stopService(Intent(this, UsbService::class.java))
            onStartListening()
            return
        }
        val open = Intent(this, MainActivity::class.java).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
        if (Build.VERSION.SDK_INT >= 34) {
            startActivityAndCollapse(PendingIntent.getActivity(this, 0, open, PendingIntent.FLAG_IMMUTABLE))
        } else {
            @Suppress("DEPRECATION")
            startActivityAndCollapse(open)
        }
    }
}
