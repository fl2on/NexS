package com.nexs.link

import android.content.Context
import java.io.BufferedInputStream
import java.io.ByteArrayOutputStream
import java.io.Closeable
import java.io.DataInputStream
import java.io.IOException
import java.io.InputStream
import java.net.Inet4Address
import java.net.InetAddress
import java.net.InetSocketAddress
import java.net.ServerSocket
import java.net.Socket
import java.util.Arrays
import java.util.Locale
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.atomic.AtomicLong
import kotlin.concurrent.thread

/**
 * Shares the phone's internet with other devices on NexS's hotspot: each device sets
 * the proxy shown in the banner (or the PAC address). Every request is checked against the ad,
 * tracker and phishing lists, and each device can be limited or blocked from the app.
 */
class SharedProxy(context: Context, private val address: String) : Closeable {

    class Device(@JvmField val ip: String) {
        @Volatile @JvmField var name = UiLang.pick("Dispositivo", "Device")
        @JvmField val bytes = AtomicLong()
        @JvmField val blockedCount = AtomicLong()
        @Volatile @JvmField var blocked = false
        @Volatile @JvmField var limitKbps = 0 // 0 = no limit
        @Volatile @JvmField var lastSeen = System.currentTimeMillis()
        private var tokens = 0.0
        private var refilled = System.nanoTime()

        /** Token bucket: sleeps just long enough to keep this device under its limit. */
        @Throws(InterruptedException::class)
        fun pace(count: Int) {
            val limit = limitKbps
            if (limit <= 0) return
            val rate = limit * 125.0 // bytes per second
            val wait: Long
            synchronized(this) {
                val now = System.nanoTime()
                tokens = minOf(rate / 4, tokens + (now - refilled) / 1e9 * rate)
                refilled = now
                tokens -= count
                wait = if (tokens < 0) (-tokens / rate * 1000).toLong() else 0
            }
            if (wait > 0) Thread.sleep(wait)
        }
    }

    @JvmField val devices: MutableMap<String, Device> = ConcurrentHashMap()
    private val server: ServerSocket

    init {
        synchronized(SharedProxy::class.java) {
            if (ads == null) ads = load(context, "ads.bin")
            if (phishing == null) phishing = load(context, "phishing.bin")
        }
        server = ServerSocket().apply {
            reuseAddress = true
            bind(InetSocketAddress(InetAddress.getByName(address), PORT), 128) // hotspot only
        }
        thread(name = "NexS shared proxy") { accept() }
    }

    fun address() = address

    private fun accept() {
        while (!server.isClosed) {
            try {
                val client = server.accept()
                thread(name = "NexS shared session") { handle(client) }
            } catch (closed: IOException) {
                return
            }
        }
    }

    private fun handle(client: Socket) {
        val ip = client.inetAddress.hostAddress ?: return
        val device = devices.getOrPut(ip) { Device(ip) }
        device.lastSeen = System.currentTimeMillis()
        var upstream: Socket? = null
        try {
            client.tcpNoDelay = true
            client.soTimeout = 30_000
            if (device.blocked) return
            val input = client.getInputStream()
            val out = client.getOutputStream()
            val head = readHead(input) ?: return
            val lines = String(head, Charsets.ISO_8859_1).split("\r\n")
            val request = lines[0].split(" ")
            if (request.size != 3) return
            for (line in lines) if (line.regionMatches(0, "User-Agent:", 0, 11, ignoreCase = true)) device.name = guessName(line)
            if (request[1] == "/proxy.pac" || request[1] == "/wpad.dat") {
                send(out, "200 OK", "application/x-ns-proxy-autoconfig",
                    "function FindProxyForURL(url, host) { return \"PROXY $address:$PORT\"; }")
                return
            }
            val tunnel = request[0] == "CONNECT"
            val target = if (tunnel) request[1] else request[1].replaceFirst(Regex("^http://"), "")
            val slash = target.indexOf('/')
            val authority = if (tunnel || slash < 0) target else target.substring(0, slash)
            val path = if (tunnel) "" else if (slash < 0) "/" else target.substring(slash)
            val colon = authority.lastIndexOf(':')
            val host = if (colon > 0) authority.substring(0, colon) else authority
            val port = if (colon > 0) authority.substring(colon + 1).toInt() else if (tunnel) 443 else 80
            if (!tunnel && !request[1].startsWith("http://")) return // not a proxy request
            val why = reason(host)
            if (why != null) {
                device.blockedCount.incrementAndGet()
                if (why.startsWith("phishing")) {
                    send(out, "403 Forbidden", "text/html; charset=utf-8", BLOCK_PAGE
                        .replace("{host}", host.replace("<", "").replace("&", "")).replace("{reason}", why))
                } else {
                    send(out, "403 Forbidden", "text/plain", "")
                }
                return
            }
            val remote = dial(host, port)
            upstream = remote
            if (tunnel) {
                out.write("HTTP/1.1 200 Connection established\r\n\r\n".toByteArray(Charsets.ISO_8859_1))
            } else {
                // One request per connection keeps the parser simple and the device's next request honest.
                val forward = StringBuilder("${request[0]} $path ${request[2]}\r\n")
                for (i in 1 until lines.size) {
                    val lower = lines[i].lowercase(Locale.ROOT)
                    if (lines[i].isEmpty() || lower.startsWith("proxy-") || lower.startsWith("connection:") || lower.startsWith("keep-alive:")) continue
                    forward.append(lines[i]).append("\r\n")
                }
                forward.append("Connection: close\r\n\r\n")
                remote.getOutputStream().write(forward.toString().toByteArray(Charsets.ISO_8859_1))
            }
            client.soTimeout = 0
            val up = thread(name = "NexS shared upload") { copy(input, remote, device) }
            copy(remote.getInputStream(), client, device)
            up.join(1000)
        } catch (ignored: IOException) {
            // A failed request ends only this device's connection.
        } catch (ignored: RuntimeException) {
        } catch (ignored: InterruptedException) {
        } finally {
            close(client)
            upstream?.let { close(it); released(it) }
        }
    }

