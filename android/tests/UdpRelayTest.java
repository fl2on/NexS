package com.nexs.link;
import java.io.*;
import java.lang.reflect.*;
import java.net.*;
import java.util.*;
import java.util.concurrent.*;

public final class UdpRelayTest {
    public static void main(String[] args) throws Exception {
        InetAddress loop = InetAddress.getByName("127.0.0.1");
        try (UsbProxy proxy = new UsbProxy(new ServerSocket(), new byte[16], null, () -> true);
             ServerSocket server = new ServerSocket(0, 1, loop);
             Socket pc = new Socket(loop, server.getLocalPort());
             Socket client = server.accept();
             DatagramSocket a = new DatagramSocket(0, loop);
             DatagramSocket b = new DatagramSocket(0, loop)) {
            pc.setSoTimeout(3000);
            a.setSoTimeout(3000); b.setSoTimeout(3000);
            Class<?> cls = Class.forName("com.nexs.link.UsbProxy$Session");
            Constructor<?> ctor = cls.getDeclaredConstructor(UsbProxy.class, Socket.class);
            ctor.setAccessible(true);
            try (Closeable session = (Closeable)ctor.newInstance(proxy, client)) {
                Method relay = cls.getDeclaredMethod("relayUdp", DataInputStream.class, OutputStream.class);
                relay.setAccessible(true);
                CompletableFuture<Void> done = CompletableFuture.runAsync(() -> {
                    try { relay.invoke(session,new DataInputStream(client.getInputStream()),client.getOutputStream()); }
                    catch (Exception e) { if (!(e.getCause() instanceof EOFException)) throw new RuntimeException(e); }
                });
                DataInputStream in = new DataInputStream(pc.getInputStream());
                if(in.readNBytes(10).length != 10) throw new AssertionError();
                Random random = new Random(1);
                for(int i=0;i<100;i++){
                    DatagramSocket peer = i%2==0 ? a:b;
                    int n=new int[]{1,255,1400,32,16385,953}[i%6];
                    byte[] payload=new byte[n]; random.nextBytes(payload);
                    ByteArrayOutputStream bytes=new ByteArrayOutputStream();
                    DataOutputStream out = new DataOutputStream(bytes);
                    out.writeShort(n); out.write(loop.getAddress()); out.writeShort(peer.getLocalPort()); out.write(payload);
                    pc.getOutputStream().write(bytes.toByteArray());
                    DatagramPacket p=new DatagramPacket(new byte[n],n);
                    peer.receive(p);
                    if(p.getLength()!=n || !Arrays.equals(payload,p.getData())) throw new AssertionError("upload");
                    peer.send(p);
                    if(!Arrays.equals(bytes.toByteArray(),in.readNBytes(n+8))) throw new AssertionError("download");
                }
                pc.shutdownOutput(); done.get(3,TimeUnit.SECONDS);
                System.out.println("100 UDP round trips passed");
            }
        }
    }
}
