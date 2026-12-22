package com.nexs.link

import android.Manifest
import android.app.Activity
import android.content.Context
import android.content.pm.PackageManager
import android.net.wifi.ScanResult
import android.net.wifi.WifiManager
import android.net.wifi.p2p.WifiP2pConfig
import android.net.wifi.p2p.WifiP2pGroup
import android.net.wifi.p2p.WifiP2pManager
import android.os.Build
import java.security.SecureRandom

/** Creates and removes NexS's Wi-Fi Direct group and reports its name and password. */
class DirectGroup(private val activity: Context, private val onChanged: () -> Unit) { // the screen, or the app after an update
    private val handler = android.os.Handler(android.os.Looper.getMainLooper())
    companion object {
        /** Channel choices: a positive value is an exact frequency in MHz (the phone's own Wi-Fi channel). */
        const val BAND_5 = -5
        const val BAND_2 = -2
        const val ANY = 0

        /**
         * Where to put the group so the radio never has to hop, best first. A phone on a Wi-Fi network
         * keeps that connection; the group either shares its exact channel (one channel, nothing to hop)
         * or goes on the other band when the chip can run both bands at the same time (dual-band
         * simultaneous, two radios). Hopping between two channels on one radio is the last resort: it
         * is what puts 40-300 ms spikes on a link that otherwise answers in 2 ms.
         *
         * staMhz: the phone's Wi-Fi channel, 0 if not on Wi-Fi. dbs: both bands at once. has5: 5 GHz.
         */
        @JvmStatic fun plan(staMhz: Int, dbs: Boolean, has5: Boolean): IntArray {
            val on24 = staMhz in 2400..2500
            val on5 = staMhz in 5000..5899
            return when {
                staMhz <= 0 || staMhz >= 5925 -> if (has5) intArrayOf(BAND_5, ANY) else intArrayOf(ANY) // free radio (6 GHz Wi-Fi: 5 GHz is another band)
                on24 && dbs && has5 -> intArrayOf(BAND_5, staMhz, ANY)          // 2.4 for the Wi-Fi, 5 GHz for the PC, side by side
                on24 -> intArrayOf(staMhz, ANY)                                  // one radio: share the 2.4 channel, steady beats fast
                on5 && dbs -> intArrayOf(staMhz, BAND_2, ANY)                    // same 5 GHz channel; if refused (DFS radar channels), 2.4 alongside
                on5 -> intArrayOf(staMhz, if (has5) BAND_5 else ANY, ANY)        // same channel; hopping only if the phone refuses it
                else -> intArrayOf(ANY)
            }
        }

        // One channel for the whole app, not per screen: Android removes a group when the channel that
        // created it closes, so a screen that closed (rotation, back, Android reclaiming it) took the
        // network, and the PC's link, with it.
        private var channel: WifiP2pManager.Channel? = null
        private var lost: (() -> Unit)? = null

        @Synchronized private fun shared(context: android.content.Context, manager: WifiP2pManager) = channel
            ?: manager.initialize(context.applicationContext, android.os.Looper.getMainLooper()) {
                synchronized(this) { channel = null }
                lost?.invoke()
            }.also { channel = it }

        @Synchronized fun credentials(context: android.content.Context): Pair<String,String> {
            val prefs = context.getSharedPreferences("direct", 0)
            var suffix = prefs.getString("suffix", null)
            var pass = prefs.getString("pass", null)
            if (suffix == null || pass == null) {
                val random = SecureRandom()
                val letters = "abcdefghjkmnpqrstuvwxyz23456789"
                val b = String(CharArray(22) { letters[random.nextInt(letters.length)] })
                suffix = b.substring(0, 2).uppercase()
                pass = b.substring(2)
                prefs.edit().putString("suffix", suffix).putString("pass", pass).apply()
            }
            return "DIRECT-$suffix-NexS" to pass
        }
    }
    private val manager: WifiP2pManager? = activity.getSystemService(WifiP2pManager::class.java)
    private val channel: WifiP2pManager.Channel? = manager?.let { shared(activity, it) }

