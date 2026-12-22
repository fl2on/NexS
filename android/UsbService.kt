package com.nexs.link

import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.app.Service
import android.content.Context
import android.content.Intent
import android.net.ConnectivityManager
import android.net.wifi.WifiManager
import android.os.Build
import android.os.IBinder
import android.os.PowerManager
import android.security.keystore.KeyGenParameterSpec
import android.security.keystore.KeyProperties
import java.io.File
import java.io.IOException
import java.net.InetAddress
import java.net.InetSocketAddress
import java.net.Socket
import java.security.GeneralSecurityException
import java.security.KeyPairGenerator
import java.security.KeyStore
import java.security.MessageDigest
import java.security.Principal
import java.security.PrivateKey
import java.security.SecureRandom
import java.security.cert.X509Certificate
import javax.net.ssl.KeyManager
import javax.net.ssl.SSLContext
import javax.net.ssl.SSLEngine
import javax.net.ssl.SSLServerSocket
import javax.net.ssl.X509ExtendedKeyManager
import kotlin.concurrent.thread

/** Keeps the link to the PC running in the foreground, with the screen off too. */
class UsbService : Service() {
    // Keep CPU and Wi-Fi awake with the screen off, otherwise Doze freezes the link.
    private var cpu: PowerManager.WakeLock? = null
    private var wifi: WifiManager.WifiLock? = null
    private var lowLatency: WifiManager.WifiLock? = null

    private fun holdLocks() {
        if (cpu == null) {
            cpu = getSystemService(PowerManager::class.java).newWakeLock(PowerManager.PARTIAL_WAKE_LOCK, "NexS:link").apply {
                setReferenceCounted(false)
                acquire()
            }
        }
        if (wifi == null) {
            val manager = applicationContext.getSystemService(WifiManager::class.java)
            // Low latency only counts while NexS is on screen; with the screen off Android drops it
            // and the radio sleeps between beacons (ping spikes of 100 ms+). The high-performance
            // lock covers that time on the Android versions that still honor it.
            @Suppress("DEPRECATION")
            wifi = manager.createWifiLock(WifiManager.WIFI_MODE_FULL_HIGH_PERF, "NexS:link").apply {
                setReferenceCounted(false)
                acquire()
            }
            if (Build.VERSION.SDK_INT >= 29) lowLatency = manager.createWifiLock(WifiManager.WIFI_MODE_FULL_LOW_LATENCY, "NexS:fast").apply {
                setReferenceCounted(false)
                acquire()
            }
        }
    }

    private fun releaseLocks() {
        cpu?.release()
        wifi?.release()
        lowLatency?.release()
        cpu = null
        wifi = null
        lowLatency = null
    }

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        Vpn.init(this)
        if (intent?.action == STOP) {
            stopSelf()
            return START_NOT_STICKY
        }
        val address = intent?.getStringExtra("address")
        if (proxy != null) {
            if (address == null || code?.startsWith("$address:") == true) {
                publish()
                return START_NOT_STICKY
            }
            proxy?.close()
            proxy = null
            code = null
            closePairing()
            networks?.close()
            networks = null
        }

        val manager = getSystemService(NotificationManager::class.java)
        manager.createNotificationChannel(NotificationChannel(CHANNEL, UiLang.pick("Conexión con el PC", "PC connection"), NotificationManager.IMPORTANCE_LOW))
        val pendingFlags = PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT
        val open = PendingIntent.getActivity(this, 0,
            Intent(this, MainActivity::class.java).addFlags(Intent.FLAG_ACTIVITY_CLEAR_TOP or Intent.FLAG_ACTIVITY_SINGLE_TOP), pendingFlags)
        val stop = PendingIntent.getService(this, 0, Intent(this, UsbService::class.java).setAction(STOP), pendingFlags)
        val notification = Notification.Builder(this, CHANNEL)
            .setSmallIcon(R.drawable.nexs_notification)
            .setContentTitle(UiLang.pick("NexS · Compartiendo internet con el PC", "NexS · Sharing internet with PC"))
            .setContentText(UiLang.pick("Toca para ver la velocidad o detenerlo.", "Tap to view speed or disconnect."))
            .setContentIntent(open)
            .setOngoing(true)
            .addAction(Notification.Action.Builder(null, UiLang.pick("Detener", "Stop"), stop).build())
            .build()
        startForeground(1, notification)

