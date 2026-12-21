using System.Diagnostics;
using System.Net.Http;

namespace NexS;

/// <summary>
/// NexS's own speed test against Cloudflare's speed servers (speed.cloudflare.com, the nearest of
/// their sites answers). It goes through the same path as everything else, so it measures the
/// phone link as you really use it. Ping and jitter from 10 tiny requests; download and upload with
/// 4 parallel streams for ~6 s each, reporting live Mbps while it runs.
/// </summary>
internal static class SpeedTest
{
    private const string Server = "https://speed.cloudflare.com";
    private static readonly HttpClient Http = new(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(1), MaxConnectionsPerServer = 8 }) { Timeout = TimeSpan.FromSeconds(30) };

    internal sealed record Result(double PingMs, double JitterMs, double DownMbps, double UpMbps, string Place, string Isp, string Ip);

    /// <summary>live(phase, Mbps) is called from a background thread while it measures.</summary>
    internal static async Task<Result> RunAsync(Action<string, double> live, CancellationToken token)
    {
        live("ping", 0);
        // Who the internet sees, on the test's own path (Cloudflare's trace), then that IP's provider.
        var who = Task.Run(async () =>
        {
            string trace = await Http.GetStringAsync(Server + "/cdn-cgi/trace", token);
            string ip = trace.Split('\n').FirstOrDefault(l => l.StartsWith("ip="))?[3..].Trim() ?? "";
            string org = ip.Length > 0 ? (await Http.GetStringAsync($"https://ipinfo.io/{ip}/org", token)).Trim() : "";
            return (ip, System.Text.RegularExpressions.Regex.Replace(org, @"^AS\d+\s+", ""));
        }, token);
        var times = new List<double>();
        string place = "";
        for (int i = 0; i < 10; i++)
        {
            var watch = Stopwatch.StartNew();
            using var response = await Http.GetAsync(Server + "/__down?bytes=0", HttpCompletionOption.ResponseHeadersRead, token);
            times.Add(watch.Elapsed.TotalMilliseconds);
            if (response.Headers.TryGetValues("cf-ray", out var ray)) place = ray.First().Split('-').Last(); // «…-PTY» = Panamá
        }
        times.RemoveAt(0); // the first one pays for TLS
        double ping = times.Min();
        double jitter = times.Zip(times.Skip(1), (a, b) => Math.Abs(a - b)).Average();
        double down = await Measure("bajada", live, token, async (counter, stop) =>
        {
            using var response = await Http.GetAsync(Server + "/__down?bytes=50000000", HttpCompletionOption.ResponseHeadersRead, stop);
            await using var stream = await response.Content.ReadAsStreamAsync(stop);
            var buffer = new byte[65536];
            int n;
            while ((n = await stream.ReadAsync(buffer, stop)) > 0) Interlocked.Add(ref counter.Value, n);
        });
        double up = await Measure("subida", live, token, async (counter, stop) =>
        {
            var chunk = new byte[1 << 20];
            while (!stop.IsCancellationRequested)
            {
                using var content = new ByteArrayContent(chunk);
                await Http.PostAsync(Server + "/__up", content, stop);
                Interlocked.Add(ref counter.Value, chunk.Length);
            }
        });
        string isp = "", ip = "";
        try { (ip, isp) = await who; }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException) { }
        return new Result(ping, jitter, down, up, place, isp, ip);
    }

    private sealed class Counter { public long Value; }

    private static async Task<double> Measure(string phase, Action<string, double> live, CancellationToken token, Func<Counter, CancellationToken, Task> stream)
    {
        var counter = new Counter();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var workers = Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
        {
            try { while (!stop.IsCancellationRequested) await stream(counter, stop.Token); }
            catch (Exception e) when (e is OperationCanceledException or HttpRequestException or IOException) { }
        })).ToArray();
        var watch = Stopwatch.StartNew();
        long startBytes = 0;
        double startTime = 0, best = 0;
        while (watch.Elapsed.TotalSeconds < 7)
        {
            await Task.Delay(250, token);
            double seconds = watch.Elapsed.TotalSeconds;
            if (seconds >= 1 && startTime == 0) { startTime = seconds; startBytes = Interlocked.Read(ref counter.Value); } // skip TCP slow start
            double mbps = startTime == 0 ? Interlocked.Read(ref counter.Value) * 8 / seconds / 1e6
                                         : (Interlocked.Read(ref counter.Value) - startBytes) * 8 / (seconds - startTime) / 1e6;
            best = mbps;
            live(phase, mbps);
        }
        stop.Cancel();
        await Task.WhenAll(workers);
        return best;
    }
}
