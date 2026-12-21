package com.nexs.link;

public final class TransferRouteTest {
    static void check(boolean value, String reason) {
        if (!value) throw new AssertionError(reason);
    }
    public static void main(String[] args) {
        RoutePool pool = new RoutePool();
        RoutePool.Route wifi = new RoutePool.Route(null,"Wi-Fi",80000);
        RoutePool.Route cell = new RoutePool.Route(null,"Móvil",32000);
        pool.add(wifi); pool.add(cell);
        pool.recordRtt(wifi,18); pool.recordRtt(cell,63);
        RoutePool.Transfer forced=pool.begin("fresh:443");
        check(pool.acquireTransfer(forced,true)==wifi,"explicit speed mode on first flow");
        pool.release(wifi,false);pool.end(forced);
        RoutePool.Transfer a=pool.begin("cdn:443");
        check(pool.acquireTransfer(a)==null,"cold flow");
        a.setPath(pool.acquireNamed("Wi-Fi"));
        a.setLastDown(System.nanoTime());
        RoutePool.Transfer b=pool.begin("cdn:443");
        check(pool.acquireTransfer(b)==wifi,"prefer fast Wi-Fi initially");
        RoutePool.Transfer c=pool.begin("cdn:443");
        check(pool.acquireTransfer(c)==wifi,"cell cost includes setup");
        RoutePool.Transfer d=pool.begin("cdn:443");
        check(pool.acquireTransfer(d)==cell,"offload after Wi-Fi fills");
        RoutePool.Transfer e=pool.begin("other:443");
        check(pool.acquireTransfer(e)==null,"unrelated target");
        check(pool.acquireQuickest()==wifi,"game latency");
        pool.release(wifi,false);
        pool.end(a);pool.end(b);pool.end(c);pool.end(d);pool.end(e);
        pool.release(wifi,false);pool.release(wifi,false);pool.release(wifi,false);pool.release(cell,false);
        cell.peak=100000;wifi.peak=10000000;
        check(pool.acquireTransfer(pool.begin("cdn:443"))==wifi,"weak mobile");
        cell.setUpPeak(8000000);wifi.setUpPeak(120000);
        RoutePool.Transfer u=pool.begin("upload:443");
        u.setLastUp(System.nanoTime());pool.end(u);
        check(pool.acquireTransfer(pool.begin("upload:443"))==cell,"mobile faster upload despite ping");
        cell.retryAt=System.nanoTime()+10000000000L;
        check(pool.acquireTransfer(pool.begin("upload:443"))==wifi,"lost mobile");
        check(pool.acquireNamed("Móvil")==null,"unavailable");
        System.out.println("Transfer selection, upload, latency isolation and failover passed");
    }
}

