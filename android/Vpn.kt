package com.nexs.link

import android.annotation.SuppressLint
import android.content.Context
import android.content.SharedPreferences
import java.io.File
import java.io.IOException
import java.net.InetSocketAddress
import java.net.Socket
import java.util.Locale
import kotlin.concurrent.thread

/**
 * WireGuard (any provider) for only what the user picks: PC apps set to «VPN» on the
 * PC, sites in the list, and optionally everything shared by hotspot. It runs the bundled
 * libnexswg.so (wireguard-go in userspace, no VpnService) behind a local SOCKS5 port.
 * The config lives in the app's private storage; backups are off, so it never leaves the phone.
 */
@SuppressLint("StaticFieldLeak") // application context only
object Vpn {
    const val PORT = 10991
    private var process: Process? = null
    @Volatile private var state = UiLang.pick("Desactivada", "Disabled")
    @Volatile private var sites = emptyList<String>()
    @Volatile @JvmField var shareAll = false

    /** Called by the screen and the service: loads the choices and starts the tunnel if it was on. */
    @JvmField var app: Context? = null

    private val KEY = Regex("[A-Za-z0-9+/]{43}=")

    fun configFile(context: Context) = File(context.filesDir, "wireguard.conf")

    fun state() = state

    fun running() = process != null && state == UiLang.pick("Conectada", "Connected")

    /** What chosen traffic does while the VPN is down: cut (default, no IP leak) or go direct. */
    fun fallback() = app?.let { prefs(it).getBoolean("vpn_fallback", false) } ?: false

    /** The server name from the config's comments («# US-FREE#59»), for the screen. */
    fun serverName(context: Context): String? {
        val text = read(context) ?: return null
        var peer = false
        for (line in text.split("\n")) {
            val trimmed = line.trim()
            if (trimmed.equals("[Peer]", ignoreCase = true)) peer = true
            else if (peer && trimmed.startsWith("#")) return trimmed.substring(1).trim()
            else if (peer && trimmed.lowercase(Locale.ROOT).startsWith("endpoint")) return trimmed.substringAfter('=').trim()
        }
        return "servidor"
    }

    fun read(context: Context): String? {
        val file = configFile(context)
        if (!file.exists()) return null
        return try {
            file.inputStream().use { input ->
                val data = ByteArray(minOf(file.length(), 16384L).toInt())
                val n = input.read(data)
                String(data, 0, maxOf(n, 0), Charsets.UTF_8)
            }
        } catch (error: IOException) {
            null
        }
    }

    /** Saves a new config (configs can expire: import the new one and it replaces the old). */
    fun save(context: Context, text: String?): String? {
        val clean = try {
            validate(text)
        } catch (invalid: IllegalArgumentException) {
            return invalid.message
        }
        return try {
            configFile(context).writeText(clean, Charsets.UTF_8)
            null
        } catch (error: IOException) {
            (if (UiLang.english) "It couldn 't be saved.: ${error.message}" else "No se pudo guardar: ${error.message}")
        }
    }

