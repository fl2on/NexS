package com.nexs.link

import java.io.IOException
import java.net.DatagramSocket
import java.net.InetAddress
import java.net.Socket
import java.util.Locale
import java.util.concurrent.atomic.AtomicLong
import kotlin.math.abs
import kotlin.math.max
import kotlin.math.pow

/** The phone's networks (Wi-Fi, mobile data) and which one each new connection should take. */
class RoutePool {
    interface Path {
        @Throws(IOException::class) fun resolve(host: String): Array<InetAddress>
        @Throws(IOException::class) fun open(): Socket
        @Throws(IOException::class) fun bind(socket: DatagramSocket)
    }

    class Route(@JvmField val path: Path, @JvmField val name: String, capacity: Int) {
        @JvmField val capacity = max(1, capacity)
        @JvmField var uploadCapacity = this.capacity
        val upBytes = AtomicLong()
        var sampledUp = 0L
        var upPeak = 0.0
        @JvmField var active = 0
        @JvmField var lastUse = 0L
        @JvmField var retryAt = 0L
        // Throughput: bytes moved, sampled into a slowly decaying peak (bytes/s).
        @JvmField val moved = AtomicLong()
        @JvmField var sampledBytes = 0L
        @JvmField var peak = 0.0
        @JvmField var jitterMs = 0.0
        @JvmField var rttMs = 0.0 // smoothed TCP connect time through this route, 0 until measured
    }

    private val routes = mutableListOf<Route>()
    private var sequence = 0L
    private var sampledAt = System.nanoTime()

    private fun sample(now: Long) {
        val seconds = (now - sampledAt) / 1e9
        if (seconds < 1) return
        sampledAt = now
        for (route in routes) {
            val total = route.moved.get()
            val up = route.upBytes.get()
            val sent = up - route.sampledUp
            val received = total - route.sampledBytes - sent
            route.sampledBytes = total
            route.sampledUp = up
            route.peak = estimate(route.peak, received, seconds)
            route.upPeak = estimate(route.upPeak, sent, seconds)
        }
    }

    // Do not learn a connection's capacity from a DNS reply or an idle period.
    private fun estimate(previous: Double, bytes: Long, seconds: Double): Double {
        if (bytes < 32768 || seconds > 6) return previous
        val rate = bytes / seconds
        return max(rate, previous * 0.93.pow(seconds))
    }

    // Only TCP sessions participate. Existing sockets keep their original IP.
    class Transfer(val target: String) {
        @Volatile var path: Route? = null
        @Volatile var lastDown = 0L
        @Volatile var lastUp = 0L
        var reservedUntil = 0L
        var uploading = false
    }
    private val transfers = mutableSetOf<Transfer>()
    private val recent = LinkedHashMap<String, Pair<Long,Boolean>>(128,0.75f,true)

    @Synchronized fun begin(target: String) = Transfer(target).also { transfers.add(it) }
    @Synchronized fun end(t: Transfer) {
        transfers.remove(t)
        val last = max(t.lastDown, t.lastUp)
        if (last == 0L || last <= (recent[t.target]?.first ?: 0L)) return
        recent[t.target] = last to (t.lastUp > t.lastDown)
        if (recent.size > 128) recent.remove(recent.keys.first())
    }

    // Predict completion of the next MiB, including setup and the traffic
    // already sharing each direction. Only switch when the gain is meaningful.
    @JvmOverloads @Synchronized fun acquireTransfer(t: Transfer, preferSpeed: Boolean = false): Route? {
        val now = System.nanoTime()
        sample(now)
        val hint = recent[t.target]
        var down = 0L
        var up = 0L
        if (hint != null && now - hint.first < 15_000_000_000L) {
            if (hint.second) up = hint.first else down = hint.first
        }
        for (other in transfers) if (other !== t && other.target == t.target) {
            down = max(down, other.lastDown)
            up = max(up, other.lastUp)
        }
        if (max(up,down) == 0L || now - max(up,down) > 15_000_000_000L) {
            if (!preferSpeed) return null
            up = 0L
            down = 0L
        }
        val upload = up > down
        var best: Route? = null
        var cost = Double.MAX_VALUE
        for (r in routes) {
            if (r.retryAt > now) continue
            val load = transfers.count {
                it !== t && it.path === r && ((it.uploading == upload && it.reservedUntil > now) ||
                    (if (upload) it.lastUp else it.lastDown) > now - 2_000_000_000L)
            }
            val rate = if (!upload) speed(r) else if (r.upPeak > 0) r.upPeak else max(1,r.uploadCapacity)*125.0
            val setup = if (r.rttMs > 0) r.rttMs + r.jitterMs else 80.0
            val eta = setup + 1048576000.0 * (load+1) / rate
            val score = if (r.name == "Móvil") eta * 1.10 else eta
            if (score < cost) { cost = score; best = r }
        }
        t.path = best
        t.uploading = upload
        t.reservedUntil = now + 2_000_000_000L
        return take(best)
    }