    init { lost = { finish(UiLang.pick("Wi-Fi Direct se desconectó.", "Wi-Fi Direct disconnected.")) } }
    var name: String? = null      // network name while NexS owns the group
        private set
    var password: String? = null
        private set
    var message: String? = if (channel == null) UiLang.pick("Este móvil no tiene Wi-Fi Direct. Usa el cable USB.", "Wi-Fi Direct unavailable. Connect via USB.") else null  // last status or error
        private set
    var busy = false
        private set
    private var creating = false
    private var busyTries = 0

    fun available() = channel != null
    fun active() = name != null

    fun toggle() {
        val manager = manager ?: return
        val channel = channel ?: return
        if (busy) return
        val permission = if (Build.VERSION.SDK_INT >= 33) Manifest.permission.NEARBY_WIFI_DEVICES else Manifest.permission.ACCESS_FINE_LOCATION
        if (activity.checkSelfPermission(permission) != PackageManager.PERMISSION_GRANTED) {
            (activity as? Activity)?.requestPermissions(arrayOf(permission), 2)
            return
        }
        busy = true
        message = if (name == null) UiLang.pick("Creando la red…", "Creating the network…") else UiLang.pick("Deteniendo la red…", "Stopping the network…")
        onChanged()
        try {
            manager.requestGroupInfo(channel) { group ->
                when {
                    group != null && name != null && name == group.networkName && group.isGroupOwner ->
                        manager.removeGroup(channel, result {
                            name = null
                            password = null
                            finish(null)
                        })
                    // Left from an earlier run: reuse it, unless its channel makes the radio hop (the phone's
                    // Wi-Fi moved since, or an older NexS chose it): then a new one on the right channel.
                    group != null && group.isGroupOwner && group.passphrase != null ->
                        if (Build.VERSION.SDK_INT < 29 || steady(group.frequency) || staMhz() == memory.getInt("sta", 0)) adopt(group)
                        else manager.removeGroup(channel, object : WifiP2pManager.ActionListener {
                            override fun onSuccess() = create()
                            override fun onFailure(reason: Int) = adopt(group)
                        })
                    group != null -> finish(UiLang.pick("Hay otra conexión Wi-Fi Direct activa. Desconéctala en Ajustes y vuelve a intentarlo.", "There is another Wi-Fi Direct connection active. Disconnect it in Settings and try again."))
                    else -> create()
                }
            }
        } catch (error: SecurityException) {
            finish(UiLang.pick("Revisa el permiso de dispositivos cercanos.", "Allow access to nearby devices."))
        }
    }

    /** Creates the group on the first channel of [plan] the phone accepts. */
    @Suppress("MissingPermission", "DEPRECATION") // permission checked in toggle(); connectionInfo still gives the frequency
    private fun create(choices: IntArray? = null, index: Int = 0) {
        val manager = manager ?: return
        val channel = channel ?: return
        creating = true
        var config: WifiP2pConfig? = null
        var steps = choices ?: intArrayOf(ANY)
        if (Build.VERSION.SDK_INT >= 29) {
            val wifi = activity.getSystemService(WifiManager::class.java)
            if (choices == null) memory.edit().putInt("sta", staMhz()).apply() // planned for this Wi-Fi: never redone for it
            if (choices == null) steps = plan(wifi?.connectionInfo?.frequency ?: -1,
                Build.VERSION.SDK_INT >= 31 && wifi?.isDualBandSimultaneousSupported == true, wifi?.is5GHzBandSupported == true)
            val (ssid, pass) = credentials(activity)
            val builder = WifiP2pConfig.Builder().setNetworkName(ssid).setPassphrase(pass).enablePersistentMode(true)
            when (val choice = steps[index]) {
                BAND_5 -> builder.setGroupOperatingBand(WifiP2pConfig.GROUP_OWNER_BAND_5GHZ)
                BAND_2 -> builder.setGroupOperatingBand(WifiP2pConfig.GROUP_OWNER_BAND_2GHZ)
                ANY -> builder.setGroupOperatingBand(WifiP2pConfig.GROUP_OWNER_BAND_AUTO)
                else -> builder.setGroupOperatingFrequency(choice)
            }
            config = builder.build()
        }
        val done = object : WifiP2pManager.ActionListener {
            override fun onSuccess() = readGroup(15)
            override fun onFailure(reason: Int) {
                // Busy: Wi-Fi Direct is still starting (just after an update or a restart). Same choice, a bit later.
                if (reason == WifiP2pManager.BUSY && busyTries++ < 8) {
                    handler.postDelayed({ create(steps, index) }, 1500)
                    return
                }
                if (index + 1 < steps.size) create(steps, index + 1) // refused right now: the next choice beats no network
                else failed()
            }
        }
        if (config != null) manager.createGroup(channel, config, done) else manager.createGroup(channel, done)
    }