    /**
     * Strict check of a wg-quick file, the same rules as the PC's: only WireGuard's own keys, valid
     * keys and addresses, one peer. Script hooks (PostUp, PreUp…) and anything else are refused, and
     * what is kept is rewritten clean, so a bad file can never run commands or carry extra data.
     */
    fun validate(text: String?): String {
        require(text != null && text.length <= 4096) { UiLang.pick("El archivo no es una configuración de WireGuard.", "The file is not a WireGuard configuration.") }
        val clean = StringBuilder()
        var section = ""
        var server: String? = null
        var peers = 0
        var privateKey = false
        var publicKey = false
        var address = false
        var endpoint = false
        for (raw in text.split(Regex("\r?\n"))) {
            val line = raw.trim()
            if (line.startsWith("#") || line.startsWith(";")) {
                if (section == "peer" && server == null && line.length > 1) {
                    server = line.substring(1).trim().replace(Regex("[^\\p{L}\\p{N} #._-]"), "").take(40)
                    clean.append("# ").append(server).append('\n')
                }
                continue
            }
            if (line.isEmpty()) continue
            if (line.startsWith("[")) {
                section = when {
                    line.equals("[Interface]", ignoreCase = true) -> "interface"
                    line.equals("[Peer]", ignoreCase = true) -> "peer"
                    else -> throw IllegalArgumentException((if (UiLang.english) "Section not permitted: $line" else "Sección no permitida: $line"))
                }
                if (section == "peer" && ++peers > 1) throw IllegalArgumentException(UiLang.pick("Solo se admite un servidor por archivo.", "Only one server is supported per file."))
                clean.append(if (section == "peer") "\n[Peer]\n" else "[Interface]\n")
                continue
            }
            val eq = line.indexOf('=')
            require(eq >= 0 && section.isNotEmpty()) { (if (UiLang.english) "Invalid line: $line" else "Línea no válida: $line") }
            val label = line.substring(0, eq).trim()
            val name = label.lowercase(Locale.ROOT)
            val value = line.substring(eq + 1).trim()
            when ("$section.$name") {
                "interface.privatekey", "peer.publickey", "peer.presharedkey" -> {
                    require(KEY.matches(value)) { (if (UiLang.english) "Invalid key in $label." else "Clave no válida en $label.") }
                    if (name == "privatekey") privateKey = true
                    if (name == "publickey") publicKey = true
                }
                "interface.address", "interface.dns", "peer.allowedips" -> {
                    for (part in value.split(",")) {
                        require(part.trim().matches(Regex("[0-9a-fA-F.:]{2,39}(/\\d{1,3})?"))) { (if (UiLang.english) "Invalid address: ${part.trim()}" else "Dirección no válida: ${part.trim()}") }
                    }
                    if (name == "address") address = true
                }
                "interface.mtu", "peer.persistentkeepalive" ->
                    require(value.matches(Regex("\\d{1,5}"))) { (if (UiLang.english) "Number not valid in $label." else "Número no válido en $label.") }
                "peer.endpoint" -> {
                    require(value.matches(Regex("(\\[[0-9a-fA-F:]+\\]|[A-Za-z0-9.-]{1,253}):\\d{1,5}"))) { UiLang.pick("Servidor (Endpoint) no válido.", "Invalid server (Endpoint).") }
                    endpoint = true
                }
                else -> throw IllegalArgumentException((if (UiLang.english) "Option not allowed for safety: $label" else "Opción no permitida por seguridad: $label"))
            }
            clean.append(label).append(" = ").append(value).append('\n')
        }
        require(privateKey && publicKey && address && endpoint && peers == 1) { UiLang.pick("Faltan datos: hace falta PrivateKey, Address, PublicKey y Endpoint.", "Data missing: PrivateKey, Address, PublicKey and Endpoint required.") }
        return clean.toString()
    }

    fun prefs(context: Context): SharedPreferences = context.getSharedPreferences("vpn", Context.MODE_PRIVATE)

    fun init(context: Context) {
        app = context.applicationContext
        loadChoices(prefs(context))
        if (prefs(context).getBoolean("on", false)) start(context.applicationContext)
    }

    fun loadChoices(prefs: SharedPreferences) {
        val list = prefs.getString("vpn_sites", "") ?: ""
        sites = if (list.isBlank()) emptyList() else list.lowercase(Locale.ROOT).trim().split(Regex("[\\s,]+"))
        shareAll = prefs.getBoolean("vpn_share_all", false)
    }

    /** True if this host goes through the VPN by the sites list. */
    fun wants(host: String?): Boolean {
        val context = app
        if (host == null || context == null || !prefs(context).getBoolean("on", false)) return false // VPN switched off: all direct
        val name = host.lowercase(Locale.ROOT)
        return sites.any { raw ->
            val site = raw.replaceFirst(Regex("^https?://"), "").replaceFirst(Regex("^\\*\\."), "").replaceFirst(Regex("/.*$"), "")
            site.isNotEmpty() && (name == site || name.endsWith(".$site"))
        }
    }