    @Synchronized fun add(route: Route) { routes.add(route) }

    @Synchronized fun remove(route: Route?) { routes.remove(route) }

    @Synchronized fun recordRtt(route: Route, ms: Double) {
        if (!(ms > 0) || !ms.isFinite()) return
        if (route.rttMs > 0) route.jitterMs = route.jitterMs * 0.8 + abs(ms - route.rttMs) * 0.2
        route.rttMs = if (route.rttMs == 0.0) ms else route.rttMs * 0.8 + ms * 0.2
    }

    private fun take(route: Route?): Route? {
        route?.let { it.active++; it.lastUse = ++sequence }
        return route
    }

    /**
     * Picks the route for a new connection. The fastest, lowest-latency route takes everything until
     * it is busy; a slower one joins only when it adds real speed (at least a quarter of the best)
     * or the best one fails. Within that, connections follow speed per active connection, scaled by
     * connect latency so games and pages land on the snappier network.
     */
    @Synchronized fun acquire(excluded: Route?): Route? {
        val now = System.nanoTime()
        sample(now)
        var fastest = 0.0
        var quickest = Double.MAX_VALUE
        for (route in routes) {
            if (route === excluded || route.retryAt > now) continue
            fastest = max(fastest, speed(route))
            if (route.rttMs > 0) quickest = minOf(quickest, route.rttMs)
        }
        var best: Route? = null
        var lowest = Double.MAX_VALUE
        for (route in routes) {
            if (route === excluded || route.retryAt > now) continue
            var score = (route.active + 1) / max(speed(route), 1.0)
            if (route.rttMs > 0 && quickest < Double.MAX_VALUE) score *= route.rttMs / quickest
            if (speed(route) < fastest / 4) score *= 1000.0 // too slow to help: failover only
            if (score < lowest || (score == lowest && route.lastUse < best!!.lastUse)) {
                lowest = score
                best = route
            }
        }
        return take(best)
    }

    /** The route with this name, if it is up; the PC asked for it (per-app network choice). */
    @Synchronized fun acquireNamed(name: String): Route? {
        val now = System.nanoTime()
        // That network down: null, the caller falls back and the app never loses internet.
        return take(routes.firstOrNull { it.name == name && it.retryAt <= now })
    }

    /**
     * Game mode: real-time UDP (games, calls) takes the route with the lowest measured latency,
     * whatever its bandwidth: a shooter sends a few KB/s, so only ping matters.
     */
    @Synchronized fun acquireQuickest(): Route? {
        val now = System.nanoTime()
        var best: Route? = null
        for (route in routes) {
            if (route.retryAt > now) continue
            val rtt = gameCost(route) // unmeasured: after any measured one
            val bestRtt = best?.let { gameCost(it) } ?: Double.MAX_VALUE
            if (rtt < bestRtt || (rtt == bestRtt && speed(route) > speed(best!!))) best = route
        }
        return take(best)
    }

    /**
     * A second route to race a new connection on: only one that is not too slow to carry it
     * (at least a quarter of the fastest), so a download never ends up on the slow network just
     * because it answered first.
     */
    @Synchronized fun acquireRival(first: Route?): Route? {
        val now = System.nanoTime()
        var fastest = 0.0
        for (route in routes) if (route.retryAt <= now) fastest = max(fastest, speed(route))
        var rival: Route? = null
        for (route in routes) {
            if (route === first || route.retryAt > now || speed(route) < fastest / 4) continue
            if (rival == null || speed(route) > speed(rival)) rival = route
        }
        return take(rival)
    }

    /** Background traffic (telemetry, updates) takes the slowest working route, sparing the fast one. */
    @Synchronized fun acquireBackground(): Route? {
        val now = System.nanoTime()
        sample(now)
        var slowest: Route? = null
        for (route in routes)
            if (route.retryAt <= now && (slowest == null || speed(route) < speed(slowest))) slowest = route
        return take(slowest)
    }

    @Synchronized fun release(route: Route, unavailable: Boolean) {
        if (route.active <= 0) return
        route.active--
        if (unavailable) route.retryAt = System.nanoTime() + 12_000_000_000L
    }

    @Synchronized fun summary(): String {
        if (routes.isEmpty()) return UiLang.pick("Esperando internet…", "Waiting for internet…")
        return UiLang.pick("Usando: ", "Using: ") + routes.joinToString(" + ") { (if (it.name == "Móvil") UiLang.pick("Datos", "Data") else it.name) + String.format(Locale.getDefault(), " %.0f Mb/s", it.peak * 8 / 1e6) }
    }

    private companion object {
        fun gameCost(r: Route) = if (r.rttMs > 0) r.rttMs + 1.5 * r.jitterMs else 1e5
        fun speed(route: Route) = if (route.peak > 0) route.peak else route.capacity * 125.0 // kbit/s -> bytes/s
    }
}