    override fun close() {
        try { server.close() } catch (ignored: IOException) { }
    }

    companion object {
        const val PORT = 8080
        private var ads: LongArray? = null      // sorted FNV-1a hashes of blocked names, loaded once
        private var phishing: LongArray? = null

        private val BLOCK_PAGE = """<!doctype html><html lang="${UiLang.pick("es", "en")}"><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
<title>${UiLang.pick("Bloqueado por NexS", "Blocked by NexS")}</title>
<style>
body{margin:0;min-height:100vh;display:grid;place-items:center;background:#000;color:#f2f7fa;font:17px/1.5 "Segoe UI",system-ui,sans-serif}
.card{overflow-wrap:anywhere;max-width:560px;margin:24px;padding:32px;border:1px solid #2a0d0d;border-radius:20px;background:linear-gradient(180deg,#140606,#0a0a0a)}
h1{margin:16px 0 8px;font-size:28px}.host{color:#ff6b6b;word-break:break-all}
.tag{display:inline-block;padding:4px 12px;border-radius:99px;background:#3a0f0f;color:#ff9b9b;font-size:14px;font-weight:600}
ul{color:#c4ccd2;padding-left:20px}button{font:inherit;border:0;border-radius:12px;padding:12px 20px;cursor:pointer}
.back{background:#00ff88;color:#000;font-weight:700}.allow{background:none;color:#9aa5ad;text-decoration:underline;padding:12px 4px}
footer{margin-top:20px;color:#5d676e;font-size:13px}
</style>
<div class="card">
<svg width="64" height="64" viewBox="0 0 64 64" aria-hidden="true"><circle cx="32" cy="32" r="28" fill="#ff3b3b"/>
<circle cx="22" cy="26" r="6" fill="#fff"/><circle cx="42" cy="26" r="6" fill="#fff"/><circle cx="22" cy="27" r="3"/><circle cx="42" cy="27" r="3"/>
<path d="M20 46q12-10 24 0" stroke="#000" stroke-width="3.5" fill="none" stroke-linecap="round"/></svg>
<h1>${UiLang.pick("NexS bloqueó esta página", "NexS blocked this page")}</h1>
<p><span class="host">{host}</span></p>
<p><span class="tag">${UiLang.pick("Motivo", "Reason")}: {reason}</span></p>
<p>${UiLang.pick("Está en una lista pública de sitios que se hacen pasar por bancos, tiendas o redes sociales para robar contraseñas, tarjetas o dinero.", "This site is listed as impersonating a bank, shop or social network to steal passwords or payment details.")}</p>
<ul><li>${UiLang.pick("No escribas contraseñas ni datos de pago aquí.", "Do not enter passwords or payment details here.")}</li><li>${UiLang.pick("Si te llegó por mensaje o correo, bórralo.", "Delete any message or email that sent you here.")}</li></ul>
<p><button class="back" onclick="history.length>1?history.back():location.replace('about:blank')">${UiLang.pick("Volver a un sitio seguro", "Go back")}</button></p>
<footer>${UiLang.pick("Protección de NexS en el punto de acceso", "NexS hotspot protection")}</footer>
</div>"""

        private fun load(context: Context, asset: String): LongArray = try {
            DataInputStream(BufferedInputStream(context.assets.open(asset))).use { input ->
                LongArray(input.available() / 8) { input.readLong() }
            }
        } catch (missing: IOException) {
            LongArray(0)
        }

        private fun hash(name: String): Long {
            var h = -0x340d631b7bdddcdbL // 0xcbf29ce484222325
            for (b in name.toByteArray(Charsets.UTF_8)) {
                h = h xor (b.toLong() and 0xff)
                h *= 0x100000001b3L
            }
            return h
        }

        /** Checks the host and its parent domains. */
        @JvmStatic
        fun reason(host: String): String? {
            var name = host.lowercase(Locale.ROOT)
            while (true) {
                val h = hash(name)
                phishing?.let { if (Arrays.binarySearch(it, h) >= 0) return UiLang.pick("phishing o estafa", "phishing or scam") }
                ads?.let { if (Arrays.binarySearch(it, h) >= 0) return UiLang.pick("anuncios o rastreo", "ad or tracker") }
                val dot = name.indexOf('.')
                if (dot < 0 || name.indexOf('.', dot + 1) < 0) return null
                name = name.substring(dot + 1)
            }
        }

        private fun isLiteral(host: String) = host.isNotEmpty() && (host[0].isDigit() || host.contains(':'))

        @JvmStatic fun isPublic(a: InetAddress): Boolean {
            if (a.isLoopbackAddress || a.isAnyLocalAddress || a.isLinkLocalAddress || a.isSiteLocalAddress || a.isMulticastAddress) return false
            val b = a.address
            return when (b.size) {
                4 -> !(b[0].toInt() == 100 && (b[1].toInt() and 0xc0) == 64) && b[0].toInt() != 0 // carrier NAT, "this network"
                else -> (b[0].toInt() and 0xfe) != 0xfc && !(a as java.net.Inet6Address).isIPv4CompatibleAddress // unique local
            }
        }

        @Throws(IOException::class)
        private fun dial(host: String, port: Int): Socket {
            // A guest on the hotspot reaches the internet only: never this phone itself (its local
            // services, the VPN's own proxy, wireless debugging) nor the networks behind it.
            if (isLiteral(host) && !isPublic(InetAddress.getByName(host))) throw IOException("local address")
            if ((Vpn.shareAll && Vpn.running()) || (Vpn.wants(host) && (Vpn.running() || !Vpn.fallback()))) return Vpn.dial(host, port)
            // Guest routing: each connection on the phone network the pool picks (Wi-Fi or
            // data), like the PC's own connections, when «Wi-Fi + datos» is on.
            val pool = UsbService.networks?.takeUnless { it.useSystem() }?.pool
            val route = pool?.acquire(null)
            try {
                val addresses = (route?.path?.resolve(host) ?: InetAddress.getAllByName(host)).filter(::isPublic).sortedBy { it !is Inet4Address }
                return connect(addresses, port, route).also { if (route != null) routes[it] = route }
            } catch (error: IOException) {
                if (route != null) pool.release(route, true)
                if (route == null) throw error
                // That network failed: the system's default one, so the guest still gets through.
                return connect(InetAddress.getAllByName(host).filter(::isPublic).sortedBy { it !is Inet4Address }, port, null)
            }
        }

        private val routes = ConcurrentHashMap<Socket, RoutePool.Route>() // open guest connection -> network it took

        /** Gives a guest connection's network back to the pool once it closes. */
        fun released(socket: Socket) {
            val route = routes.remove(socket) ?: return
            UsbService.networks?.pool?.release(route, false)
        }

        @Throws(IOException::class)
        private fun connect(addresses: List<InetAddress>, port: Int, route: RoutePool.Route?): Socket {
            var failure = IOException("no address")
            for (address in addresses) {
                val socket = route?.path?.open() ?: Socket()
                try {
                    socket.tcpNoDelay = true
                    QueueGuard.prepare(socket)
                    socket.connect(InetSocketAddress(address, port), 8000)
                    QueueGuard.connected(socket)
                    return socket
                } catch (error: IOException) {
                    close(socket)
                    failure = error
                }
            }
            throw failure
        }

        private fun copy(from: InputStream, to: Socket, device: Device) {
            val buffer = ByteArray(32768)
            try {
                val out = to.getOutputStream()
                while (true) {
                    val count = from.read(buffer)
                    if (count <= 0) break
                    device.pace(count)
                    out.write(buffer, 0, count)
                    device.bytes.addAndGet(count.toLong())
                    if (device.blocked) break
                }
                to.shutdownOutput()
            } catch (ignored: IOException) {
                close(to)
            } catch (ignored: InterruptedException) {
                close(to)
            }
        }

        /** Reads the request line and headers, up to the blank line. */
        @Throws(IOException::class)
        private fun readHead(input: InputStream): ByteArray? {
            val head = ByteArrayOutputStream()
            var last = 0
            while (true) {
                val b = input.read()
                if (b < 0) return null
                head.write(b)
                last = (last shl 8) or b
                if (last == 0x0d0a0d0a) return head.toByteArray()
                if (head.size() > 16384) return null
            }
        }

        private fun guessName(userAgent: String): String {
            val ua = userAgent.lowercase(Locale.ROOT)
            return when {
                "iphone" in ua -> "iPhone"
                "ipad" in ua -> "iPad"
                "android" in ua -> "Android"
                "windows" in ua -> UiLang.pick("PC con Windows", "Windows PC")
                "mac os" in ua -> "Mac"
                "linux" in ua -> "Linux"
                else -> UiLang.pick("Dispositivo", "Device")
            }
        }

        @Throws(IOException::class)
        private fun send(out: java.io.OutputStream, status: String, type: String, body: String) {
            val data = body.toByteArray(Charsets.UTF_8)
            out.write("HTTP/1.1 $status\r\nContent-Type: $type\r\nContent-Length: ${data.size}\r\nConnection: close\r\n\r\n".toByteArray(Charsets.ISO_8859_1))
            out.write(data)
            out.flush()
        }

        private fun close(socket: Socket) {
            try { socket.close() } catch (ignored: IOException) { }
        }
    }
}
