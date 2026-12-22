package com.nexs.link;

import java.io.*;
import java.lang.reflect.*;
import java.net.*;
import java.util.concurrent.*;

// JVM regression harness against the compiled APK classes, with deterministic network failures.
public final class RouteRaceTest {
    static final class Path implements RoutePool.Path {
        final IOException failure;
        final int delay;
        volatile Socket socket;
        Path(IOException failure, int delay) { this.failure = failure; this.delay = delay; }
        public InetAddress[] resolve(String host) { return new InetAddress[]{InetAddress.getLoopbackAddress()}; }
        public void bind(DatagramSocket socket) {}
        public Socket open() {
            return socket = new Socket() {
                public void connect(SocketAddress a, int timeout) throws IOException {
                    try { Thread.sleep(delay); } catch (InterruptedException e) { throw new IOException(e); }
                    if (failure != null) throw failure;
                }
            };
        }
    }
    static void check(boolean ok) { if (!ok) throw new AssertionError(); }
    static void run(boolean bothFail, boolean reverse) throws Exception {
        RoutePool pool = new RoutePool();
        Path down = new Path(new NoRouteToHostException(), 0);
        Path other = new Path(bothFail ? new SocketTimeoutException() : null, 4);
        RoutePool.Route a = new RoutePool.Route(down, "Wi-Fi", 1000);
        RoutePool.Route b = new RoutePool.Route(other, "Móvil", 1000);
        pool.add(a); pool.add(b);
        RoutePool.Route first = pool.acquireNamed(reverse ? b.name : a.name);
        RoutePool.Route rival = pool.acquireRival(first);
        try (UsbProxy proxy = new UsbProxy(new ServerSocket(), new byte[16], pool, () -> false)) {
            Class<?> cls = Class.forName("com.nexs.link.UsbProxy$Session");
            Constructor<?> ctor = cls.getDeclaredConstructor(UsbProxy.class, Socket.class);
            ctor.setAccessible(true);
            try (Closeable session = (Closeable)ctor.newInstance(proxy, new Socket())) {
                Field field = cls.getDeclaredField("routePool");
                field.setAccessible(true); field.set(session,pool);
                Method race = cls.getDeclaredMethod("race", String.class,int.class,long.class,RoutePool.Route.class,RoutePool.Route.class);
                race.setAccessible(true);
                try {
                    Object winner = race.invoke(session,"example.org",443,System.nanoTime()+TimeUnit.SECONDS.toNanos(2),first,rival);
                    check(!bothFail && winner == other.socket && b.active == 1);
                    pool.release(b,false);
                } catch (InvocationTargetException e) {
                    if (!(bothFail && e.getCause() instanceof IOException)) throw e;
                }
                check(a.active == 0 && b.active == 0 && b.retryAt == 0);
                if (bothFail) check(a.retryAt > System.nanoTime() && pool.acquire(b) == null);
            }
            check(other.socket.isClosed());
            if (down.socket != null) check(down.socket.isClosed());
        }
    }
    public static void main(String[] args) throws Exception {
        for(int i=0;i<100;i++) run((i&1)!=0,(i&2)!=0);
        System.out.println("100 route races passed");
    }
}