        error = null
        try {
            if (intent?.getBooleanExtra("balance", false) == true)
                networks = PhoneNetworks(getSystemService(ConnectivityManager::class.java))
            startLink(address)
            holdLocks()
        } catch (exception: IOException) {
            failed()
        } catch (exception: GeneralSecurityException) {
            failed()
        }
        publish()
        return START_REDELIVER_INTENT // if Android kills it, it comes back with the same settings
    }

    private fun failed() {
        error = UiLang.pick("No se pudo conectar. Comprueba que el móvil tenga Wi-Fi o el cable puesto.", "Check your phone's Wi-Fi or USB cable and try again.")
        stopSelf()
    }

    override fun onDestroy() {
        releaseLocks()
        closePairing()
        proxy?.close()
        proxy = null
        networks?.close()
        networks = null
        code = null
        publish()
        super.onDestroy()
    }

    override fun onBind(intent: Intent?): IBinder? = null

    private fun startLink(selectedAddress: String?) {
        if (selectedAddress == null || !selectedAddress.matches(Regex("[0-9.]+"))) throw IOException("IPv4 is required")
        val address = InetAddress.getByName(selectedAddress)
        val usb = USB_ADDRESS == selectedAddress
        if (!usb && (address.isLoopbackAddress || address.isAnyLocalAddress)) throw IOException("A LAN address is required")
        val alias = "nexs-lan-tls-v2"
        val store = KeyStore.getInstance("AndroidKeyStore").apply { load(null) }
        if (!store.containsAlias(alias)) {
            KeyPairGenerator.getInstance(KeyProperties.KEY_ALGORITHM_EC, "AndroidKeyStore").apply {
                initialize(KeyGenParameterSpec.Builder(alias, KeyProperties.PURPOSE_SIGN)
                    // Conscrypt passes a precomputed TLS transcript digest to the signing key.
                    .setDigests(KeyProperties.DIGEST_NONE, KeyProperties.DIGEST_SHA256, KeyProperties.DIGEST_SHA384, KeyProperties.DIGEST_SHA512)
                    .build())
                generateKeyPair()
            }
        }
        val privateKey = store.getKey(alias, null) as PrivateKey
        val certificate = store.getCertificate(alias) as X509Certificate
        val keys = object : X509ExtendedKeyManager() {
            override fun chooseServerAlias(type: String?, issuers: Array<out Principal>?, socket: Socket?) = if (type == "EC") alias else null
            override fun chooseEngineServerAlias(type: String?, issuers: Array<out Principal>?, engine: SSLEngine?) = chooseServerAlias(type, issuers, null)
            override fun getServerAliases(type: String?, issuers: Array<out Principal>?) = if (type == "EC") arrayOf(alias) else null
            override fun getPrivateKey(name: String?) = if (name == alias) privateKey else null
            override fun getCertificateChain(name: String?) = if (name == alias) arrayOf(certificate) else null
            override fun getClientAliases(type: String?, issuers: Array<out Principal>?): Array<String>? = null
            override fun chooseClientAlias(types: Array<out String>?, issuers: Array<out Principal>?, socket: Socket?): String? = null
        }
        val tls = SSLContext.getInstance("TLS")
        tls.init(arrayOf<KeyManager>(keys), null, null)
        val token = ByteArray(32).also { SecureRandom().nextBytes(it) }
        val fingerprint = MessageDigest.getInstance("SHA-256").digest(certificate.encoded)
        val listener = tls.serverSocketFactory.createServerSocket() as SSLServerSocket
        try {
            listener.enabledProtocols = listener.supportedProtocols.filter { it == "TLSv1.2" || it == "TLSv1.3" }.toTypedArray()
            listener.reuseAddress = true
            listener.bind(InetSocketAddress(address, if (usb) 43873 else 0))
            val nets = networks
            proxy = UsbProxy(listener, token, nets?.pool, nets?.let { it::useSystem } ?: { true }).also {
                if (usb && Build.VERSION.SDK_INT >= 29) it.directProfile = DirectGroup.credentials(this)
                it.start()
            }
            val linkCode = "${address.hostAddress}:${listener.localPort}/${hex(fingerprint)}/${hex(token)}"
            code = linkCode
            if (usb) servePairing(this, linkCode)
            else proxy?.startAir(applicationInfo.nativeLibraryDir, fingerprint)
        } catch (exception: IOException) {
            listener.close()
            throw exception
        }
    }

    companion object {
        const val STOP = "com.nexs.link.STOP_USB"
        private const val CHANNEL = "usb"
        const val USB_ADDRESS = "127.0.0.1" // USB mode: reached over ADB from the PC, never from the network
        @JvmField var code: String? = null
        @JvmField var error: String? = null
        @JvmField var stateChanged: Runnable? = null
        @JvmField var proxy: UsbProxy? = null
        @JvmField var networks: PhoneNetworks? = null

        /** Wi-Fi + data on or off while the link runs: the PC stays connected. */
        fun setBalance(context: Context, on: Boolean) {
            val link = proxy ?: return
            if ((networks != null) == on) return
            val old = networks
            val now = if (on) PhoneNetworks(context.getSystemService(ConnectivityManager::class.java)) else null
            networks = now
            link.setNetworks(now?.pool, now?.let { it::useSystem } ?: { true })
            old?.close()
            publish()
        }

        private fun publish() {
            stateChanged?.run()
        }

        // USB pairing: the link code goes in this app's folder on the shared storage, which the PC reads
        // over ADB (the shell may) and no other app on the phone can (Android 11+ scoped storage).
        // Before, it was served on a loopback port that any app on the phone could also open.
        private var pairingFile: File? = null

        /** No link code on disk unless a USB link is listening right now (one may be left from a killed run). */
        @JvmStatic fun clearPairing(context: Context) {
            if (code == null) context.getExternalFilesDir(null)?.let { File(it, "link.txt").delete() }
        }

        private fun servePairing(context: Context, linkCode: String) {
            closePairing()
            val folder = context.getExternalFilesDir(null) ?: return
            val file = File(folder, "link.txt")
            file.writeText("$linkCode\n")
            pairingFile = file
        }

        private fun closePairing() {
            pairingFile?.delete()
            pairingFile = null
        }

        private fun hex(bytes: ByteArray) = bytes.joinToString("") { "%02x".format(it) }
    }
}
