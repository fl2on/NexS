package com.nexs.link;

public final class QueueGuardTest {
    static void check(boolean value, String reason) {
        if (!value) throw new AssertionError(reason);
    }
    public static void main(String[] args) {
        QueueGuard g = QueueGuard.INSTANCE;
        check(g.window(0, 50, 0) == 0, "no speed measured: Android's default");
        check(g.window(300_000, 0, 0) == 75_000, "unknown round trip: 250 ms");
        check(g.window(300_000, 100, 0) == 60_000, "mobile 100 ms: two round trips");
        check(g.window(300_000, 10, 0) == 24_000, "fast Wi-Fi: floor of 80 ms, not 20");
        check(g.window(300_000, 900, 0) == 120_000, "huge round trip: capped at 400 ms");
        check(g.window(600_000, 100, 3) == 30_000, "four flows share the line");
        check(g.window(100_000, 100, 9) == 16_384, "never below 16 KB");
        check(g.window(20_000_000, 100, 0) == 0, "fast line: no limit");

        g.rtt(120); check(g.getBaseRtt() == 120, "first sample");
        g.rtt(60); check(g.getBaseRtt() == 60, "lower wins at once");
        g.rtt(-1); g.rtt(9000); check(g.getBaseRtt() == 60, "nonsense ignored");
        for (int i = 0; i < 200; i++) g.rtt(140);
        check(g.getBaseRtt() > 135, "moved to a slower network: follows it " + g.getBaseRtt());
        g.rtt(300); check(g.getBaseRtt() < 150, "one slow connect barely moves it");
        System.out.println("QueueGuardTest ok");
    }
}
