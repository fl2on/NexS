package com.nexs.link

import android.os.SystemClock
import android.util.Base64
import java.io.IOException
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.InetAddress
import java.net.InetSocketAddress
import java.security.GeneralSecurityException
import java.security.KeyFactory
import java.security.MessageDigest
import java.security.PublicKey
import java.security.spec.MGF1ParameterSpec
import java.security.spec.X509EncodedKeySpec
import java.util.Locale
import java.util.function.Consumer
import javax.crypto.Cipher
import javax.crypto.spec.OAEPParameterSpec
import javax.crypto.spec.PSource

/** A NexS PC announcing itself on the local network: name, short key id, and where to answer. */
class NearbyPc private constructor(packet: DatagramPacket) {
    val title: String
    val peer: InetSocketAddress
    val key: PublicKey
    val fingerprint: String // SHA-256 of the PC's key: what the phone remembers to trust it
    val seen = SystemClock.elapsedRealtime()

    init {
        val fields = String(packet.data, 0, packet.length, Charsets.US_ASCII).split(" ")
        require(fields.size == 3 && fields[0] == "NEXS1" && fields[1].matches(Regex("[A-Za-z0-9_.-]{1,63}")))
        val encoded = Base64.decode(fields[2], Base64.NO_WRAP)
        key = KeyFactory.getInstance("RSA").generatePublic(X509EncodedKeySpec(encoded))
        val digest = MessageDigest.getInstance("SHA-256").digest(encoded)
        val id = (0 until 5).joinToString("") { String.format(Locale.ROOT, "%02X", digest[it]) }
        title = "${fields[1]} · $id"
        fingerprint = digest.joinToString("") { String.format(Locale.ROOT, "%02X", it) }
        peer = packet.socketAddress as InetSocketAddress
    }

    @Throws(IOException::class, GeneralSecurityException::class)
    fun send(code: String) {
        val cipher = Cipher.getInstance("RSA/ECB/OAEPPadding")
        cipher.init(Cipher.ENCRYPT_MODE, key, OAEPParameterSpec("SHA-256", "MGF1", MGF1ParameterSpec.SHA256, PSource.PSpecified.DEFAULT))
        val data = cipher.doFinal(code.toByteArray(Charsets.US_ASCII))
        val local = InetAddress.getByName(code.substring(0, code.indexOf(':')))
        DatagramSocket(InetSocketAddress(local, 0)).use { it.send(DatagramPacket(data, data.size, peer)) }
    }

    companion object {
        @JvmStatic
        fun listen(socket: DatagramSocket, found: Consumer<NearbyPc>) {
            val data = ByteArray(1024)
            while (!socket.isClosed) {
                val packet = DatagramPacket(data, data.size)
                try {
                    socket.receive(packet)
                    if (packet.address.isSiteLocalAddress) found.accept(NearbyPc(packet))
                } catch (ignored: GeneralSecurityException) {
                    // Ignore unrelated broadcasts.
                } catch (ignored: IllegalArgumentException) {
                } catch (error: IOException) {
                    break
                }
            }
        }
    }
}
