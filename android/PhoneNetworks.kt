package com.nexs.link

import android.net.ConnectivityManager
import android.net.Network
import android.net.NetworkCapabilities
import android.net.NetworkRequest
import java.io.Closeable
import java.net.DatagramSocket
import java.net.InetAddress
import java.net.Socket

/** Keeps a route per phone network (Wi-Fi and mobile data) in the pool while it is validated. */
class PhoneNetworks(private val manager: ConnectivityManager) : Closeable {
    private val callbacks = mutableListOf<ConnectivityManager.NetworkCallback>()
    val pool = RoutePool()

    init {
        watch(NetworkCapabilities.TRANSPORT_WIFI, "Wi-Fi")
        watch(NetworkCapabilities.TRANSPORT_CELLULAR, "Móvil")
    }

    private fun watch(transport: Int, name: String) {
        val request = NetworkRequest.Builder()
            .addTransportType(transport)
            .addCapability(NetworkCapabilities.NET_CAPABILITY_INTERNET)
            .addCapability(NetworkCapabilities.NET_CAPABILITY_NOT_VPN)
            .build()
        val callback = object : ConnectivityManager.NetworkCallback() {
            private var current: Network? = null
            private var route: RoutePool.Route? = null

            override fun onCapabilitiesChanged(network: Network, caps: NetworkCapabilities) {
                val usable = caps.hasCapability(NetworkCapabilities.NET_CAPABILITY_VALIDATED)
                if (network == current && usable == (route != null)) return
                pool.remove(route)
                current = network
                route = null
                if (!usable) return
                val path = object : RoutePool.Path {
                    override fun resolve(host: String): Array<InetAddress> = network.getAllByName(host)
                    override fun open(): Socket = network.socketFactory.createSocket()
                    override fun bind(socket: DatagramSocket) = network.bindSocket(socket)
                }
                route = RoutePool.Route(path, name, caps.linkDownstreamBandwidthKbps).also {
                    it.uploadCapacity = caps.linkUpstreamBandwidthKbps.takeIf { rate -> rate > 0 } ?: it.capacity
                    pool.add(it)
                }
            }

            override fun onLost(network: Network) {
                if (network == current) {
                    pool.remove(route)
                    route = null
                    current = null
                }
            }
        }
        try {
            manager.requestNetwork(request, callback)
            callbacks.add(callback)
        } catch (ignored: SecurityException) {
            // Some devices restrict simultaneous network requests.
        } catch (ignored: IllegalArgumentException) {
        } catch (ignored: IllegalStateException) {
        }
    }

    fun useSystem(): Boolean {
        val caps = manager.getNetworkCapabilities(manager.activeNetwork)
        return caps == null || !caps.hasCapability(NetworkCapabilities.NET_CAPABILITY_NOT_VPN)
    }

    override fun close() {
        for (callback in callbacks) manager.unregisterNetworkCallback(callback)
        callbacks.clear()
    }
}