    /** The network NexS thinks it has is gone (Android or the driver dropped it): make it again. */
    @Suppress("MissingPermission")
    fun check() {
        val manager = manager ?: return
        if (name == null || busy) return
        try {
            manager.requestGroupInfo(channel) { group ->
                if (name != null && !busy && (group == null || group.networkName != name)) {
                    name = null
                    password = null
                    toggle()
                }
            }
        } catch (ignored: SecurityException) { }
    }

    private fun adopt(group: WifiP2pGroup) {
        name = group.networkName
        password = group.passphrase
        finish(if (Build.VERSION.SDK_INT >= 29) speed(group.frequency) else null)
    }

    private val memory = activity.getSharedPreferences("direct", Context.MODE_PRIVATE)

    @Suppress("DEPRECATION")
    private fun staMhz() = activity.getSystemService(WifiManager::class.java)?.connectionInfo?.frequency ?: -1

    /** True if a group on [mhz] never makes the radio alternate with the phone's own Wi-Fi. */
    @Suppress("DEPRECATION")
    private fun steady(mhz: Int): Boolean {
        val wifi = activity.getSystemService(WifiManager::class.java) ?: return true
        val sta = wifi.connectionInfo?.frequency ?: -1
        val dbs = Build.VERSION.SDK_INT >= 31 && wifi.isDualBandSimultaneousSupported
        return if (sta <= 0) mhz >= 5000 || !wifi.is5GHzBandSupported else sta == mhz || (dbs && (sta >= 5000) != (mhz >= 5000))
    }

    /** What the user gets, from the group's channel and both radios' standard. */
    private fun speed(mhz: Int): String? {
        if (mhz <= 0) return null
        val wifi = activity.getSystemService(WifiManager::class.java)
        val ax = Build.VERSION.SDK_INT >= 30 && wifi?.isWifiStandardSupported(ScanResult.WIFI_STANDARD_11AX) == true
        val dbs = Build.VERSION.SDK_INT >= 31 && wifi?.isDualBandSimultaneousSupported == true
        @Suppress("DEPRECATION") val sta = wifi?.connectionInfo?.frequency ?: -1
        val band = { f: Int -> if (f >= 5925) "6 GHz" else if (f >= 5000) "5 GHz" else "2,4 GHz" }
        val hops = sta > 0 && sta != mhz && !(dbs && band(sta) != band(mhz))
        return (if (mhz >= 5000) UiLang.pick("Conexión rápida", "Quick connection") else UiLang.pick("Conexión normal", "Normal connection")) + (if (ax && mhz >= 5000) " (Wi-Fi 6)" else "") +
            (if (hops) UiLang.pick("\nSi notas cortes en juegos, apaga el Wi-Fi del móvil.", "\nIf games stutter, try turning off Wi-Fi on your phone.") else "")
    }

    @Suppress("MissingPermission")
    private fun readGroup(attempts: Int) {
        val manager = manager ?: return
        if (!creating || (activity as? Activity)?.isDestroyed == true) return
        manager.requestGroupInfo(channel) { group ->
            when {
                group != null && group.isGroupOwner && group.passphrase != null -> {
                    creating = false
                    adopt(group)
                }
                attempts > 0 -> handler.postDelayed({ readGroup(attempts - 1) }, 600)
                else -> finish(UiLang.pick("Android no devolvió los datos de la red. Activa el Wi-Fi y reinténtalo.", "Network details unavailable. Enable Wi-Fi and try again."))
            }
        }
    }

    private fun finish(text: String?) {
        creating = false
        busy = false
        message = text
        onChanged()
    }

    private fun failed() = finish(UiLang.pick("Android no pudo crear la red. Activa el Wi-Fi y desactiva el punto de acceso.", "Enable Wi-Fi and turn off the hotspot, then try again."))

    private fun result(success: () -> Unit) = object : WifiP2pManager.ActionListener {
        override fun onSuccess() = success()
        override fun onFailure(reason: Int) = failed()
    }
}
