package com.nexs.link

import android.os.ParcelFileDescriptor
import android.system.Os
import android.system.OsConstants
import java.net.Socket
import java.util.concurrent.atomic.AtomicInteger
import java.util.concurrent.atomic.AtomicLong
import kotlin.math.pow

/**
 * Keeps the queues short so a download never makes pages, DNS, calls and games wait.
 *
 * Download: Android lets a socket's receive window grow to megabytes, so the server sends that
 * much ahead and it sits in the operator's queue. On a slow or capped line that is seconds of
 * delay for everything else. Each new connection gets a window sized to its share of the speed
 * NexS measures, times two round trips of the line (also measured), never less than 16 KB, and no
 * limit at all until there is a measurement or on fast lines.
 *
 * Upload: TCP_NOTSENT_LOWAT keeps only 16 KB waiting in the phone beyond what is in flight, so a
 * big upload stops filling the phone's send queue while still going at full speed.
 */
object QueueGuard {
    private const val FLOOR = 16 * 1024
    private const val NO_CAP = 1024 * 1024 // above this the line is fast enough for Android's own tuning
    private const val TCP_NOTSENT_LOWAT = 25 // linux/tcp.h; not in OsConstants

    private val bulk = AtomicInteger()
    private val window = AtomicLong()
    @Volatile private var windowStart = System.nanoTime()
    @Volatile var peak = 0.0 // bytes/s, rises at once, decays slowly
        private set

    /** Bytes that came down from the internet. Sampled into the peak rate once a second. */
    fun downloaded(count: Int) {
        window.addAndGet(count.toLong())
        val now = System.nanoTime()
        val seconds = (now - windowStart) / 1e9
        if (seconds < 1) return
        synchronized(this) {
            if (now - windowStart < 1_000_000_000L) return
            val moved = window.getAndSet(0)
            windowStart = now
            // A quiet second says nothing about the line; only sustained traffic updates it.
            if (seconds > 4 || moved < 32 * 1024 && bulk.get() == 0) return
            val rate = moved / seconds
            peak = if (rate > peak) rate else peak * 0.9.pow(seconds)
        }
    }

    fun bulkStarted() { bulk.incrementAndGet() }
    fun bulkEnded() { bulk.decrementAndGet() }

    /**
     * The line's base round trip in ms: the lowest connect time lately. It follows a network
     * that got slower too, drifting 1/16 of the way up per sample, so it never sticks to a
     * fast Wi-Fi after moving to mobile data. 0 until the first connection.
     */
    @Volatile var baseRtt = 0.0
        private set

    fun rtt(ms: Double) {
        if (ms <= 0 || ms > 5000) return
        synchronized(this) { baseRtt = if (baseRtt == 0.0 || ms < baseRtt) ms else baseRtt + (ms - baseRtt) / 16 }
    }

    /** The receive window for a new connection, or 0 to leave Android's default. */
    fun window(): Int = window(peak, baseRtt, bulk.get())

    /**
     * Two round trips of this connection's share of the speed: enough to keep the line full
     * (one round trip is the minimum TCP needs) with one more as margin, and nothing beyond
     * that to queue up at the operator. It adapts by itself: a 20 ms Wi-Fi gets a small window,
     * a 120 ms mobile line a bigger one. Between 80 and 400 ms of data; 250 ms until a round
     * trip is known.
     */
    fun window(rate: Double, rttMs: Double, flows: Int): Int {
        if (rate <= 0) return 0
        val seconds = if (rttMs > 0) (2 * rttMs / 1000).coerceIn(0.08, 0.4) else 0.25
        val share = rate * seconds / (flows + 1)
        return if (share >= NO_CAP) 0 else maxOf(FLOOR, share.toInt())
    }

    /** Before connect: the window scale is agreed in the handshake. */
    fun prepare(socket: Socket) {
        val size = window()
        if (size > 0) try { socket.receiveBufferSize = size } catch (ignored: Exception) { }
    }

    /** After connect: keep the unsent upload queue small. Older kernels just ignore it. */
    fun connected(socket: Socket) {
        try {
            ParcelFileDescriptor.fromSocket(socket).use { Os.setsockoptInt(it.fileDescriptor, OsConstants.IPPROTO_TCP, TCP_NOTSENT_LOWAT, 16 * 1024) }
        } catch (ignored: Exception) {
        }
    }
}
