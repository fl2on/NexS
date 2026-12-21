package com.nexs.link

import android.os.SystemClock
import java.io.ByteArrayOutputStream
import java.io.Closeable
import java.io.DataInputStream
import java.io.IOException
import java.io.InputStream
import java.io.OutputStream
import java.net.ConnectException
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.Inet4Address
import java.net.InetAddress
import java.net.InetSocketAddress
import java.net.NoRouteToHostException
import java.net.ServerSocket
import java.net.Socket
import java.net.SocketException
import java.net.SocketTimeoutException
import java.net.UnknownHostException
import java.security.MessageDigest
import java.util.Collections
import java.util.Locale
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.LinkedBlockingQueue
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicBoolean
import java.util.concurrent.atomic.AtomicLong
import kotlin.concurrent.thread

/** The PC's side door: authenticated SOCKS5 over TLS (USB via ADB, or the local network). */
class UsbProxy(
    private val listener: ServerSocket,
    token: ByteArray,
    @Volatile private var pool: RoutePool?,
    @Volatile private var useSystem: () -> Boolean,
) : Closeable {
    var directProfile: Pair<String,String>? = null
    @Volatile private var airOffer: ByteArray? = null
    private var airProcess: Process? = null

    @Synchronized fun startAir(dir: String, pin: ByteArray) {
        if (closed || listener.inetAddress.isLoopbackAddress) return
        val binary = java.io.File(dir, "libnexsair.so")
        if (!binary.canExecute()) return
        try {
            val child = ProcessBuilder(binary.absolutePath, "${listener.inetAddress.hostAddress}:${listener.localPort}")
                .redirectError(java.io.File("/dev/null")).start()
            airProcess = child
            thread(name = "NexS QUIC") {
                try {
                    child.outputStream.write(token + pin)
                    child.outputStream.flush()
                    val offer = ByteArray(70)
                    DataInputStream(child.inputStream).readFully(offer)
                    airOffer = offer
                    child.waitFor()
                } catch (e: IOException) {
                    child.destroy()
                } catch (e: InterruptedException) {
                    child.destroy()
                    Thread.currentThread().interrupt()
                } finally { airOffer = null }
            }
        } catch (e: IOException) { /* Legacy TLS remains available. */ }
    }
    private val token = token.clone()
    private val sample = ByteArray(16384)
    private val sessions: MutableSet<Session> = ConcurrentHashMap.newKeySet()
    @Volatile private var closed = false
    @Volatile private var lastContact = 0L
    val downloaded = AtomicLong()
    val uploaded = AtomicLong()
    @Volatile var started = 0L

    fun connected(): Boolean {
        val seen = lastContact
        return !closed && seen != 0L && System.nanoTime() - seen < 36_000_000_000L
    }

    /** Turns Wi-Fi + data on or off for new sessions; running ones keep their route. */
    fun setNetworks(pool: RoutePool?, useSystem: () -> Boolean) {
        this.useSystem = useSystem
        this.pool = pool
    }

    fun start() {
        thread(name = "NexS USB listener") {
            while (!closed) {
                try {
                    val client = listener.accept()
                    synchronized(this) {
                        if (closed || sessions.size >= 256) {
                            client.close()
                        } else {
                            val session = Session(client)
                            sessions.add(session)
                            thread(name = "NexS connection") { session.run() }
                        }
                    }
                } catch (error: IOException) {
                    close()
                }
            }
        }
    }

    @Synchronized
    override fun close() {
        closed = true
        airProcess?.destroy()
        closeQuietly(listener)
        // Closing a TLS socket sends its goodbye over the network, which Android forbids on the
        // main thread (onDestroy): that crash closed the app on every USB <-> Wi-Fi Direct switch.
        val open = sessions.toList()
        Thread({ for (session in open) session.close() }, "NexS-close").start()
    }

    private inner class Session(private val client: Socket) : Closeable {
        private var remote: Socket? = null
        private var udp: DatagramSocket? = null
        @Volatile private var stopped = false
        private var route: RoutePool.Route? = null
        private var routePool: RoutePool? = null
        private var transfer: RoutePool.Transfer? = null
        private var wanted: String? = null // network the PC chose for this app ("Wi-Fi" / "Móvil"), null = automatic
        private var preferSpeed = false
        private var viaVpn = false
        private var vpnIfUp = false

        fun run() {
            try {
                client.tcpNoDelay = true
                client.soTimeout = 10_000
                val input = DataInputStream(client.getInputStream())
                val output = client.getOutputStream()
                if (!MessageDigest.isEqual(token, read(input, token.size))) return
                val operation = input.readUnsignedByte()
                if (operation == 3) {
                    val profile = directProfile ?: return
                    val data = (profile.first + "/" + profile.second).toByteArray(Charsets.US_ASCII)
                    output.write(byteArrayOf(0, data.size.toByte()) + data)
                    return
                }
                if (operation > 2) return
                output.write(0)
                lastContact = System.nanoTime()
                if (started == 0L) started = SystemClock.elapsedRealtime()
                if (operation != 0) {
                    if (operation == 2) {
                        var remaining = 1048576
                        while (remaining > 0) { output.write(sample); remaining -= sample.size }
                    }
                    return
                }
                // Windows keeps a few authenticated tunnels ready; they may idle before the first SOCKS byte.
                client.soTimeout = 60_000
                if (input.readUnsignedByte() != 5) return
                client.soTimeout = 10_000
                val methods = read(input, input.readUnsignedByte())
                val supported = methods.any { it.toInt() == 0 }
                output.write(byteArrayOf(5, (if (supported) 0 else 255).toByte()))
                if (!supported || input.readUnsignedByte() != 5) return
                val command = input.readUnsignedByte()
                // The reserved byte carries NexS's per-app network choice: 1 Wi-Fi, 2 mobile data.
                val choice = input.readUnsignedByte()
                wanted = when (choice) { 1 -> "Wi-Fi"; 2 -> "Móvil"; else -> null }
                preferSpeed = choice == 5 && command == 1
                viaVpn = choice == 3 // the PC chose the VPN for this app or site
                vpnIfUp = choice == 4 // plain-HTTP site: the VPN if it is on, never blocked if it isn't
                if (command != 1 && command != UDP_STREAM && command != VPN_UDP && command != PING && command != SET_VPN && command != AIR_INFO) {
                    reply(output, 7, null)
                    return
                }
                val type = input.readUnsignedByte()
                if (type != 1 && type != 3 && type != 4) {
                    reply(output, 8, null)
                    return
                }
                val host = if (type == 3) String(read(input, input.readUnsignedByte()), Charsets.US_ASCII)
                    else InetAddress.getByAddress(read(input, if (type == 1) 4 else 16)).hostAddress ?: ""
                val port = input.readUnsignedShort()
                if (command == AIR_INFO) {
                    val offer = airOffer
                    reply(output, if (offer == null) 7 else 0, null)
                    if (offer != null) output.write(offer)
                    return
                }
                if (command == SET_VPN) {
                    setVpn(input, output)
                    return
                }
                if (command == PING) {
                    val begin = System.nanoTime()
                    // Through the VPN when asked: NexS compares both paths to pick the faster for a game.
                    val tunnelMs = if (viaVpn) Vpn.ping(host) else 0
                    val answered = if (viaVpn) tunnelMs > 0 else InetAddress.getByName(host).isReachable(1500)
                    val ms = (if (viaVpn) tunnelMs.toLong() else (System.nanoTime() - begin) / 1_000_000).coerceIn(1, 65535).toInt()
                    reply(output, if (answered) 0 else 4, if (answered) InetSocketAddress(InetAddress.getByAddress(ByteArray(4)), ms) else null)
                    return
                }
                if (command == UDP_STREAM && !viaVpn) {
                    relayUdp(input, output)
                    return
                }
                if (host.isEmpty() || port == 0) {
                    reply(output, 1, null)
                    return
                }
                val upstream: Socket = try {
                    when {
                        command == VPN_UDP -> {
                            if (!viaVpn || type != 1) { reply(output, 7, null); return }
                            val opened = Vpn.dialUdp(host, port)
                            synchronized(this) {
                                if (stopped) { opened.close(); return }
                                remote = opened
                            }
                            opened
                        }
                        command == 1 -> connect(host, port)
                        else -> { reply(output, 7, null); return }
                    }
                } catch (error: UnknownHostException) {
                    reply(output, 4, null); return
                } catch (error: SocketTimeoutException) {
                    reply(output, 4, null); return
                } catch (error: NoRouteToHostException) {
                    reply(output, 3, null); return
                } catch (error: ConnectException) {
                    reply(output, 5, null); return
                } catch (error: IOException) {
                    reply(output, 1, null); return
                }
                transfer?.path = route
                upstream.tcpNoDelay = true
                reply(output, 0, upstream.localSocketAddress as InetSocketAddress)
                client.soTimeout = 0
                val upload = thread(name = "NexS upload") {
                    try {
                        copy(input, upstream.getOutputStream(), uploaded, route, transfer)
                        upstream.shutdownOutput()
                    } catch (error: IOException) {
                        close()
                    }
                }
                copy(upstream.getInputStream(), output, downloaded, route, transfer)
                client.getOutputStream().close()
                upload.join()
            } catch (ignored: IOException) {
                // A disconnected endpoint ends this session.
            } catch (ignored: InterruptedException) {
                Thread.currentThread().interrupt()
            } finally {
                close()
                transfer?.let { routePool?.end(it) }
                route?.let { routePool?.release(it, false) }
                sessions.remove(this)
            }
        }

        // Private SOCKS command: the PC sends a WireGuard config ([len:2][text]) or asks for the VPN state.
        private fun setVpn(input: DataInputStream, output: OutputStream) {
            reply(output, 0, null)
            val length = input.readUnsignedShort()
            if (length > 4096) return
            val text = String(read(input, length), Charsets.UTF_8)
            val app = Vpn.app
            if (length == 0) { // the PC asking how the VPN is doing
                val state = (if (app != null && Vpn.prefs(app).getBoolean("on", false)) Vpn.state() else UiLang.pick("Apagada", "Off")).toByteArray(Charsets.UTF_8)
                output.write(byteArrayOf(0, (state.size ushr 8).toByte(), state.size.toByte()))
                output.write(state)
                output.flush()
                return
            }
            val problem = if (app == null) UiLang.pick("La app del móvil no está lista.", "Phone app not ready.") else Vpn.save(app, text)
            if (problem == null && app != null) {
                Vpn.stop()
                Vpn.prefs(app).edit().putBoolean("on", true).apply()
                Vpn.start(app)
            }
            val message = (problem ?: UiLang.pick("Guardada en el móvil. VPN activada.", "Saved on phone. VPN on.")).toByteArray(Charsets.UTF_8)
            val answer = ByteArrayOutputStream()
            answer.write(if (problem == null) 0 else 1)
            answer.write(message.size ushr 8)
            answer.write(message.size)
            answer.write(message)
            output.write(answer.toByteArray())
            output.flush()
        }

        // Private SOCKS command: UDP datagrams framed on this TLS stream as
        // [length:2][IPv4:4][port:2][payload], both ways. Carries games, calls and QUIC.
        private fun relayUdp(input: DataInputStream, output: OutputStream) {
            val socket = DatagramSocket()
            synchronized(this) {
                if (stopped) { socket.close(); return }
                udp = socket
            }
            // Game mode: bound to the lowest-ping network (before, UDP always took Android's default).
            val pool = this@UsbProxy.pool
            routePool = pool
            if (pool != null && !useSystem()) {
                route = wanted?.let { pool.acquireNamed(it) } ?: pool.acquireQuickest()
                route?.let {
                    try { it.path.bind(socket) } catch (unbound: IOException) { pool.release(it, false); route = null }
                }
            }
            try { socket.receiveBufferSize = 1 shl 20; socket.sendBufferSize = 1 shl 20 }
            catch (ignored: SocketException) { } // bursts of game packets never get dropped here
            try { socket.trafficClass = 0xB8 } catch (ignored: SocketException) { } // DSCP EF: real-time traffic, honoured by Wi-Fi WMM
            reply(output, 0, null)
            client.soTimeout = 0
            thread(name = "NexS UDP") {
                // Receive straight after the framing header, without copying the payload.
                val frame = ByteArray(65535 + 8)
                val datagram = DatagramPacket(frame, 8, 65535)
                try {
                    while (true) {
                        datagram.length = 65535
                        socket.receive(datagram)
                        val from = datagram.address.address
                        if (from.size != 4) continue
                        val size = datagram.length
                        frame[0] = (size ushr 8).toByte()
                        frame[1] = size.toByte()
                        System.arraycopy(from, 0, frame, 2, 4)
                        frame[6] = (datagram.port ushr 8).toByte()
                        frame[7] = datagram.port.toByte()
                        output.write(frame, 0, size + 8)
                        downloaded.addAndGet(size.toLong())
                        lastContact = System.nanoTime()
                    }
                } catch (ended: IOException) {
                    close()
                }
            }
            val header = ByteArray(8)
            val payload = ByteArray(65535)
            val outbound = DatagramPacket(payload, 0)
            val address = ByteArray(4)
            while (true) {
                input.readFully(header)
                val size = ((header[0].toInt() and 255) shl 8) or (header[1].toInt() and 255)
                val port = ((header[6].toInt() and 255) shl 8) or (header[7].toInt() and 255)
                input.readFully(payload, 0, size)
                if (port == 0) continue
                // Most streams have one peer. Keep supporting a destination change per frame.
                if (outbound.address == null || (0..3).any { address[it] != header[it + 2] }) {
                    System.arraycopy(header, 2, address, 0, 4)
                    outbound.address = InetAddress.getByAddress(address)
                }
                outbound.port = port
                outbound.length = size
                socket.send(outbound)
                uploaded.addAndGet(size.toLong())
                lastContact = System.nanoTime()
            }
        }

        // Traffic nobody waits for: telemetry, crash reports, OS and store updates, ad measurement.
        // It goes over the slowest network so games, calls and pages keep the fast one.
        private fun background(host: String): Boolean {
            val name = host.lowercase(Locale.ROOT)
            return BACKGROUND.any { it in name }
        }

        private fun connect(host: String, port: Int): Socket {
            // VPN traffic never falls back to the plain networks: if the VPN is off, it fails (no IP leak).
            if ((viaVpn || Vpn.wants(host)) && (Vpn.running() || !Vpn.fallback())) return Vpn.dial(host, port)
            if (vpnIfUp && Vpn.running()) return Vpn.dial(host, port)
            val deadline = System.nanoTime() + 10_000_000_000L
            val pool = this@UsbProxy.pool
            routePool = pool
            val useSystem = this@UsbProxy.useSystem
            val wanted = wanted
            val automatic = pool != null && !useSystem()
            if (automatic && wanted != null) route = pool?.acquireNamed(wanted)
            val job = if (automatic && wanted == null && port != 53 && !background(host))
                pool?.begin("$host:$port") else null
            transfer = job
            val throughput = job?.let { pool?.acquireTransfer(it, preferSpeed) }
            if (throughput != null) route = throughput
            if (pool != null && automatic && route == null) route = if (background(host)) pool.acquireBackground() else pool.acquire(null)
            // A race already tries both paths and accounts for each failure separately.
            val primary = route
            if (pool != null && primary != null && throughput == null && !background(host) && wanted == null) {
                val rival = pool.acquireRival(primary)
                if (rival != null) return race(host, port, deadline, primary, rival)
            }
            try {
                return dial(host, port, deadline)
            } catch (failure: IOException) {
                val first = route
                if (pool == null || first == null || failure is ConnectException || closed || stopped) throw failure
                pool.release(first, failure is NoRouteToHostException)
                route = null
                if (useSystem()) throw failure
                route = pool.acquire(first) ?: throw failure
                return dial(host, port, deadline)
            }
        }

        /**
         * Opens the connection on both networks at once and keeps whichever connects first: the
         * other one is closed. A Wi-Fi hiccup or a slow mobile cell then never costs a page or a
         * match its first second. Both candidates passed acquireRival's speed check.
         */
        private fun race(host: String, port: Int, deadline: Long, first: RoutePool.Route, rival: RoutePool.Route): Socket {
            val pool = routePool!!
            class Attempt(val path: RoutePool.Route, val socket: Socket?, val error: IOException?)
            val results = LinkedBlockingQueue<Attempt>()
            val opened = Collections.synchronizedList(mutableListOf<Socket>())
            val decided = AtomicBoolean()
            val unreachable = mutableSetOf<RoutePool.Route>()
            var winner: Attempt? = null
            var failure: IOException? = null
            try {
                for (candidate in arrayOf(first, rival)) {
                    thread(name = "NexS race") {
                        try {
                            results.add(Attempt(candidate, dialOn(candidate, host, port, deadline, opened, decided), null))
                        } catch (error: IOException) {
                            results.add(Attempt(candidate, null, error))
                        }
                    }
                }
                for (attempt in 1..2) {
                    val result = try {
                        results.poll(maxOf(1L, deadline - System.nanoTime()), TimeUnit.NANOSECONDS)
                    } catch (interrupted: InterruptedException) {
                        Thread.currentThread().interrupt()
                        throw IOException("Interrupted", interrupted)
                    } ?: throw SocketTimeoutException()
                    val socket = result.socket
                    if (socket == null) {
                        failure = result.error
                        if (failure is NoRouteToHostException) unreachable.add(result.path)
                        continue
                    }
                    synchronized(this) {
                        if (stopped) throw IOException("Session closed")
                        remote = socket
                        winner = result
                    }
                    return socket
                }
                throw failure ?: SocketTimeoutException()
            } finally {
                decided.set(true)
                synchronized(opened) { for (other in opened) if (other !== winner?.socket) closeQuietly(other) }
                route = winner?.path
                for (path in arrayOf(first, rival)) {
                    if (path !== route) pool.release(path, path in unreachable)
                }
            }
        }

        private fun dialOn(via: RoutePool.Route, host: String, port: Int, deadline: Long, opened: MutableList<Socket>, decided: AtomicBoolean): Socket {
            val addresses = ipv4First(via.path.resolve(host))
            var failure: IOException = UnknownHostException(host)
            for (address in addresses) {
                val remaining = (deadline - System.nanoTime()) / 1_000_000
                if (remaining <= 0) throw SocketTimeoutException()
                if (decided.get()) throw IOException("Race already decided")
                val candidate = via.path.open()
                QueueGuard.prepare(candidate)
                synchronized(opened) {
                    if (decided.get() || stopped) {
                        closeQuietly(candidate)
                        throw IOException("Session closed")
                    }
                    opened.add(candidate)
                }
                try {
                    val begin = System.nanoTime()
                    candidate.connect(InetSocketAddress(address, port), minOf(remaining, 2_500).toInt())
                    QueueGuard.connected(candidate)
                    val ms = (System.nanoTime() - begin) / 1e6
                    routePool?.recordRtt(via, ms)
                    QueueGuard.rtt(ms)
                    if (decided.get()) { closeQuietly(candidate); throw IOException("Lost the race") }
                    return candidate
                } catch (error: IOException) {
                    closeQuietly(candidate)
                    failure = error
                }
            }
            throw failure
        }

        private fun dial(host: String, port: Int, deadline: Long): Socket {
            val via = route
            // IPv4 first: a broken IPv6 path otherwise costs 2.5 s per address before falling back.
            val addresses = ipv4First(via?.path?.resolve(host) ?: InetAddress.getAllByName(host))
            var failure: IOException = UnknownHostException(host)
            for (address in addresses) {
                val remaining = (deadline - System.nanoTime()) / 1_000_000
                if (remaining <= 0) throw SocketTimeoutException()
                val candidate: Socket
                synchronized(this) {
                    if (stopped) throw IOException("Session closed")
                    candidate = via?.path?.open() ?: Socket()
                    QueueGuard.prepare(candidate)
                    remote = candidate
                }
                try {
                    val begin = System.nanoTime()
                    candidate.connect(InetSocketAddress(address, port),
                        minOf(remaining, if (addresses.size == 1 && via == null) 10_000L else 2_500L).toInt())
                    QueueGuard.connected(candidate)
                    val ms = (System.nanoTime() - begin) / 1e6
                    QueueGuard.rtt(ms)
                    if (via != null) routePool?.recordRtt(via, ms)
                    return candidate
                } catch (error: IOException) {
                    closeQuietly(candidate)
                    failure = error
                }
            }
            throw failure
        }

        @Synchronized
        override fun close() {
            stopped = true
            closeQuietly(client)
            remote?.let { closeQuietly(it) }
            udp?.close()
        }
    }

    private fun copy(input: InputStream, output: OutputStream, bytes: AtomicLong, route: RoutePool.Route?, job: RoutePool.Transfer?) {
        var total = 0L
        val down = bytes === downloaded
        var bulk = false
        val buffer = ByteArray(16384)
        try { while (true) {
            val count = input.read(buffer)
            if (count == -1) break
            output.write(buffer, 0, count)
            if (down) {
                QueueGuard.downloaded(count)
                if (!bulk && total + count >= 262144L) { bulk = true; QueueGuard.bulkStarted() }
            }
            bytes.addAndGet(count.toLong())
            route?.moved?.addAndGet(count.toLong())
            if (bytes === uploaded) route?.upBytes?.addAndGet(count.toLong())
            total += count
            if (job != null && total >= 131072L) {
                if (bytes === uploaded) job.lastUp = System.nanoTime() else job.lastDown = System.nanoTime()
            }
            lastContact = System.nanoTime()
        } } finally { if (bulk) QueueGuard.bulkEnded() }
    }

    companion object {
        const val AIR_INFO = 0x87
        const val UDP_STREAM = 0x83
        const val VPN_UDP = 0x86
        // Private SOCKS command: ICMP echo from the phone to a game server, on the network game traffic
        // uses. The reply's port field carries the round trip in ms (status 4 = no answer).
        const val PING = 0x84
        // Private SOCKS command: the PC sends a WireGuard config ([len:2][text]) for the phone's VPN.
        // The reply is one byte (0 saved, 1 refused) and a UTF-8 message ([len:2][text]).
        const val SET_VPN = 0x85
        private val BACKGROUND = arrayOf("telemetry", "events.data.microsoft.com", "watson.", "vortex",
            "windowsupdate", "update.microsoft", "delivery.mp.microsoft.com", "dl.delivery", "officecdn", "crashlytics",
            "sentry.io", "app-measurement", "firebaselogging", "metrics.", "analytics", "stats.", "beacons", "crash",
            "softwareupdate", "swcdn.apple.com", "update.googleapis.com", "edgedl.me.gvt1.com")

        private fun ipv4First(addresses: Array<InetAddress>) = addresses.sortedBy { it !is Inet4Address }

        private fun read(input: DataInputStream, size: Int): ByteArray = ByteArray(size).also { input.readFully(it) }

        private fun reply(output: OutputStream, status: Int, local: InetSocketAddress?) {
            val address = local?.address?.address ?: ByteArray(4)
            val port = local?.port ?: 0
            // One write = one TLS record instead of three.
            val packet = ByteArray(6 + address.size)
            packet[0] = 5
            packet[1] = status.toByte()
            packet[3] = (if (address.size == 4) 1 else 4).toByte()
            System.arraycopy(address, 0, packet, 4, address.size)
            packet[packet.size - 2] = (port ushr 8).toByte()
            packet[packet.size - 1] = port.toByte()
            output.write(packet)
        }

        private fun closeQuietly(resource: Closeable) {
            try { resource.close() } catch (ignored: Exception) { } // closing is best effort: never a reason to crash
        }
    }
}
