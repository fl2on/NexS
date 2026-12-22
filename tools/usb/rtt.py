"""Measure local NexS SOCKS greeting RTT including tunnel acquisition, without Internet traffic."""
import socket, time, statistics, math
samples = []
for i in range(105):
    with socket.create_connection(("127.0.0.1", 10880), timeout=4) as s:
        start = time.perf_counter_ns()
        s.sendall(bytes([5,1,0]))
        with s.makefile("rb") as f:
            if f.read(2) != bytes([5,0]):
                raise RuntimeError("Invalid NexS response")
        if i >= 5:
            samples.append((time.perf_counter_ns()-start)/1e6)
    time.sleep(.08)
samples.sort()
print("RTT ms n =", len(samples), "median", round(statistics.median(samples),3),
      "p95", samples[math.ceil(.95*len(samples))-1], "max", samples[-1])
