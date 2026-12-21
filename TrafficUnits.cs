namespace NexS;

internal static class TrafficUnits
{
    private static readonly string[] Sizes = ["B", "KiB", "MiB", "GiB", "TiB", "PiB", "EiB"];
    private static readonly string[] Rates = ["b/s", "kb/s", "Mb/s", "Gb/s", "Tb/s", "Pb/s", "Eb/s"];

    internal static string Size(double bytes) => Format(bytes, 1024, Sizes);
    internal static string Rate(double bytesPerSecond) => Format(bytesPerSecond * 8, 1000, Rates);
    internal static string Latency(double ms) => ms switch
    {
        < 1 => "<1 ms",
        < 999.5 => $"{ms:F0} ms",
        _ => $"{ms / 1000:0.##} s"
    };

    private static string Format(double amount, int scale, string[] units)
    {
        if (!double.IsFinite(amount)) return "—";
        amount = Math.Max(0, amount);
        int i = 0;
        while (i < units.Length - 1 && Math.Round(amount, 2) >= scale)
        {
            amount /= scale;
            i++;
        }
        return $"{amount:0.##} {units[i]}";
    }
}