    @Synchronized
    fun start(context: Context) {
        if (process != null) return
        val text = read(context)
        if (text == null) {
            state = UiLang.pick("Sin configuración", "No configuration")
            return
        }
        state = UiLang.pick("Conectando…", "Connecting…")
        try {
            val binary = File(context.applicationInfo.nativeLibraryDir, "libnexswg.so")
            val started = ProcessBuilder(binary.absolutePath, PORT.toString()).redirectErrorStream(true).start()
            started.outputStream.apply {
                write("$text\n[NexS-End]\n".toByteArray(Charsets.UTF_8))
                flush() // stdin stays open: when this app dies, the tunnel ends with it
            }
            process = started
            thread(name = "NexS VPN") {
                try {
                    started.inputStream.bufferedReader(Charsets.UTF_8).forEachLine { line ->
                        state = when {
                            line == "ready" || line == "ok" -> UiLang.pick("Conectada", "Connected")
                            line == "stale" -> UiLang.pick("Sin respuesta del servidor", "No response from server")
                            line.startsWith("error:") -> "Error: " + line.substring(6).trim()
                            else -> state
                        }
                    }
                } catch (ignored: IOException) {
                    // The process ended.
                }
                val again: Boolean
                synchronized(this) {
                    again = process === started && !state.startsWith("Error")
                    if (process === started) {
                        process = null
                        if (!state.startsWith("Error")) state = UiLang.pick("Se detuvo · reintentando", "Stopped · Retrying")
                    }
                }
                // Recovery: if it stopped on its own and is still switched on, start it again.
                val context = app
                if (again && context != null && prefs(context).getBoolean("on", false)) {
                    try { Thread.sleep(3000) } catch (ignored: InterruptedException) { return@thread }
                    start(context)
                }
            }
        } catch (error: IOException) {
            state = "Error: ${error.message}"
        }
    }

    @Synchronized
    fun stop() {
        process?.destroy()
        process = null
        state = UiLang.pick("Desactivada", "Disabled")
    }

    /** Opens host:port through the tunnel (SOCKS5, the name resolves at the VPN's DNS: no leak). */
    @Throws(IOException::class)
    fun dial(host: String, port: Int): Socket = openStream(host, port, 1)

    /** Round trip to [host] through the tunnel in ms, 0 if it doesn't answer or the VPN is off. */
    fun ping(host: String): Int {
        val reply = ByteArray(12)
        return try {
            openStream(host, 0, UsbProxy.PING, reply).close()
            ((reply[10].toInt() and 0xff) shl 8) or (reply[11].toInt() and 0xff)
        } catch (error: IOException) {
            0
        }
    }

    @Throws(IOException::class)
    fun dialUdp(host: String, port: Int): Socket = openStream(host, port, UsbProxy.VPN_UDP)

    private fun openStream(host: String, port: Int, command: Int, reply: ByteArray = ByteArray(12)): Socket {
        if (!running()) throw IOException(UiLang.pick("VPN no conectada", "VPN disconnected")) // callers check fallback() first
        val socket = Socket()
        try {
            socket.tcpNoDelay = true
            socket.connect(InetSocketAddress("127.0.0.1", PORT), 2000)
            socket.soTimeout = 15000
            val name = host.toByteArray(Charsets.US_ASCII)
            val request = ByteArray(3 + 5 + name.size + 2)
            request[0] = 5; request[1] = 1; request[2] = 0
            request[3] = 5; request[4] = command.toByte(); request[5] = 0; request[6] = 3; request[7] = name.size.toByte()
            System.arraycopy(name, 0, request, 8, name.size)
            request[8 + name.size] = (port ushr 8).toByte()
            request[9 + name.size] = port.toByte()
            socket.getOutputStream().write(request)
            val input = socket.getInputStream()
            var read = 0
            while (read < reply.size) {
                val n = input.read(reply, read, reply.size - read)
                if (n < 0) throw IOException(UiLang.pick("VPN cerró la conexión", "VPN closed the connection"))
                read += n
            }
            if (reply[3].toInt() != 0) throw IOException((if (UiLang.english) "Couldn't start VPN $host" else "La VPN no pudo abrir $host"))
            socket.soTimeout = 0
            return socket
        } catch (error: IOException) {
            try { socket.close() } catch (ignored: IOException) { }
            throw error
        }
    }
}
