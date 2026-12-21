package com.nexs.link;

import java.util.Arrays;

public final class ChannelPlanTest {
    static void expect(int sta, boolean dbs, boolean has5, int... want) {
        int[] got = DirectGroup.plan(sta, dbs, has5);
        if (!Arrays.equals(got, want)) throw new AssertionError(sta + " dbs=" + dbs + " 5=" + has5 + " -> " + Arrays.toString(got));
    }
    public static void main(String[] args) {
        int B5 = DirectGroup.BAND_5, B2 = DirectGroup.BAND_2, ANY = DirectGroup.ANY;
        expect(-1, true, true, B5, ANY);          // phone not on Wi-Fi: whole radio free, 5 GHz
        expect(0, false, false, ANY);             // no 5 GHz at all
        expect(2437, true, true, B5, 2437, ANY);  // 2.4 Wi-Fi + dual-band chip: 5 GHz alongside
        expect(2437, false, true, 2437, ANY);     // single radio: share channel 6, never hop
        expect(5180, false, true, 5180, B5, ANY); // 5 GHz Wi-Fi: same channel first
        expect(5500, true, true, 5500, B2, ANY);  // DFS channel likely refused: 2.4 alongside, not hopping
        expect(5955, true, true, B5, ANY);        // 6 GHz Wi-Fi: 5 GHz is another band
        System.out.println("ChannelPlanTest ok");
    }
}
